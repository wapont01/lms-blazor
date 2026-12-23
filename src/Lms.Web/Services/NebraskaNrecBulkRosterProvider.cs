using System.Text.Json;
using Lms.Application.Services;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Lms.Web.Services;

public sealed record NebraskaNrecScopeDefinition(string Name, string LicenseTypeId, string Status);

public sealed class NebraskaNrecBulkRosterProvider(string? checkpointRoot = null,
    string? detailGapDirectory = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), false,
        "Completed source pages are reusable for 24 hours after the administrator completes normal verification and the live total is reconciled.");
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => NebraskaNrecBulkImportService.State;
    public string ArchiveFolder => "nebraska-nrec-bulk";
    public string ParserVersion => NebraskaNrecBulkImportService.ParserVersion;
    public string Layout => "Nebraska NREC individual API: Active and Inactive Broker and Salesperson source rows; affiliations preserved";
    public BulkRosterHumanVerificationPolicy HumanVerification => new(
        "A normal verification code and Search action can be required for each scope.",
        BulkRosterHumanVerification.StandardWaitPolicy,
        BulkRosterHumanVerification.StandardResumePolicy);
    public IReadOnlyList<FloridaBulkFileDefinition> Files => NebraskaNrecBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    private const int PageSize = 100;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly NebraskaNrecScopeDefinition[] Scopes =
    [
        new("Active Broker", "100", "Active"),
        new("Active Salesperson", "300", "Active"),
        new("Inactive Broker", "100", "Inactive"),
        new("Inactive Salesperson", "300", "Inactive")
    ];

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Nebraska capture file.");
        var rows = NebraskaNrecBulkImportService.CheckFile(path, ct);
        progress?.Invoke(rows);
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        NebraskaNrecBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<NebraskaNrecBulkImportService>()
            .ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Nebraska capture file.");
        if (File.Exists(path)) throw new IOException("Nebraska capture output already exists.");
        FileStream? lease = null;
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var checkpointLease = lease;
        var root = checkpointRoot ?? Path.Combine(Path.GetTempPath(),
            "lms-nebraska-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var gaps = new CampaignDetailGaps(detailGapDirectory
            ?? Path.Combine(root, "unresolved"));
        using var playwright = await Playwright.CreateAsync();
        var profileRoot = checkpointRoot is null
            ? Path.Combine(Path.GetTempPath(), "lms-nebraska-profile-" + Guid.NewGuid().ToString("N"))
            : Path.Combine(checkpointRoot, "browser-profile");
        await using var collectorBrowser = await CollectorBrowser.OpenAsync(playwright, profileRoot, ct);
        var page = collectorBrowser.Context.Pages.FirstOrDefault(value => !value.IsClosed)
            ?? await collectorBrowser.Context.NewPageAsync();
        var scopes = new List<NebraskaNrecScope>();
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            foreach (var scope in Scopes)
            {
                var captured = await CollectScopeAsync(page, scope, root, gaps, ct, recordProgress);
                scopes.Add(captured);
                totals[scope.Name] = captured.ReportedTotal;
                recordProgress($"Nebraska: {scope.Name} reconciled at {captured.ReportedTotal:N0} reported rows",
                    scopes.Sum(value => value.Pages.Sum(pageValue => pageValue.Rows.Length)), null);
            }
            var accepted = scopes.Sum(scope => scope.Pages.Sum(pageScope => pageScope.Rows.Length));
            var details = await CollectDetailsAsync(
                page, scopes, root, gaps, ct, recordProgress);
            var capture = new NebraskaNrecCapture(State, ParserVersion,
                NebraskaNrecBulkImportService.SourcePage, DateTime.UtcNow,
                scopes.ToArray(), totals, details);
            await ScrapingCollectorKit.SaveJsonAsync(path, capture, ct, JsonOptions);
            var bytes = new FileInfo(path).Length;
            progress(bytes, bytes);
            var unresolved = scopes.Sum(scope => scope.Warnings.Length);
            recordProgress(unresolved == 0
                    ? $"Nebraska complete: {accepted:N0} verified source affiliations"
                    : $"Nebraska capture incomplete: {unresolved:N0} unresolved records queued for administrator verification; {accepted:N0} verified rows retained",
                accepted, totals.Values.Sum());
            return new BulkRosterDownloadResult(bytes, null, null);
        }
        finally
        {
            if (checkpointRoot is null)
                try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static async Task<NebraskaNrecScope> CollectScopeAsync(IPage page,
        NebraskaNrecScopeDefinition scope, string root, CampaignDetailGaps gaps, CancellationToken ct,
        Action<string, long, long?> report)
    {
        var checkpointRoot = Path.Combine(root, "pages", Sanitize(scope.Name));
        Directory.CreateDirectory(checkpointRoot);
        await page.GotoAsync(NebraskaNrecBulkImportService.SourcePage, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 45_000
        });
        await page.SelectOptionAsync("#ctl00_cntbdy_ddllictype", scope.LicenseTypeId);
        await page.SelectOptionAsync("#ctl00_cntbdy_ddllicstatus", scope.Status);
        report($"Nebraska {scope.Name}: complete the normal verification code and click Search; collection resumes automatically",
            0, null);
        await page.WaitForFunctionAsync(
            "() => window.sa5 && Array.isArray(sa5.resultdata) && sa5.reccount > 0",
            null, new PageWaitForFunctionOptions { Timeout = 0 });
        var total = await page.EvaluateAsync<int>("() => Number(sa5.reccount)");
        var pageCount = Math.Max(1, (total + PageSize - 1) / PageSize);
        var pages = new List<NebraskaNrecPage>();
        var warnings = new List<string>();
        for (var pageNumber = 1; pageNumber <= pageCount; pageNumber++)
        {
            ct.ThrowIfCancellationRequested();
            var checkpoint = Path.Combine(checkpointRoot, $"{pageNumber:D5}.json");
            var saved = await LoadPageAsync(checkpoint, scope.Name, total, pageNumber, ct);
            if (saved is not null)
            {
                pages.Add(saved);
                report($"Nebraska {scope.Name}: restored page {pageNumber:N0}/{pageCount:N0}",
                    pages.Sum(value => value.Rows.Length), total);
                continue;
            }
            var expectedRows = Math.Min(PageSize, total - (pageNumber - 1) * PageSize);
            var sourceRows = await FetchPageAsync(page, pageNumber, expectedRows, ct);
            var accepted = new List<NebraskaNrecRow>();
            foreach (var source in sourceRows)
            {
                try
                {
                    var row = source.Deserialize<NebraskaNrecRow>(JsonOptions)
                        ?? throw new InvalidDataException("Empty Nebraska source row.");
                    Validate(row, scope, total);
                    gaps.Resolve(row.LicenseNumber.Length > 0 ? row.LicenseNumber : row.LicenseId);
                    accepted.Add(row);
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                {
                    var license = TryLicense(source);
                    await gaps.DeferAsync(license, error.Message, ct);
                    warnings.Add($"{license}: {error.Message}");
                }
            }
            var savedPage = new NebraskaNrecPage(scope.Name, pageNumber, total, expectedRows,
                accepted.ToArray(), DateTime.UtcNow);
            if (accepted.Count == 0)
                throw new InvalidDataException(
                    $"Nebraska {scope.Name} page {pageNumber} produced no verified rows; deferred records require administrator review.");
            await ScrapingCollectorKit.SaveJsonAsync(checkpoint, savedPage, ct, JsonOptions);
            pages.Add(savedPage);
            report($"Nebraska {scope.Name}: saved page {pageNumber:N0}/{pageCount:N0}; "
                + $"{pages.Sum(value => value.Rows.Length):N0}/{total:N0} verified rows",
                pages.Sum(value => value.Rows.Length), total);
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
        if (pages.Sum(pageValue => pageValue.ExpectedRows) != total)
            throw new InvalidDataException($"Nebraska {scope.Name} page coverage is incomplete.");
        return new NebraskaNrecScope(scope.Name, scope.LicenseTypeId, scope.Status, total,
            pages.OrderBy(value => value.Page).ToArray(), warnings.ToArray());
    }

    private static async Task<NebraskaNrecDetail[]> CollectDetailsAsync(IPage page,
        IReadOnlyList<NebraskaNrecScope> scopes, string root, CampaignDetailGaps gaps,
        CancellationToken ct, Action<string, long, long?> report)
    {
        var detailRoot = Path.Combine(root, "details");
        Directory.CreateDirectory(detailRoot);
        var identities = scopes.SelectMany(scope => scope.Pages.SelectMany(value => value.Rows))
            .GroupBy(row => row.LicenseId, StringComparer.Ordinal)
            .Select(group => group.First())
            .Where(row => !string.IsNullOrWhiteSpace(row.DetailKey))
            .ToArray();
        var previousIndex = await ScrapingCollectorKit.LoadListingIndexAsync(
            root, "details", ct);
        var currentIndex = new Dictionary<string, string>(StringComparer.Ordinal);
        var newCount = 0;
        var changedCount = 0;
        var unchangedCount = 0;
        var details = new List<NebraskaNrecDetail>();
        var detailIndex = ScrapingCollectorKit.TrackDetailIndex("Nebraska", identities.Length);
        var deferredDetails = 0;
        for (var pass = 1; ; pass++)
        {
        for (var index = 0; index < identities.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var row = identities[index];
            var listingFingerprint = ScrapingCollectorKit.ListingFingerprint(row, JsonOptions);
            currentIndex[row.DetailKey] = listingFingerprint;
            var path = Path.Combine(detailRoot,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(row.DetailKey))) + ".json");
            var checkpoint = await ScrapingCollectorKit.LoadDetailCheckpointAsync<NebraskaNrecDetail>(
                path, ct, JsonOptions);
            var saved = checkpoint?.Detail;
            if (saved is not null && saved.DetailError is null
                && string.Equals(checkpoint?.CombinedFingerprint,
                    ScrapingCollectorKit.CombinedFingerprint(
                        listingFingerprint, saved, JsonOptions),
                    StringComparison.OrdinalIgnoreCase))
            {
                details.Add(saved);
                currentIndex[row.DetailKey] = checkpoint!.CombinedFingerprint
                    ?? ScrapingCollectorKit.CombinedFingerprint(
                        listingFingerprint, saved, JsonOptions);
                if (pass == 1) unchangedCount++;
                if (detailIndex.MarkReused())
                    report(detailIndex.Message(details.Count, 0), details.Count, identities.Length);
                continue;
            }
            if (pass == 1)
            {
                if (previousIndex.ContainsKey(row.DetailKey) || checkpoint is not null) changedCount++;
                else newCount++;
            }
            var detail = await ScrapingCollectorKit.RetryOrDeferAsync(
                NebraskaNrecBulkImportService.State, row.LicenseNumber,
                async () =>
                {
                    var result = await page.EvaluateAsync<string>(@"key => fetch('../printverification/' + key)
                        .then(response => {
                            if (!response.ok) throw new Error('HTTP ' + response.status);
                            return response.text();
                        }).then(html => {
                            const doc = new DOMParser().parseFromString(html, 'text/html');
                            const text = id => doc.getElementById(id)?.textContent?.trim() || '';
                            const rows = (heading, selector = 'table tbody tr') => {
                                const target = [...doc.querySelectorAll('h4')].find(node => node.textContent.trim() === heading);
                                if (!target) return [];
                                let node = target.nextElementSibling;
                                while (node && node.tagName !== 'TABLE') node = node.nextElementSibling;
                                return node ? [...node.querySelectorAll(selector)].map(tr =>
                                    [...tr.querySelectorAll('td')].map(td => td.textContent.trim()))
                                    .filter(values => values.length && !values[0].includes('No Records')) : [];
                            };
                            return JSON.stringify({
                                address: text('lbladdr').replace(/\s+/g, ' '),
                                email: text('lblemail'),
                                phone: text('lblphone'),
                                fax: text('lblfax'),
                                disciplinary: text('lblphone1'),
                                companies: rows('Company'),
                                branches: rows('Branch'),
                                associateBrokers: rows('Affiliated Licensees - Associate Broker'),
                                salespersons: rows('Affiliated Licensees - Salesperson'),
                                otherJurisdictions: rows('License(s) in Other Regulatory Jurisdiction(s)'),
                                disciplinaryActions: [...doc.querySelectorAll('#divdisp table tbody tr')].map(tr =>
                                    [...tr.querySelectorAll('td')].map(td => td.textContent.trim()).join(' | ')),
                                complaintsSummary: text('dvSummary'),
                                sha256: ''
                            });
                        })", row.DetailKey);
                    var compact = JsonSerializer.Deserialize<JsonElement>(result);
                    var detailBytes = System.Text.Encoding.UTF8.GetBytes(result);
                    return ParseDetail(row, compact, Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(detailBytes)));
                },
                error => new NebraskaNrecDetail(row.LicenseId, row.LicenseNumber, null, null, null,
                    null, null, [], [], [], [], null, "", DateTime.UtcNow, error),
                message => report(message, details.Count, identities.Length), ct);
            await ScrapingCollectorKit.SaveDetailCheckpointAsync(
                path, detail, listingFingerprint, ct, JsonOptions);
            currentIndex[row.DetailKey] = ScrapingCollectorKit.CombinedFingerprint(
                listingFingerprint, detail, JsonOptions);
            if (detail.DetailError is null)
                gaps.Resolve(row.LicenseNumber);
            else
                await gaps.DeferAsync(row.LicenseNumber, detail.DetailError, ct, row.Name);
            details.Add(detail);
            if (detail.DetailError is not null) deferredDetails++;
            detailIndex.MarkFetched();
            report($"{detailIndex.Message(details.Count - deferredDetails, deferredDetails)}; {row.LicenseNumber}",
                details.Count, identities.Length);
            await Task.Delay(ScrapingCollectorKit.DetailPacing, ct);
        }
        if (pass == 2 || details.All(detail => detail.DetailError is null)) break;
        report($"Nebraska end-of-run retry for {details.Count(detail => detail.DetailError is not null):N0} deferred details",
            details.Count, identities.Length);
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        details.Clear();
        deferredDetails = 0;
        detailIndex = ScrapingCollectorKit.TrackDetailIndex("Nebraska retry", identities.Length);
        }
        await ScrapingCollectorKit.SaveListingIndexAsync(root, "details", currentIndex, ct);
        report($"Nebraska details update complete; {newCount:N0} new, {changedCount:N0} changed, "
            + $"{unchangedCount:N0} unchanged details reused, "
            + $"{previousIndex.Keys.Count(key => !currentIndex.ContainsKey(key)):N0} removed",
            details.Count, identities.Length);
        return details.ToArray();
    }

    internal static NebraskaNrecDetail ParseDetail(NebraskaNrecRow row, JsonElement json, string hash)
    {
        static string Text(JsonElement value, string name) =>
            value.TryGetProperty(name, out var element)
                ? element.ValueKind == JsonValueKind.String
                    ? element.GetString()?.Trim() ?? ""
                    : element.ValueKind == JsonValueKind.Null ? ""
                    : element.GetRawText().Trim()
                : "";
        static string[] Table(JsonElement value, string name) =>
            value.TryGetProperty(name, out var element)
                ? element.ValueKind switch
                {
                    JsonValueKind.Array => element.EnumerateArray().Select(item =>
                        item.ValueKind == JsonValueKind.Array
                            ? string.Join(" | ", item.EnumerateArray().Select(CellText))
                            : CellText(item)).ToArray(),
                    JsonValueKind.String => [element.GetString()?.Trim() ?? ""],
                    _ => []
                }
                : [];
        static NebraskaNrecAffiliation[] Affiliations(JsonElement value, string name, string kind) =>
            value.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Array
                ? element.EnumerateArray().Select(item =>
                {
                    var values = item.ValueKind == JsonValueKind.Array
                        ? item.EnumerateArray().Select(CellText).ToArray()
                        : [CellText(item)];
                    return kind switch
                    {
                        "Branch" => new NebraskaNrecAffiliation(kind, values.ElementAtOrDefault(0) ?? "",
                            values.ElementAtOrDefault(1) ?? "", values.ElementAtOrDefault(2) ?? "",
                            values.ElementAtOrDefault(3) ?? "", values.ElementAtOrDefault(4) ?? "",
                            values.ElementAtOrDefault(5) ?? "", values.ElementAtOrDefault(6) ?? "",
                            values.ElementAtOrDefault(7)),
                        _ => new NebraskaNrecAffiliation(kind, values.ElementAtOrDefault(0) ?? "",
                            values.ElementAtOrDefault(1) ?? "", values.ElementAtOrDefault(2) ?? "",
                            values.ElementAtOrDefault(3) ?? "", values.ElementAtOrDefault(4) ?? "",
                            values.ElementAtOrDefault(5) ?? "", values.ElementAtOrDefault(6) ?? "", null)
                    };
                }).ToArray()
                : [];
        static string CellText(JsonElement cell) => cell.ValueKind switch
        {
            JsonValueKind.String => cell.GetString() ?? "",
            JsonValueKind.Number => cell.ToString(),
            JsonValueKind.Null => "",
            _ => cell.GetRawText()
        };
        var companies = json.TryGetProperty("companies", out var companyRows)
            && companyRows.ValueKind == JsonValueKind.Array
            ? companyRows.EnumerateArray().Select(item =>
            {
                var values = item.ValueKind == JsonValueKind.Array
                    ? item.EnumerateArray().Select(CellText).ToArray()
                    : [CellText(item)];
                return new NebraskaNrecCompany(values.ElementAtOrDefault(0) ?? "",
                    values.ElementAtOrDefault(1) ?? "", values.ElementAtOrDefault(2) ?? "",
                    values.ElementAtOrDefault(3) ?? "", values.ElementAtOrDefault(4) ?? "",
                    values.ElementAtOrDefault(5) ?? "", values.ElementAtOrDefault(6) ?? "",
                    values.ElementAtOrDefault(7) ?? "");
            }).ToArray()
            : [];
        return new NebraskaNrecDetail(row.LicenseId, row.LicenseNumber,
            Text(json, "address"), Text(json, "email"), Text(json, "phone"), Text(json, "fax"),
            Text(json, "disciplinary"), companies,
            Affiliations(json, "associateBrokers", "Associate Broker")
                .Concat(Affiliations(json, "salespersons", "Salesperson"))
                .Concat(Affiliations(json, "branches", "Branch")).ToArray(),
            Table(json, "otherJurisdictions"), Table(json, "disciplinaryActions"),
            Text(json, "complaintsSummary"), hash, DateTime.UtcNow, null);
    }

    private static async Task<NebraskaNrecPage?> LoadPageAsync(string path, string scope, int total,
        int pageNumber, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        var page = await ScrapingCollectorKit.LoadJsonAsync<NebraskaNrecPage>(path, ct);
        return page is not null && page.Scope == scope && page.Page == pageNumber
            && page.ReportedTotal == total && page.RetrievedAtUtc >= DateTime.UtcNow.AddHours(-24)
            && page.ExpectedRows > 0 && page.Rows is not null && page.Rows.Length <= page.ExpectedRows
                ? page
                : null;
    }

    private static async Task<JsonElement[]> FetchPageAsync(IPage page, int pageNumber,
        int expectedRows, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await page.EvaluateAsync(@"pageNumber => {
            window.__nebraskaCaptureDone = false;
            window.__nebraskaCaptureAfter = () => { window.__nebraskaCaptureDone = true; window.Aftercall(); };
            sa5.aftercall = '__nebraskaCaptureAfter';
            sa5.pagesize = 100;
            sa5.pageindex = pageNumber;
            sa5.process();
        }", pageNumber);
        await page.WaitForFunctionAsync("() => window.__nebraskaCaptureDone === true",
            null, new PageWaitForFunctionOptions { Timeout = 60_000 });
        var json = await page.EvaluateAsync<string>(
            "() => JSON.stringify({ rows: sa5.resultdata, total: Number(sa5.reccount) })");
        using var document = JsonDocument.Parse(json);
        var rows = document.RootElement.GetProperty("rows").EnumerateArray().Select(row => row.Clone()).ToArray();
        var total = document.RootElement.GetProperty("total").GetInt32();
        if (rows.Length != expectedRows || total <= 0)
            throw new InvalidDataException(
                $"Nebraska source page {pageNumber} returned {rows.Length} rows; expected {expectedRows} of {total}.");
        return rows;
    }

    private static void Validate(NebraskaNrecRow row, NebraskaNrecScopeDefinition scope, int total)
    {
        if (total <= 0 || string.IsNullOrWhiteSpace(row.LicenseId)
            || string.IsNullOrWhiteSpace(row.LicenseNumber) || string.IsNullOrWhiteSpace(row.Name)
            || row.LicenseTypeId != scope.LicenseTypeId
            || !row.LicenseStatus.Equals(scope.Status, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Nebraska {scope.Name} row {row.LicenseId} did not match its requested scope.");
    }

    private static string TryLicense(JsonElement row)
    {
        if (row.TryGetProperty("Lic_no", out var number) && number.ValueKind == JsonValueKind.String)
            return number.GetString() ?? "unknown";
        if (row.TryGetProperty("License_ID", out var id) && id.ValueKind == JsonValueKind.String)
            return id.GetString() ?? "unknown";
        return $"source-row-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(row.GetRawText())))[..12]}";
    }

    private static string Sanitize(string value) =>
        string.Concat(value.Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-'));
}

public sealed class NebraskaBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class NebraskaBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<NebraskaBulkCollectionOptions> options,
    ILogger<NebraskaBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new NebraskaNrecBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "nebraska-nrec-bulk") : options.Value.ArchiveDirectory, "checkpoints"),
            CampaignDetailGaps.DirectoryFor(environment.ContentRootPath, "Nebraska")), schedules);

public sealed class NebraskaBulkRefreshBackgroundService(NebraskaBulkCollectionService collection,
    ILogger<NebraskaBulkRefreshBackgroundService> logger, IServiceScopeFactory scopes)
    : BulkRefreshBackgroundService(collection, logger, scopes, "Nebraska");
