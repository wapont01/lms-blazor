using Lms.Application.Services;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Lms.Web.Services;

/// <summary>
/// One verified NDREC directory session. The site gates its JSON search API behind a normal reCAPTCHA check,
/// so <see cref="SearchAsync"/> waits for the administrator before running the statewide "%%" search.
/// </summary>
public interface INorthDakotaNdrecSession : IAsyncDisposable
{
    Task<int> SearchAsync(Action<string> report, CancellationToken ct);
    Task<string> PageAsync(int pageNumber, int pageSize, CancellationToken ct);
    Task<string> DetailAsync(string recordNumber, CancellationToken ct);
}

/// <summary>The NDREC session lost its verification (HTTP 401/403 or a closed browser page).</summary>
public sealed class NorthDakotaNdrecVerificationRequired(string message) : Exception(message);

public sealed class NorthDakotaNdrecBulkRosterProvider(string checkpointPath, string? detailGapDirectory = null,
    Func<CancellationToken, Task<INorthDakotaNdrecSession>>? sessions = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public const int PageSize = 20;
    public const string VerificationMessage =
        "North Dakota: complete the normal verification (reCAPTCHA) in the collector browser; collection resumes automatically";

    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), true,
        "Saved directory/detail evidence is reused for 24 hours only after the current listing is revalidated.");
    public BulkRosterHumanVerificationPolicy HumanVerification => new(
        "NDREC requires a normal reCAPTCHA check before its directory search; it is requested again if the session expires.",
        BulkRosterHumanVerification.StandardWaitPolicy,
        BulkRosterHumanVerification.StandardResumePolicy);
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => NorthDakotaNdrecBulkImportService.State;
    public string ArchiveFolder => "north-dakota-ndrec-bulk";
    public string ParserVersion => NorthDakotaNdrecBulkImportService.ParserVersion;
    public string Layout => "NDREC statewide directory JSON with every result and license detail; office rows preserved; license/firm relationships deduplicated";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => NorthDakotaNdrecBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var count = NorthDakotaNdrecBulkImportService.CheckFile(path);
        progress?.Invoke(count);
        return Task.FromResult(count);
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => NorthDakotaNdrecBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<NorthDakotaNdrecBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown North Dakota roster file.");
        var indexRoot = Path.GetDirectoryName(Path.GetFullPath(checkpointPath))!;
        long received = 0;
        var phase = "Opening NDREC directory";
        long completed = 0;
        long? expected = null;
        void Report(string message, long rows, long? total)
        {
            phase = message; completed = rows; expected = total;
            recordProgress(message, rows, total);
        }

        Report("Opening NDREC directory in the collector browser", 0, null);
        await using var session = await (sessions ?? (token =>
            NorthDakotaNdrecBrowserSession.OpenAsync(Path.Combine(indexRoot, "browser-profile"), token)))(ct);
        var total = await SearchAsync();
        if (total is < 1 or > 500 * PageSize)
            throw new InvalidDataException($"North Dakota statewide search reported {total:N0} records; expected 1-{500 * PageSize:N0}.");
        var (rows, pages) = await ResultsAsync("Reading directory results");
        var campaignStartedAtUtc = await ScrapingCollectorKit.BeginCombinedCampaignAsync(
            indexRoot, State, ct);
        var gaps = new CampaignDetailGaps(detailGapDirectory ?? checkpointPath + ".unresolved");
        var details = new List<NorthDakotaNdrecRecord>();
        var fingerprints = new Dictionary<int, string>();
        var acquired = DateTimeOffset.UtcNow;
        var preferredDetailMode = DetailMode.Position;
        if (File.Exists(checkpointPath))
        {
            if (new FileInfo(checkpointPath).Length > 16 * 1024 * 1024)
                throw new InvalidDataException("North Dakota checkpoint exceeds its safety limit.");
            var checkpoint = JsonSerializer.Deserialize<Checkpoint>(
                await File.ReadAllBytesAsync(checkpointPath, ct))
                ?? throw new InvalidDataException("Empty North Dakota checkpoint.");
            if (checkpoint.Rows is null || checkpoint.Details is null
                || checkpoint.Details.Count > checkpoint.Rows.Count)
                throw new InvalidDataException("Invalid North Dakota checkpoint.");
            if (checkpoint.AcquiredAtUtc >= DateTimeOffset.UtcNow.AddHours(-24)
                && checkpoint.AcquiredAtUtc <= DateTimeOffset.UtcNow.AddMinutes(5)
                && checkpoint.Rows.SequenceEqual(rows)
                && checkpoint.Details.All(r => r is not null && r.Index >= 0 && r.Index < rows.Count && rows[r.Index].Matches(r))
                && checkpoint.Details.Select(r => r.Index).Distinct().Count() == checkpoint.Details.Count)
            {
                acquired = checkpoint.AcquiredAtUtc;
                var validDetails = new List<NorthDakotaNdrecRecord>();
                foreach (var detail in checkpoint.Details.ToArray())
                {
                    try { NorthDakotaNdrecBulkImportService.ValidateDetail(detail); }
                    catch (InvalidDataException) { continue; }
                    fingerprints[detail.Index] = ScrapingCollectorKit.CombinedFingerprint(
                        ScrapingCollectorKit.ListingFingerprint(rows[detail.Index]), detail);
                    validDetails.Add(detail);
                }
                details = validDetails;
                await SaveCheckpointAsync();
                Report($"Resuming {details.Count:N0} verified license details", details.Count, rows.Count);
            }
            else
                Report("Checkpoint expired or directory changed; collecting fresh details", 0, rows.Count);
        }
        try
        {
            await SaveCheckpointAsync();
            async Task RetrievePendingAsync()
            {
                var savedIndices = details.Select(detail => detail.Index).ToHashSet();
                var pending = rows.Where(row => !savedIndices.Contains(row.Index)).ToArray();
                for (var index = 0; index < pending.Length; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    var row = pending[index];
                    var detail = await gaps.TryDetailAsync(row.LicenseNumber, async () =>
                    {
                        // NDREC's listed recordNumber skips ahead by (page-1)*pageSize while detail lookups appear to
                        // be positional; try each addressing mode, accept only a license match, and remember the winner.
                        string? firstError = null;
                        var tried = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var mode in DetailModeOrder(preferredDetailMode))
                        {
                            var recNo = mode == DetailMode.Position
                                ? row.Index.ToString(CultureInfo.InvariantCulture) : row.RecordNumber;
                            if (mode != DetailMode.ReloadPage && !tried.Add(recNo)) continue;
                            if (mode == DetailMode.ReloadPage)
                                await CallAsync(() => session.PageAsync(row.Index / PageSize + 1, PageSize, ct));
                            var json = await CallAsync(() => session.DetailAsync(recNo, ct));
                            CampaignDetailGaps.RejectAccessChallenge(json);
                            try
                            {
                                var parsed = ParseDetail(json, row);
                                NorthDakotaNdrecBulkImportService.ValidateDetail(parsed);
                                preferredDetailMode = mode;
                                return parsed;
                            }
                            catch (DetailMismatch ex)
                            {
                                firstError ??= ex.Message;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or JsonException or KeyNotFoundException)
                            {
                                throw new RejectedCampaignDetail(ex.Message);
                            }
                        }
                        throw new RejectedCampaignDetail(firstError ?? "North Dakota license detail was not returned.");
                    }, message => recordProgress(message, details.Count, rows.Count), ct, row.Name);
                    if (detail is not null)
                    {
                        details.Add(detail);
                        fingerprints[detail.Index] = ScrapingCollectorKit.CombinedFingerprint(
                            ScrapingCollectorKit.ListingFingerprint(rows[detail.Index]), detail);
                    }
                    Report("Retrieving license details", details.Count, rows.Count);
                    if (index % 20 == 19) await SaveCheckpointAsync();
                }
            }
            await RetrievePendingAsync();
            if (details.Count != rows.Count)
            {
                Report($"North Dakota end-of-run retry for {rows.Count - details.Count:N0} deferred details",
                    details.Count, rows.Count);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                await RetrievePendingAsync();
            }
            // Session-indexed detail record numbers are only safe while the complete result sequence stays stable.
            var (verified, verifiedPages) = await ResultsAsync("Rechecking directory results");
            if (pages != verifiedPages || !rows.SequenceEqual(verified))
            {
                details.Clear();
                throw new InvalidDataException("North Dakota directory changed during collection; retry with fresh details.");
            }
            await SaveCheckpointAsync();
            var capturedIndices = details.Select(detail => detail.Index).ToHashSet();
            var missingLicenses = rows.Where(row => !capturedIndices.Contains(row.Index))
                .Select(row => row.LicenseNumber).ToHashSet(StringComparer.Ordinal);
            foreach (var detail in details)
                if (!missingLicenses.Contains(detail.LicenseNumber)) gaps.Resolve(detail.LicenseNumber);
            if (details.Count != rows.Count) throw CampaignDetailGaps.Incomplete(rows.Count - details.Count);
            var capture = new NorthDakotaNdrecCapture(NorthDakotaNdrecBulkImportService.SourcePage, acquired,
                "%%", "", PageSize, pages, rows.Count, details.OrderBy(detail => detail.Index).ToList());
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(output, capture, cancellationToken: ct);
            if (NorthDakotaNdrecBulkImportService.CheckFile(path) != rows.Count)
                throw new InvalidDataException("North Dakota capture is incomplete.");
            File.Delete(checkpointPath);
            ScrapingCollectorKit.CompleteCombinedCampaign(indexRoot, State);
            var bytes = new FileInfo(path).Length;
            Report("North Dakota update complete; every listing has a detail from this campaign",
                rows.Count, rows.Count);
            Report("Complete directory and license details validated", rows.Count, rows.Count);
            progress(bytes, bytes);
            return new(bytes, null, null);
        }
        catch
        {
            // Persist even on cancellation so a later run can resume after revalidating result identities.
            await SaveCheckpointAsync(CancellationToken.None);
            if (File.Exists(path)) File.Delete(path);
            throw;
        }

        async Task SaveCheckpointAsync(CancellationToken? saveCancellation = null)
        {
            var saveCt = saveCancellation ?? ct;
            Directory.CreateDirectory(indexRoot);
            await ScrapingCollectorKit.SaveJsonAsync(checkpointPath,
                new Checkpoint(acquired, rows, details,
                    campaignStartedAtUtc, fingerprints), saveCt);
            if (rows.Count > 0)
                await ScrapingCollectorKit.SaveTypeTotalsAsync(indexRoot, rows, row => row.LicenseType,
                    details.Select(detail => rows[detail.Index]), saveCt);
        }

        async Task<int> SearchAsync()
        {
            var recovery = new CollectionRequestRecovery(message => recordProgress($"{phase}: {message}", completed, expected));
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try { return await session.SearchAsync(message => Report(message, completed, expected), ct); }
                catch (Exception ex) when (CollectionRequestRecovery.IsRecoverable(ex, ct))
                {
                    if (!await recovery.WaitToRetryAsync(ex, ct)) throw;
                }
            }
        }

        async Task<string> CallAsync(Func<Task<string>> call)
        {
            var recovery = new CollectionRequestRecovery(message => recordProgress($"{phase}: {message}", completed, expected));
            var reverified = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var body = await call();
                    if (string.IsNullOrWhiteSpace(body) || body.Length > 2 * 1024 * 1024)
                        throw new InvalidDataException("North Dakota API response is empty or exceeds the 2 MiB limit.");
                    if (Interlocked.Add(ref received, body.Length) > 128L * 1024 * 1024)
                        throw new InvalidDataException("North Dakota acquisition exceeds its safety limit.");
                    progress(received, null);
                    // NDREC answers an expired search session with an empty records array (its page then shows the
                    // reCAPTCHA search form again); only an empty answer right after re-verification is a real result.
                    if (!reverified && HasNoRecords(body))
                        throw new NorthDakotaNdrecVerificationRequired("North Dakota search session expired.");
                    return body;
                }
                catch (NorthDakotaNdrecVerificationRequired)
                {
                    var (resumePhase, resumeRows, resumeTotal) = (phase, completed, expected);
                    var current = await SearchAsync();
                    if (current != total)
                        throw new InvalidDataException(
                            $"North Dakota directory total changed from {total:N0} to {current:N0} after re-verification; retry with fresh details.");
                    reverified = true;
                    Report($"Verification accepted; resuming: {resumePhase}", resumeRows, resumeTotal);
                }
                catch (Exception ex) when (CollectionRequestRecovery.IsRecoverable(ex, ct))
                {
                    if (!await recovery.WaitToRetryAsync(ex, ct)) throw;
                }
            }
        }

        async Task<(List<DirectoryRow> Rows, int Pages)> ResultsAsync(string message)
        {
            var result = new List<DirectoryRow>();
            var pageCount = (total + PageSize - 1) / PageSize;
            for (var number = 1; number <= pageCount; number++)
            {
                var json = await CallAsync(() => session.PageAsync(number, PageSize, ct));
                var records = Records(json);
                var expectedRows = number < pageCount ? PageSize : total - (pageCount - 1) * PageSize;
                if (records.Length != expectedRows)
                    throw new InvalidDataException(
                        $"North Dakota results page {number} returned {records.Length} rows; expected {expectedRows} of {total:N0}.");
                foreach (var record in records)
                {
                    var row = new DirectoryRow(result.Count, Field(record, "name"), Field(record, "type"),
                        Field(record, "lic"), Field(record, "company"), Field(record, "firm"),
                        Field(record, "city"), Field(record, "state"), Field(record, "recordNumber"));
                    if (row.Name.Length == 0 || row.LicenseNumber.Length == 0 || row.RecordNumber.Length == 0)
                        throw new InvalidDataException($"North Dakota result row {result.Count + 1} omitted its name, license or record number.");
                    if (row.LicenseType is not ("Salesperson" or "Broker" or "Broker Associate"))
                        throw new InvalidDataException(
                            $"North Dakota result row {result.Count + 1} has unsupported license type '{row.LicenseType}'.");
                    result.Add(row);
                }
                Report(message, result.Count, total);
            }
            if (result.Select(row => row.RecordNumber).Distinct(StringComparer.Ordinal).Count() != result.Count)
                throw new InvalidDataException("North Dakota result record numbers are not unique.");
            return (result, pageCount);
        }
    }

    private enum DetailMode { Position, ListedNumber, ReloadPage }

    private sealed class DetailMismatch(string message) : Exception(message);

    private static IEnumerable<DetailMode> DetailModeOrder(DetailMode preferred) =>
        new[] { preferred }.Concat(Enum.GetValues<DetailMode>().Where(mode => mode != preferred));

    internal static NorthDakotaNdrecRecord ParseDetail(string json, DirectoryRow row)
    {
        var records = Records(json);
        if (records.Length != 1)
            throw new InvalidDataException($"North Dakota license detail for result {row.Index + 1} returned {records.Length} records.");
        var detail = records[0];
        if (Field(detail, "lic") != row.LicenseNumber)
            throw new DetailMismatch($"North Dakota license detail does not match result {row.Index + 1}.");
        var status = Field(detail, "statDisplay");
        if (status.Length == 0) status = Field(detail, "stat");
        var cityLine = Join(" ", Join(", ", Field(detail, "city"), Field(detail, "state")), Field(detail, "zip"));
        var address = Join(" ", Field(detail, "address"), cityLine);
        var renewal = Field(detail, "ren");
        var expiration = renewal.Length == 4 && renewal.All(char.IsAsciiDigit) ? "12/31/" + renewal : Date(renewal);
        return new(row.Index, row.Name, row.LicenseType, row.LicenseNumber, row.Company, row.FirmNumber,
            row.City, row.AddressState, status, Date(Field(detail, "iss")), expiration, address,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))),
            Optional(Field(detail, "phone")), Optional(Field(detail, "email")), Optional(Field(detail, "dba")));
    }

    private static bool HasNoRecords(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("records", out var records)
                && records.ValueKind == JsonValueKind.Array && records.GetArrayLength() == 0;
        }
        catch (JsonException) { return false; }
    }

    private static JsonElement[] Records(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("North Dakota API response omitted its records array.");
        return records.EnumerateArray().Select(record => record.Clone()).ToArray();
    }

    internal static string Field(JsonElement record, string name)
    {
        if (!record.TryGetProperty(name, out var value)) return "";
        var raw = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => ""
        };
        return Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(raw, "<[^>]*>", " ",
            RegexOptions.Singleline, TimeSpan.FromSeconds(2))), @"\s+", " ",
            RegexOptions.None, TimeSpan.FromSeconds(2)).Trim();
    }

    private static string Date(string value)
    {
        if (value.Length == 0) return "";
        string[] formats = ["MM/dd/yyyy", "M/d/yyyy", "MM/d/yyyy", "M/dd/yyyy", "yyyy-MM-dd",
            "yyyy-MM-ddTHH:mm:ss", "M/d/yyyy h:mm:ss tt", "MM/dd/yyyy hh:mm:ss tt"];
        return DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)
            : value;
    }

    private static string Join(string separator, string left, string right) =>
        left.Length == 0 ? right : right.Length == 0 ? left : left + separator + right;
    private static string? Optional(string value) => value.Length == 0 ? null : value;

    public sealed record DirectoryRow(int Index, string Name, string LicenseType, string LicenseNumber,
        string Company, string FirmNumber, string City, string AddressState, string RecordNumber = "")
    {
        public bool Matches(NorthDakotaNdrecRecord record) => Index == record.Index && Name == record.Name
            && LicenseType == record.LicenseType && LicenseNumber == record.LicenseNumber
            && Company == record.Company && FirmNumber == record.FirmNumber
            && City == record.City && AddressState == record.AddressState;
    }
    public sealed record Checkpoint(DateTimeOffset AcquiredAtUtc, List<DirectoryRow> Rows,
        List<NorthDakotaNdrecRecord> Details, DateTimeOffset CampaignStartedAtUtc = default,
        Dictionary<int, string>? CombinedFingerprints = null);
}

