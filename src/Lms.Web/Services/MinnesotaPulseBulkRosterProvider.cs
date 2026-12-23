using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class MinnesotaPulseBulkRosterProvider(string? checkpointRoot = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    private static readonly TimeSpan Pacing = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex ResultRange = new(
        @"Displaying\s+(\d+)\s*-\s*(\d+)\s*\(of\s+(\d+)\s+matching records\)",
        RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Uri SearchUri = new(MinnesotaPulseBulkImportService.SourcePage);
    public sealed record Scope(string Name, string Code, string EntityType);
    private sealed record PageCheckpoint(
        int Page, int Total, string[] EntityIds, Dictionary<string, string>? Fingerprints = null);

    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), true,
        "Completed listing pages and profile details are reused after category/count identity revalidation.");
    public bool SupportsDownload => false;
    public TimeSpan DownloadTimeout => TimeSpan.FromDays(14);
    public string State => MinnesotaPulseBulkImportService.State;
    public string ArchiveFolder => "minnesota-pulse-bulk";
    public string ParserVersion => MinnesotaPulseBulkImportService.ParserVersion;
    public string Layout => "Blocked during Minnesota's PULSE-to-Sircon migration; native full-detail PULSE parser and incremental checkpoints are retained for source recovery";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => MinnesotaPulseBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Minnesota capture file.");
        var count = MinnesotaPulseBulkImportService.CheckFile(path, ct);
        progress?.Invoke(count);
        return Task.FromResult(count);
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        MinnesotaPulseBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<MinnesotaPulseBulkImportService>()
            .ImportArchiveAsync(root, ct, progress, staged);
    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Minnesota capture file.");
        if (File.Exists(path)) throw new IOException("Minnesota capture output already exists.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("Minnesota PULSE collection requires an anonymous cookie session.");

        FileStream? lease = null;
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var checkpointLease = lease;
        var root = checkpointRoot ?? Path.Combine(Path.GetTempPath(),
            "lms-minnesota-pulse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var cookies = new CookieContainer();
        var allProfiles = new Dictionary<string, MinnesotaPulseBulkImportService.Profile>(
            StringComparer.Ordinal);
        var warnings = new List<string>();
        var sourceRows = 0;
        var initial = await ReadAsync(SearchUri, null, "opening PULSE search", ct);
        var scopes = DiscoverScopes(initial);
        if (scopes.Count == 0)
            throw new InvalidDataException("Minnesota PULSE exposed no supported real-estate categories.");
        foreach (var scope in scopes)
        {
            ct.ThrowIfCancellationRequested();
            var listings = await CollectScopeAsync(scope, initial, root, ct, recordProgress);
            var previous = await ScrapingCollectorKit.LoadListingIndexAsync(root, scope.Name, ct);
            var delta = ScrapingCollectorKit.CompareListingIndexes(previous, listings);
            var combinedIndex = new Dictionary<string, string>(StringComparer.Ordinal);
            recordProgress($"{scope.Name} listing delta: {delta.Added:N0} new, "
                + $"{delta.Changed:N0} changed, {delta.Unchanged:N0} unchanged, "
                + $"{delta.Removed:N0} removed", allProfiles.Count, sourceRows);
            var detailIndex = ScrapingCollectorKit.TrackDetailIndex($"Minnesota PULSE {scope.Name}", listings.Count);
            var deferred = 0;
            if (detailIndex.Total > 0)
                recordProgress(detailIndex.StartingMessage(), allProfiles.Count, sourceRows);
            foreach (var (id, fingerprint) in listings)
            {
                ct.ThrowIfCancellationRequested();
                var checkpoint = CheckpointPath(root, scope, id);
                var saved = await ScrapingCollectorKit.LoadDetailCheckpointAsync<
                    MinnesotaPulseBulkImportService.Profile>(
                    checkpoint, ct);
                var disposition = saved is not null
                    && saved.Detail.DetailError is null
                    && saved.Detail.Licenses is { Count: > 0 }
                    && string.Equals(saved.CombinedFingerprint,
                        ScrapingCollectorKit.CombinedFingerprint(fingerprint, saved.Detail),
                        StringComparison.OrdinalIgnoreCase)
                        ? ListingDeltaDisposition.Unchanged
                        : saved is null && !previous.ContainsKey(id)
                            ? ListingDeltaDisposition.New
                            : ListingDeltaDisposition.Changed;
                if (disposition == ListingDeltaDisposition.Unchanged && saved is not null)
                {
                    allProfiles[id] = saved.Detail;
                    combinedIndex[id] = saved.CombinedFingerprint
                        ?? ScrapingCollectorKit.CombinedFingerprint(fingerprint, saved.Detail);
                    if (detailIndex.MarkReused())
                        recordProgress(detailIndex.Message(detailIndex.Scanned - deferred, deferred),
                            allProfiles.Count, sourceRows);
                    continue;
                }
                var profile = await ScrapingCollectorKit.RetryOrDeferAsync(
                    State, id,
                    async () => await FetchProfileAsync(
                        scope, id, uri => ReadAsync(uri, null, $"detail {id}", ct)),
                    error => DeferredProfile(scope, id, error),
                    message => recordProgress(message, allProfiles.Count, sourceRows), ct);
                await ScrapingCollectorKit.SaveDetailCheckpointAsync(
                    checkpoint, profile, fingerprint, ct);
                combinedIndex[id] = ScrapingCollectorKit.CombinedFingerprint(
                    fingerprint, profile);
                allProfiles[id] = profile;
                detailIndex.MarkFetched();
                if (profile.DetailError is not null)
                {
                    deferred++;
                    warnings.Add($"Deferred Minnesota PULSE detail {id}: {profile.DetailError}");
                }
                recordProgress($"{detailIndex.Message(detailIndex.Scanned - deferred, deferred)}; {id}",
                    allProfiles.Count, sourceRows);
                await Task.Delay(Pacing, ct);
            }
            if (detailIndex.Total > 0)
                recordProgress(detailIndex.CompleteMessage(detailIndex.Scanned - deferred, deferred),
                    allProfiles.Count, sourceRows);
            await ScrapingCollectorKit.SaveListingIndexAsync(root, scope.Name, combinedIndex, ct);
            foreach (var obsolete in ScrapingCollectorKit.ObsoleteDetailCheckpoints(
                         root, scope.Name, listings.Keys))
                File.Delete(obsolete);
        }

        var profiles = allProfiles.Values.OrderBy(value => value.EntityId, StringComparer.Ordinal).ToList();
        var licenses = profiles.SelectMany(profile => profile.Licenses ?? []).Count();
        if (profiles.Count == 0 || licenses == 0)
            throw new InvalidDataException("Minnesota PULSE capture returned no verified profiles or licenses.");
        var capture = new MinnesotaPulseBulkImportService.Capture(
            State, "Minnesota PULSE all observed real-estate categories with profile details",
            MinnesotaPulseBulkImportService.ParserVersion, profiles.Count, licenses, profiles,
            warnings.ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, true);
        await JsonSerializer.SerializeAsync(output, capture, cancellationToken: ct);
        await output.DisposeAsync();
        var bytes = new FileInfo(path).Length;
        progress(bytes, bytes);
        recordProgress($"Minnesota complete: {profiles.Count:N0} profiles, {licenses:N0} exact licenses, "
            + $"{warnings.Count:N0} deferred details", licenses, licenses);
        return new(bytes, null, null);

        async Task<string> ReadAsync(
            Uri uri, IReadOnlyList<KeyValuePair<string, string>>? fields, string phase, CancellationToken token)
        {
            var recovery = new CollectionRequestRecovery(
                message => recordProgress($"Minnesota {phase}: {message}", allProfiles.Count, sourceRows));
            for (;;)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    await Task.Delay(Pacing, timeout.Token);
                    using var request = new HttpRequestMessage(
                        fields is null ? HttpMethod.Get : HttpMethod.Post, uri);
                    var cookie = cookies.GetCookieHeader(uri);
                    if (cookie.Length > 0) request.Headers.Add("Cookie", cookie);
                    if (fields is not null)
                        request.Content = new FormUrlEncodedContent(fields);
                    using var response = await client.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.RequestMessage?.RequestUri?.Host != SearchUri.Host)
                        throw new InvalidDataException("Minnesota PULSE redirected away from its official host.");
                    CollectionRequestRecovery.EnsureSuccess(response, "Minnesota PULSE");
                    if (response.Headers.TryGetValues("Set-Cookie", out var values))
                        foreach (var value in values) cookies.SetCookies(uri, value);
                    if (response.Content.Headers.ContentLength > 2L * 1024 * 1024)
                        throw new InvalidDataException("Minnesota PULSE page exceeds 2 MiB.");
                    var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                    if (bytes.Length > 2L * 1024 * 1024)
                        throw new InvalidDataException("Minnesota PULSE page exceeds 2 MiB.");
                    var html = Encoding.UTF8.GetString(bytes);
                    if (Regex.IsMatch(Text(html), @"captcha|access denied|service not available|verify you are human",
                            RegexOptions.IgnoreCase, RegexTimeout))
                        throw new InvalidDataException("Minnesota PULSE requires access recovery or intervention.");
                    return html;
                }
                catch (Exception error) when (CollectionRequestRecovery.IsRecoverable(error, token))
                {
                    if (!await recovery.WaitToRetryAsync(error, token)) throw;
                }
            }
        }

        async Task<IReadOnlyDictionary<string, string>> CollectScopeAsync(
            Scope scope, string initial, string recordRoot, CancellationToken token,
            Action<string, long, long?> report)
        {
            var (action, fields) = SearchFields(initial, scope);
            var first = await PostAsync(action, fields, scope.Name, token);
            var firstSummary = ParsePage(first);
            var checkpoints = ScrapingCollectorKit.ScanProgressPath(recordRoot, scope.Name);
            var listings = new Dictionary<string, string>(StringComparer.Ordinal);
            sourceRows += firstSummary.Total;
            for (var page = 1; page <= firstSummary.PageCount; page++)
            {
                var offset = (page - 1) * 10;
                var existing = await LoadPageCheckpointAsync(
                    checkpoints + "." + page.ToString(CultureInfo.InvariantCulture), token);
                if (existing is not null && existing.Total == firstSummary.Total
                    && existing.Fingerprints is not null)
                {
                    var rechecked = ParsePage(await NextPageAsync(first, scope, offset, token));
                    if (rechecked.Ids.SequenceEqual(existing.EntityIds, StringComparer.Ordinal)
                        && rechecked.Fingerprints.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                            .SequenceEqual(existing.Fingerprints.OrderBy(pair => pair.Key, StringComparer.Ordinal)))
                    {
                        foreach (var pair in existing.Fingerprints) listings.Add(pair.Key, pair.Value);
                        report($"{scope.Name}: page {page:N0}/{firstSummary.PageCount:N0} revalidated",
                            listings.Count, sourceRows);
                        continue;
                    }
                }
                var html = page == 1 ? first : await NextPageAsync(first, scope, offset, token);
                var parsed = ParsePage(html);
                if (parsed.Total != firstSummary.Total || parsed.Page != page)
                    throw new InvalidDataException(
                        $"Minnesota {scope.Name} page identity or total changed during collection.");
                foreach (var pair in parsed.Fingerprints) listings.Add(pair.Key, pair.Value);
                await ScrapingCollectorKit.SaveJsonAsync(
                    checkpoints + "." + page.ToString(CultureInfo.InvariantCulture),
                    new PageCheckpoint(page, parsed.Total, parsed.Ids, parsed.Fingerprints), token);
                report($"{scope.Name}: page {page:N0}/{parsed.PageCount:N0}; "
                    + $"{listings.Count:N0}/{parsed.Total:N0} listing identities",
                    listings.Count, sourceRows);
            }
            if (listings.Count != firstSummary.Total)
                throw new InvalidDataException(
                    $"Minnesota {scope.Name} listing did not reconcile to its reported total.");
            return listings;
        }

        Task<string> NextPageAsync(string first, Scope scope, int offset, CancellationToken token)
        {
            var (action, fields) = SearchResultFields(first);
            fields.RemoveAll(pair => pair.Key == "startIndex");
            fields.Add(new("startIndex", offset.ToString(CultureInfo.InvariantCulture)));
            return PostAsync(action, fields, $"{scope.Name} page", token);
        }

        async Task<string> PostAsync(
            string action, List<KeyValuePair<string, string>> fields, string phase, CancellationToken token)
            => await ReadAsync(new Uri(SearchUri, action), fields, phase, token);
    }

    private async Task<MinnesotaPulseBulkImportService.Profile> FetchProfileAsync(
        Scope scope, string id, Func<Uri, Task<string>> read)
    {
        var detailUri = BuildDetailUri(scope, id);
        var html = await read(detailUri);
        var raw = Encoding.UTF8.GetBytes(html);
        var licenses = ParseLicenseTables(html);
        var (name, address, mailing, phone, employer, associations) = ParseProfileDetails(html);
        if (string.IsNullOrWhiteSpace(name) || licenses.Count == 0)
            throw new InvalidDataException($"Minnesota PULSE detail {id} is missing identity or license tables.");
        return new(
            id, name, detailUri.AbsoluteUri, DateTimeOffset.UtcNow,
            Convert.ToHexString(SHA256.HashData(raw)), licenses, scope.EntityType, scope.Name,
            address, mailing, phone, employer, associations);
    }

    private static async Task<PageCheckpoint?> LoadPageCheckpointAsync(string path, CancellationToken ct) =>
        await ScrapingCollectorKit.LoadJsonAsync<PageCheckpoint>(path, ct);

    public static (string Action, List<KeyValuePair<string, string>> Fields) SearchFields(
        string html, Scope scope)
    {
        var form = FindForm(html, form => HasInput(form, "maxRecords"));
        var fields = Inputs(form).Where(pair => pair.Key != "licenseType").ToList();
        fields.Add(new("entityType", scope.EntityType));
        fields.Add(new("licenseType", scope.Code));
        fields.Add(new("buttons.search.name", "Next>>"));
        return (FormAction(form), fields);
    }

    private static (string Action, List<KeyValuePair<string, string>> Fields) SearchResultFields(string html)
    {
        var form = FindForm(html, candidate => Attribute(candidate, "name") == "searchResultsForm");
        return (FormAction(form), Inputs(form));
    }

    public static IReadOnlyList<Scope> DiscoverScopes(string html)
    {
        var forms = Regex.Matches(html, @"<form\b[^>]*>[\s\S]*?</form>",
            RegexOptions.IgnoreCase, RegexTimeout).Select(match => match.Value).ToArray();
        var scopes = new Dictionary<string, Scope>(StringComparer.OrdinalIgnoreCase);
        foreach (var form in forms)
        {
            foreach (Match select in Regex.Matches(form,
                @"<select\b[^>]*name=""?licenseType""?[^>]*>([\s\S]*?)</select>",
                RegexOptions.IgnoreCase, RegexTimeout))
            {
                foreach (Match option in Regex.Matches(select.Groups[1].Value,
                    @"<option\b([^>]*)>([\s\S]*?)</option>", RegexOptions.IgnoreCase, RegexTimeout))
                {
                    var code = Attribute(option.Groups[1].Value, "value");
                    var label = Text(option.Groups[2].Value);
                    if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(label)
                        || !Regex.IsMatch(label, @"Real Est|Real Estate|Closing Agent|Limited Broker|Proprietor",
                            RegexOptions.IgnoreCase, RegexTimeout))
                        continue;
                    var business = Regex.IsMatch(label, @"Company|Proprietor|Limited Broker",
                        RegexOptions.IgnoreCase, RegexTimeout);
                    scopes.TryAdd(label, new(label, code, business ? "AG" : "IL"));
                }
            }
        }
        return scopes.Values.OrderBy(scope => scope.EntityType == "AG" ? 1 : 0)
            .ThenBy(scope => scope.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static (int Page, int PageCount, int Total, string[] Ids,
        Dictionary<string, string> Fingerprints) ParsePage(string html)
    {
        var match = ResultRange.Match(Text(html));
        if (!match.Success) throw new InvalidDataException("Minnesota PULSE result range is missing.");
        var first = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var last = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var total = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        if (first < 1 || last < first || total < last) throw new InvalidDataException("Minnesota PULSE result range is invalid.");
        var rows = Regex.Matches(html, @"<tr\b[^>]*>([\s\S]*?)</tr>",
                RegexOptions.IgnoreCase, RegexTimeout).Select(match => match.Groups[1].Value).ToArray();
        var fingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var identity = Regex.Match(row,
                @"select(?:Individual|Firm)[^""']*?criteriaId=(\d+)",
                RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeout);
            if (!identity.Success) continue;
            var id = identity.Groups[1].Value;
            if (!fingerprints.TryAdd(id, ScrapingCollectorKit.ListingFingerprint(Text(row))))
                throw new InvalidDataException($"Minnesota result {id} is duplicated on one page.");
        }
        var ids = fingerprints.Keys.OrderBy(key => int.Parse(key, CultureInfo.InvariantCulture)).ToArray();
        if (ids.Length != last - first + 1)
            throw new InvalidDataException("Minnesota PULSE detail-link count differs from its result range.");
        return ((first - 1) / 10 + 1, Math.Max(1, (total + 9) / 10), total, ids, fingerprints);
    }

    public static List<MinnesotaPulseBulkImportService.License> ParseLicenseTables(string html)
    {
        var values = new List<MinnesotaPulseBulkImportService.License>();
        foreach (Match table in Regex.Matches(html, @"<table\b[^>]*>([\s\S]*?)</table>",
                     RegexOptions.IgnoreCase, RegexTimeout))
        {
            var rows = Regex.Matches(table.Groups[1].Value, @"<tr\b[^>]*>([\s\S]*?)</tr>",
                    RegexOptions.IgnoreCase, RegexTimeout)
                .Select(row => Cells(row.Groups[1].Value)).Where(row => row.Count > 0).ToArray();
            var header = rows.FirstOrDefault(row => row.Contains("License Number"));
            if (header is null) continue;
            var type = Text(Regex.Match(table.Groups[1].Value,
                @"<caption\b[^>]*>([\s\S]*?)</caption>", RegexOptions.IgnoreCase, RegexTimeout)
                .Groups[1].Value);
            if (string.IsNullOrWhiteSpace(type)) throw new InvalidDataException("Minnesota license table caption is missing.");
            foreach (var row in rows.Skip(Array.IndexOf(rows, header) + 1))
            {
                if (row.Count != 6 || !row[0].All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(row[2]))
                    throw new InvalidDataException("Minnesota profile license row changed.");
                values.Add(new(row[0], type, row[2], Date(row[1]), Date(row[5]), Date(row[4])));
            }
        }
        if (values.Count == 0) throw new InvalidDataException("Minnesota profile has no exact license tables.");
        return values;
    }

    private static (string Name, string? BusinessAddress, string? MailingAddress, string? Phone,
        string? Employer, string[] Associations) ParseProfileDetails(string html)
    {
        string? Label(string label)
        {
            var match = Regex.Match(html,
                @"(?:<th\b[^>]*>|<td\b[^>]*>|<label\b[^>]*>|<div\b[^>]*>)\s*"
                + Regex.Escape(label) + @"[^<]*(?:</th>|</td>|</label>|</div>)\s*"
                + @"(?:<td\b[^>]*>|<dd\b[^>]*>|<div\b[^>]*>)([\s\S]*?)(?:</td>|</dd>|</div>)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            return match.Success ? Text(match.Groups[1].Value) : null;
        }
        var name = Label("Name") ?? Label("Entity Name") ?? "";
        var associations = Regex.Matches(html, @"Employer[^<]*</[^>]+>\s*<[^>]+>([^<]+)",
                RegexOptions.IgnoreCase, RegexTimeout)
            .Select(match => WebUtility.HtmlDecode(match.Groups[1].Value).Trim())
            .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        return (name, Label("Business Location Address"), Label("Mailing Address"),
            Label("Phone Number"), Label("Employer"), associations);
    }

    private static MinnesotaPulseBulkImportService.Profile DeferredProfile(Scope scope, string id, string error) =>
        new(id, id, BuildDetailUri(scope, id).AbsoluteUri, DateTimeOffset.UtcNow, new string('0', 64), [],
            scope.EntityType, scope.Name, DetailError: error);

    private static string CheckpointPath(string root, Scope scope, string id) =>
        ScrapingCollectorKit.CheckpointPath(root, scope.Name, id);

    private static Uri BuildDetailUri(Scope scope, string id)
    {
        var method = scope.EntityType == "AG" ? "selectFirm" : "selectIndividual";
        return new Uri(SearchUri, $"/Inquiry/producerInformationSimple.do?method={method}"
            + "&enableSearchEntity=true&criteriaNextAction=producerInformationSimple"
            + "&displayEntityTypes=Y&licenseType={Uri.EscapeDataString(scope.Code)}"
            + $"&entityType={scope.EntityType}&criteriaId={id}&navigationHistoryLevel=2");
    }

    private static string FindForm(string html, Func<string, bool> predicate)
    {
        var forms = Regex.Matches(html, @"<form\b[^>]*>[\s\S]*?</form>",
                RegexOptions.IgnoreCase, RegexTimeout).Select(match => match.Value).ToArray();
        return forms.Single(predicate);
    }

    private static List<KeyValuePair<string, string>> Inputs(string form) =>
        Regex.Matches(form, @"<input\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeout)
            .Select(match => match.Value)
            .Select(tag => (Type: Attribute(tag, "type"), Name: Attribute(tag, "name"), Value: Attribute(tag, "value")))
            .Where(item => item.Name is not null
                && item.Type is not ("submit" or "button" or "radio" or "image"))
            .Select(item => new KeyValuePair<string, string>(item.Name!, item.Value ?? ""))
            .ToList();

    private static bool HasInput(string form, string name) =>
        Inputs(form).Any(pair => pair.Key == name);

    private static string FormAction(string form) =>
        new Uri(SearchUri, WebUtility.HtmlDecode(Attribute(
            Regex.Match(form, @"<form\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeout).Value,
            "action") ?? SearchUri.ToString())).AbsoluteUri;

    private static string? Attribute(string tag, string name)
    {
        var match = Regex.Match(tag, @"\b" + Regex.Escape(name) + @"=""([^""]*)""",
            RegexOptions.IgnoreCase, RegexTimeout);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }

    private static string Text(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(
            Regex.Replace(html, @"<script\b[^>]*>[\s\S]*?</script>|<style\b[^>]*>[\s\S]*?</style>",
                " ", RegexOptions.IgnoreCase, RegexTimeout),
            @"<[^>]+>", " ", RegexOptions.Singleline, RegexTimeout)).Trim();

    private static DateOnly? Date(string? value) =>
        DateOnly.TryParseExact(Text(value ?? ""), ["yyyy-MM-dd", "MM/dd/yyyy", "M/d/yyyy"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static List<string> Cells(string row) =>
        Regex.Matches(row, @"<(?:td|th)\b[^>]*>([\s\S]*?)(?:</td>|</th>)",
                RegexOptions.IgnoreCase, RegexTimeout)
            .Select(match => Text(match.Groups[1].Value))
            .ToList();
}

public sealed class MinnesotaBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class MinnesotaLegacyBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<MinnesotaBulkCollectionOptions> options,
    ILogger<MinnesotaLegacyBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new MinnesotaPulseBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "minnesota-pulse-bulk")
                : options.Value.ArchiveDirectory, "checkpoints")), schedules);