/// <summary>
/// Runs NDREC's own directory API inside a normal collector browser after the administrator completes reCAPTCHA.
/// </summary>
public sealed class NorthDakotaNdrecBrowserSession : INorthDakotaNdrecSession
{
    private const string PostScript = @"([url, data]) => new Promise(resolve => {
        if (!window.jQuery) { resolve({ status: 0, body: 'jQuery unavailable' }); return; }
        jQuery.ajax({ type: 'POST', url, data, dataType: 'text', timeout: 45000,
            contentType: 'application/x-www-form-urlencoded; charset=UTF-8',
            success: (body, _, xhr) => resolve({ status: xhr.status, body: String(body) }),
            error: xhr => resolve({ status: xhr.status || 0, body: '' }) });
    })";
    private readonly IPlaywright playwright;
    private readonly CollectorBrowser browser;
    private IPage page;

    private NorthDakotaNdrecBrowserSession(IPlaywright playwright, CollectorBrowser browser, IPage page)
    {
        this.playwright = playwright;
        this.browser = browser;
        this.page = page;
    }

    public static async Task<INorthDakotaNdrecSession> OpenAsync(string profileRoot, CancellationToken ct)
    {
        var playwright = await Playwright.CreateAsync();
        try
        {
            var browser = await CollectorBrowser.OpenAsync(playwright, profileRoot, ct);
            var page = browser.Context.Pages.FirstOrDefault(value => !value.IsClosed)
                ?? await browser.Context.NewPageAsync();
            return new NorthDakotaNdrecBrowserSession(playwright, browser, page);
        }
        catch
        {
            playwright.Dispose();
            throw;
        }
    }

    public async Task<int> SearchAsync(Action<string> report, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (page.IsClosed) page = await browser.Context.NewPageAsync();
            // Reuse a reCAPTCHA the administrator already solved on the visible page instead of reloading it away.
            if (!await HasTokenAsync())
            {
                await page.GotoAsync(NorthDakotaNdrecBulkImportService.SourcePage, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 45_000
                });
                await page.BringToFrontAsync();
                report(NorthDakotaNdrecBulkRosterProvider.VerificationMessage);
            }
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (page.IsClosed) break;
                if (await HasTokenAsync()) break;
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            if (page.IsClosed) continue;
            await page.EvaluateAsync("() => { document.getElementById('inputLastName').value = '%%'; }");
            var verified = await PostAsync("/www/verify/recaptcha/", null);
            if (!verified.Trim().Equals("True", StringComparison.OrdinalIgnoreCase))
            {
                report("North Dakota: verification was not accepted; complete the normal verification again");
                await page.EvaluateAsync("() => window.grecaptcha && grecaptcha.reset && grecaptcha.reset()");
                continue;
            }
            var json = await PostAsync("ajax/", null);
            // Clear the spent token so a later expiry never mistakes it for a fresh administrator solve.
            try { await page.EvaluateAsync("() => window.grecaptcha && grecaptcha.reset && grecaptcha.reset()"); }
            catch (PlaywrightException) { }
            using var document = JsonDocument.Parse(json);
            var count = NorthDakotaNdrecBulkRosterProvider.Field(
                document.RootElement.GetProperty("records")[0], "count");
            return int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var total)
                ? total
                : throw new InvalidDataException("North Dakota search did not report a record count.");
        }
    }

    private async Task<bool> HasTokenAsync()
    {
        if (page.IsClosed
            || !page.Url.StartsWith(NorthDakotaNdrecBulkImportService.SourcePage, StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            return (await page.EvaluateAsync<string>(
                "() => (window.grecaptcha && grecaptcha.getResponse && grecaptcha.getResponse()) || ''")).Length > 0;
        }
        catch (PlaywrightException) { return false; }
    }

    public Task<string> PageAsync(int pageNumber, int pageSize, CancellationToken ct) =>
        PostAsync("ajax/", new Dictionary<string, string>
        {
            ["action"] = "verifyPage",
            ["pageNo"] = pageNumber.ToString(CultureInfo.InvariantCulture),
            ["recsPage"] = pageSize.ToString(CultureInfo.InvariantCulture)
        });

    public async Task<string> DetailAsync(string recordNumber, CancellationToken ct)
    {
        await Task.Delay(ScrapingCollectorKit.DetailPacing, ct);
        return await PostAsync("ajax/", new Dictionary<string, string> { ["recNo"] = recordNumber, ["action"] = "verifyDetail" });
    }

    private async Task<string> PostAsync(string url, Dictionary<string, string>? fields)
    {
        if (page.IsClosed) throw new NorthDakotaNdrecVerificationRequired("The collector browser page was closed.");
        JsonElement response;
        try
        {
            // A null payload submits the page's own search form, which carries the reCAPTCHA response.
            response = fields is null
                ? await page.EvaluateAsync<JsonElement>(
                    $"url => ({PostScript})([url, jQuery('#form').serialize()])", url)
                : await page.EvaluateAsync<JsonElement>(PostScript, new object[] { url, fields });
        }
        catch (PlaywrightException ex) when (page.IsClosed)
        {
            throw new NorthDakotaNdrecVerificationRequired("The collector browser page was closed: " + ex.Message);
        }
        var status = response.GetProperty("status").GetInt32();
        var body = response.GetProperty("body").GetString() ?? "";
        if (status is 401 or 403)
            throw new NorthDakotaNdrecVerificationRequired($"North Dakota session returned HTTP {status}.");
        if (status == 0)
            throw new HttpRequestException($"North Dakota request to {url} did not complete: {body}");
        if (status != 200)
            throw new HttpRequestException($"North Dakota request to {url} returned HTTP {status}.", null,
                (HttpStatusCode)status);
        return body;
    }

    public async ValueTask DisposeAsync()
    {
        try { await browser.DisposeAsync(); }
        finally { playwright.Dispose(); }
    }
}
