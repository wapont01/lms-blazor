using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class NorthCarolinaNcrecBulkRosterProvider(
    string archiveRoot, string? checkpointRoot = null, string? detailGapDirectory = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    private const string CurrentCapture = "20261119-current-broker-reconciliation";
    private const string DetailUrl =
        "https://license.ncrec.gov/ncrec/oecgi3.exe/O4W_WRAPPER?ID=O4W_LIC_SHOW_DETAIL_CMP&LIC_NO=";
    private static readonly TimeSpan Pacing = TimeSpan.FromSeconds(1);
    private static readonly Regex Row = new(
        @"<tr\b[^>]*>(.*?)</tr>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex Link = new(
        @"href=""O4W_WRAPPER\?ID=O4W_LIC_SHOW_DETAIL_CMP&LIC_NO=(\d+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Cell = new(
        @"<td\b[^>]*>(.*?)</td>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromDays(3650), true,
        "Retained exact-name/license detail evidence is reused indefinitely while its live listing identity remains unchanged; missing or mismatched identities are retried.");
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => TimeSpan.FromHours(24);
    public string State => NorthCarolinaNcrecBulkImportService.State;
    public string ArchiveFolder => "north-carolina-ncrec-bulk";
    public string ParserVersion => NorthCarolinaNcrecBulkImportService.ParserVersion;
    public string Layout => "NCREC retained A-Z identities and exact broker details; HTTP recovery of missing/mismatched details only";
    public IReadOnlyList<FloridaBulkFileDefinition> Files =>
        NorthCarolinaNcrecBulkImportService.Definitions;
    public string? RowCountUrl => null;

    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null) =>
        Task.FromResult(NorthCarolinaNcrecBulkImportService.CheckFile(path, ct, progress));
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(
        string root, CancellationToken ct, Action<string, long, long>? progress) =>
        NorthCarolinaNcrecBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<NorthCarolinaNcrecBulkImportService>()
            .ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(
        HttpClient client, string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(
        HttpClient client, string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long, long?> progress, Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown North Carolina capture file.");
        if (File.Exists(path)) throw new IOException("North Carolina capture output already exists.");
        if (!Directory.Exists(archiveRoot))
            throw new DirectoryNotFoundException($"North Carolina archive is unavailable: {archiveRoot}");
        var workRoot = checkpointRoot ?? Path.Combine(Path.GetTempPath(),
            "lms-north-carolina-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);
        var campaignStartedAtUtc = await ScrapingCollectorKit.BeginCombinedCampaignAsync(
            workRoot, State, ct);

        var currentListings = await LoadCurrentListingsAsync(ct);
        if (currentListings.Count == 0)
            throw new InvalidDataException("North Carolina retained current listings are empty.");
        var baseline = LoadValidatedBaseline();
        recordProgress(
            $"North Carolina: loaded {currentListings.Count:N0} current listing identities and "
            + $"{baseline.Count:N0} validated retained detail rows",
            baseline.Count, currentListings.Count);

        var completed = 0;
        var gaps = new CampaignDetailGaps(detailGapDirectory ?? Path.Combine(workRoot, "unresolved"));
        var deferred = new List<ListingRecord>();
        var rows = new List<NorthCarolinaExportRow>(currentListings.Count);
        foreach (var listing in currentListings.Values.OrderBy(
                     item => item.LicenseNumber, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (baseline.TryGetValue(listing.LicenseNumber, out var savedRow)
                && savedRow.PublishedName.Equals(listing.Name, StringComparison.OrdinalIgnoreCase))
            {
                rows.Add(ToExportRow(rows.Count + 1, savedRow));
                completed++;
                if (completed % 10_000 == 0)
                    recordProgress(
                        $"North Carolina: restored {completed:N0} validated retained details",
                        completed, currentListings.Count);
                continue;
            }
            NcrecEvidence? evidence = null;
            var newCheckpoint = Path.Combine(workRoot, "details",
                Prefix(listing.LicenseNumber, listing.Name), listing.LicenseNumber + ".json");
            if (evidence is null && File.Exists(newCheckpoint))
                evidence = await LoadValidEvidenceAsync(newCheckpoint, listing, ct);
            if (evidence is null)
            {
                evidence = await FetchEvidenceAsync(client, listing, workRoot, ct,
                    (message) => recordProgress(message, completed, currentListings.Count));
                if (evidence is not null)
                    await SaveEvidenceAsync(
                        newCheckpoint, evidence, listing, campaignStartedAtUtc, ct);
            }
            else if (evidence is not null)
            {
                await SaveEvidenceAsync(
                    newCheckpoint, evidence, listing, campaignStartedAtUtc, ct);
            }
            if (evidence is null)
            {
                await gaps.DeferAsync(listing.LicenseNumber,
                    await ReadDeferredReasonAsync(workRoot, listing, ct), ct, listing.Name);
                deferred.Add(listing);
                recordProgress(
                    $"North Carolina detail deferred for {listing.LicenseNumber}; continuing, will retry at the end",
                    completed, currentListings.Count);
                continue;
            }
            gaps.Resolve(listing.LicenseNumber);
            rows.Add(ToExportRow(rows.Count + 1, listing, evidence, newCheckpoint));
            completed++;
            if (completed % 100 == 0)
                recordProgress(
                    $"North Carolina details: {completed:N0}/{currentListings.Count:N0} verified; "
                    + $"{deferred.Count:N0} deferred",
                    completed, currentListings.Count);
        }

        for (var index = 0; index < deferred.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var listing = deferred[index];
            recordProgress(
                $"North Carolina deferred-detail retry {index + 1:N0}/{deferred.Count:N0}; {listing.LicenseNumber}",
                completed, currentListings.Count);
            var evidence = await FetchEvidenceAsync(client, listing, workRoot, ct,
                message => recordProgress(message, completed, currentListings.Count));
            if (evidence is null)
            {
                await gaps.DeferAsync(listing.LicenseNumber,
                    await ReadDeferredReasonAsync(workRoot, listing, ct), ct, listing.Name);
                continue;
            }
            var checkpoint = Path.Combine(workRoot, "details",
                Prefix(listing.LicenseNumber, listing.Name), listing.LicenseNumber + ".json");
            await SaveEvidenceAsync(checkpoint, evidence, listing, campaignStartedAtUtc, ct);
            gaps.Resolve(listing.LicenseNumber);
            rows.Add(ToExportRow(rows.Count + 1, listing, evidence, checkpoint));
            completed++;
        }
        var unresolved = deferred.Count(listing => gaps.IsPending(listing.LicenseNumber));

        if (unresolved > 0)
            recordProgress(
                $"North Carolina detail recovery complete with {unresolved:N0} records deferred for admin review",
                completed, currentListings.Count);
        if (rows.Count == 0)
            throw new InvalidDataException("North Carolina detail recovery produced no verified rows.");
        await WriteCsvAsync(path, rows, ct);
        var bytes = new FileInfo(path).Length;
        ScrapingCollectorKit.CompleteCombinedCampaign(workRoot, State);
        progress(bytes, bytes);
        recordProgress(
            $"North Carolina capture ready: {rows.Count:N0} verified details; {unresolved:N0} unresolved",
            rows.Count, currentListings.Count);
        return new(bytes, null, null);
    }

    private async Task<Dictionary<string, ListingRecord>> LoadCurrentListingsAsync(
        CancellationToken ct)
    {
        var root = Path.Combine(archiveRoot, CurrentCapture);
        var listings = new Dictionary<string, ListingRecord>(StringComparer.Ordinal);
        foreach (var letter in Enumerable.Range('A', 26).Select(value => (char)value))
        {
            var path = Path.Combine(root, letter + ".response");
            if (!File.Exists(path))
                throw new InvalidDataException($"North Carolina current listing evidence is missing: {letter}");
            var bytes = await File.ReadAllBytesAsync(path, ct);
            var manifestPath = path + ".json";
            if (!File.Exists(manifestPath))
                throw new InvalidDataException(
                    $"North Carolina current listing manifest is missing: {letter}");
            await using var manifestStream = File.OpenRead(manifestPath);
            using var manifest = await JsonDocument.ParseAsync(manifestStream,
                cancellationToken: ct);
            var manifestRoot = manifest.RootElement;
            if (!manifestRoot.TryGetProperty("responseSha256", out var expectedHash)
                || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(
                    expectedHash.GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"North Carolina current listing hash is invalid: {letter}");
            var records = ParseListings(DecodeSource(bytes));
            if (!manifestRoot.TryGetProperty("displayedRows", out var expectedRows)
                || expectedRows.GetInt32() != records.Count)
                throw new InvalidDataException(
                    $"North Carolina current listing count is invalid: {letter}");
            foreach (var record in records)
                if (!listings.TryAdd(record.LicenseNumber, record))
                    throw new InvalidDataException(
                        $"North Carolina duplicate current identity {record.LicenseNumber}.");
        }
        return listings;
    }

    internal Dictionary<string, NorthCarolinaNcrecRow> LoadValidatedBaseline()
    {
        var captures = Directory.EnumerateDirectories(archiveRoot,
            "*broker-review-staging", SearchOption.TopDirectoryOnly)
            .OrderByDescending(Directory.GetLastWriteTimeUtc)
            .ThenByDescending(path => path, StringComparer.OrdinalIgnoreCase);
        foreach (var capture in captures)
        {
            var csv = Path.Combine(capture, "north-carolina", "2026-11-19",
                "prepared", "staging", NorthCarolinaNcrecBulkImportService.FileName);
            if (!File.Exists(csv)) continue;
            return NorthCarolinaNcrecBulkImportService.ReadRows(csv, allowLegacy: true)
                .ToDictionary(row => row.LicenseNumber, StringComparer.OrdinalIgnoreCase);
        }
        throw new FileNotFoundException("Validated North Carolina broker review baseline is unavailable.", archiveRoot);
    }

    private static async Task<NcrecEvidence?> LoadValidEvidenceAsync(
        string path, ListingRecord listing, CancellationToken ct)
    {
        try
        {
            var evidence = JsonSerializer.Deserialize<NcrecEvidence>(
                await File.ReadAllTextAsync(path, ct), JsonOptions);
            if (evidence is null || !IsValidEvidence(evidence, listing))
                return null;
            var listingFingerprint = ScrapingCollectorKit.ListingFingerprint(listing, JsonOptions);
            if (evidence.CombinedFingerprint is not null
                && !string.Equals(evidence.CombinedFingerprint,
                    ScrapingCollectorKit.CombinedFingerprint(
                        listingFingerprint, evidence.Fields, JsonOptions),
                    StringComparison.OrdinalIgnoreCase))
                return null;
            return evidence;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static async Task<string> ReadDeferredReasonAsync(
        string workRoot, ListingRecord listing, CancellationToken ct)
    {
        var path = Path.Combine(workRoot, "discrepancies",
            Prefix(listing.LicenseNumber, listing.Name), listing.LicenseNumber + ".json");
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
            if (document.RootElement.TryGetProperty("lastError", out var error)
                && error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
                return error.GetString()!;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return "North Carolina detail could not be verified.";
    }

    private static async Task<NcrecEvidence?> FetchEvidenceAsync(
        HttpClient client, ListingRecord listing, string workRoot,
        CancellationToken ct, Action<string> report)
    {
        string? lastError = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                using var response = await client.GetAsync(DetailUrl + listing.LicenseNumber,
                    HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                if (bytes.Length is <= 0 or > 2 * 1024 * 1024)
                    throw new InvalidDataException("North Carolina detail response size is invalid.");
                var fields = ParseDetail(DecodeSource(bytes), listing);
                return new(
                    listing.LicenseNumber, fields, DateTimeOffset.UtcNow,
                    Convert.ToHexString(SHA256.HashData(bytes)),
                    Encoding.UTF8.WebName, bytes.Length,
                    Convert.ToBase64String(Compress(bytes)));
            }
            catch (Exception error) when (!ct.IsCancellationRequested
                && (error is HttpRequestException or TimeoutException or IOException or InvalidDataException
                    or TaskCanceledException))
            {
                if (attempt == 3)
                {
                    lastError = error.Message;
                    report($"North Carolina license #{listing.LicenseNumber} ({listing.Name}): detail deferred for admin review - {error.Message}");
                    break;
                }
                report($"North Carolina license #{listing.LicenseNumber} ({listing.Name}): detail retry {attempt}/3 - {error.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
            }
        }
        if (lastError is not null)
        {
            var path = Path.Combine(workRoot, "discrepancies",
                Prefix(listing.LicenseNumber, listing.Name), listing.LicenseNumber + ".json");
            await ScrapingCollectorKit.SaveJsonAsync(path, new
            {
                listingRecord = listing,
                attempts = 3,
                lastError,
                checkedAtUtc = DateTimeOffset.UtcNow
            }, ct, JsonOptions);
        }
        return null;
    }

    internal static Dictionary<string, string> ParseDetail(string html, ListingRecord listing)
    {
        if (!html.Contains("o4wOverallParent", StringComparison.Ordinal))
            throw new InvalidDataException("North Carolina detail container is missing.");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(html,
            @"<span\b[^>]*\bclass=""[^""]*\bBLD\b[^""]*""[^>]*>([^<]*):\s*</span>(.*?)(?=<span\b[^>]*\bclass=""[^""]*\bBLD\b|<br\s*/?>\s*<br|</div>)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant))
        {
            var name = Text(match.Groups[1].Value);
            var value = Text(match.Groups[2].Value);
            if (!fields.TryAdd(name, value))
                throw new InvalidDataException($"North Carolina duplicate detail field {name}.");
        }
        var required = new[] { "License", "Issue Date", "Name", "Type", "Level", "Status" };
        if (required.Any(field => !fields.ContainsKey(field)))
            throw new InvalidDataException("North Carolina detail fields are incomplete.");
        if (fields["License"] != listing.LicenseNumber
            || !fields["Name"].Equals(listing.Name, StringComparison.OrdinalIgnoreCase)
            || fields["Type"] != "BROKER")
            throw new InvalidDataException("North Carolina detail identity does not match listing.");
        return fields;
    }

    private static bool IsValidEvidence(NcrecEvidence evidence, ListingRecord listing)
    {
        if (evidence.LicenseNumber != listing.LicenseNumber || evidence.GzipBase64.Length == 0
            || evidence.Sha256.Length != 64
            || !evidence.Sha256.All(char.IsAsciiHexDigit)
            || evidence.ByteCount <= 0 || evidence.Fields is null)
            return false;
        return evidence.Fields.TryGetValue("License", out var number)
            && number == listing.LicenseNumber
            && evidence.Fields.TryGetValue("Name", out var name)
            && name.Equals(listing.Name, StringComparison.OrdinalIgnoreCase)
            && evidence.Fields.TryGetValue("Type", out var type) && type == "BROKER"
            && evidence.Fields.ContainsKey("Level")
            && evidence.Fields.ContainsKey("Status")
            && evidence.Fields.ContainsKey("Issue Date")
            && evidence.Fields.ContainsKey("BIC Eligible");
    }

    private static NorthCarolinaExportRow ToExportRow(
        int row, ListingRecord listing, NcrecEvidence evidence, string retainedEvidence)
    {
        var fields = evidence.Fields;
        var bic = fields.TryGetValue("BIC Eligible", out var value) && value.Equals(
            "Yes", StringComparison.OrdinalIgnoreCase);
        return new(row, listing.LicenseNumber, listing.Name, "BROKER",
            fields["Status"], fields["Issue Date"], fields["Level"], bic,
            evidence.CapturedAtUtc, evidence.Sha256, retainedEvidence,
            fields.GetValueOrDefault("Primary Firm", ""), fields.GetValueOrDefault("Broker-In-Charge", ""));
    }

    private static NorthCarolinaExportRow ToExportRow(int row, NorthCarolinaNcrecRow retained)
    {
        var (primaryFirm, brokerInCharge) = retained.PrimaryFirm is not null
            ? (retained.PrimaryFirm, retained.BrokerInCharge ?? "")
            : RetainedFirmFields(retained);
        return new(row, retained.LicenseNumber, retained.PublishedName, retained.SourceLicenseType,
            retained.SourceStatus, retained.IssueDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture),
            retained.LicenseLevel, retained.BicEligible, retained.DetailCapturedAtUtc,
            retained.DetailSha256, retained.EvidencePath, primaryFirm, brokerInCharge);
    }

    /// <summary>
    /// Legacy review rows predate the firm columns; their firm fields are re-read from the same hash-matched
    /// retained detail evidence. Unreadable or mismatched evidence yields blank firm fields (no link) rather than a guess.
    /// </summary>
    private static (string PrimaryFirm, string BrokerInCharge) RetainedFirmFields(NorthCarolinaNcrecRow retained)
    {
        try
        {
            var evidence = JsonSerializer.Deserialize<NcrecEvidence>(
                File.ReadAllText(retained.EvidencePath), JsonOptions);
            if (evidence?.Fields is null || evidence.Sha256 is null
                || !evidence.Sha256.Equals(retained.DetailSha256, StringComparison.OrdinalIgnoreCase)
                || !evidence.Fields.TryGetValue("License", out var number) || number != retained.LicenseNumber)
                return ("", "");
            return (evidence.Fields.GetValueOrDefault("Primary Firm", ""),
                evidence.Fields.GetValueOrDefault("Broker-In-Charge", ""));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException)
        {
            return ("", "");
        }
    }

    private static async Task SaveEvidenceAsync(
        string path, NcrecEvidence evidence, ListingRecord listing,
        DateTimeOffset campaignStartedAtUtc, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var listingFingerprint = ScrapingCollectorKit.ListingFingerprint(listing, JsonOptions);
        await ScrapingCollectorKit.SaveJsonAsync(path, evidence with
        {
            CombinedFingerprint = ScrapingCollectorKit.CombinedFingerprint(
                listingFingerprint, evidence.Fields, JsonOptions),
            CampaignStartedAtUtc = campaignStartedAtUtc
        }, ct, JsonOptions);
    }

    private static async Task WriteCsvAsync(
        string path, IReadOnlyList<NorthCarolinaExportRow> rows, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        await writer.WriteLineAsync(string.Join(',', NorthCarolinaNcrecBulkImportService.Headers));
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var fields = new[]
            {
                row.LicenseNumber, row.Name, row.Type, row.Status, row.IssueDate,
                row.Level, row.BicEligible ? "Yes" : "No",
                row.CapturedAtUtc.ToString("o", CultureInfo.InvariantCulture),
                row.Sha256, row.EvidencePath, Collapse(row.PrimaryFirm), Collapse(row.BrokerInCharge)
            };
            await writer.WriteLineAsync(string.Join(',', fields.Select(EscapeCsv)));
        }
    }

    internal static IReadOnlyList<ListingRecord> ParseListings(string response)
    {
        const string startMarker = "$(\"#MainPage\").html($('";
        const string endMarker = "').html());";
        var start = response.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidDataException("NCREC listing fragment is missing.");
        start += startMarker.Length;
        var end = response.IndexOf(endMarker, start, StringComparison.Ordinal);
        if (end < 0)
            throw new InvalidDataException("NCREC listing fragment is incomplete.");
        var fragment = DecodeJavaScriptString(response[start..end]);
        var records = new List<ListingRecord>();
        foreach (Match row in Row.Matches(fragment))
        {
            var cells = Cell.Matches(row.Value);
            var link = Link.Match(row.Value);
            if (cells.Count != 2 || !link.Success) continue;
            var name = Text(cells[1].Groups[1].Value);
            if (name.Length == 0) throw new InvalidDataException("NCREC listing name is missing.");
            records.Add(new(link.Groups[1].Value, name));
        }
        if (records.Count == 0) throw new InvalidDataException("NCREC listing has no identities.");
        return records;
    }

    private static string DecodeJavaScriptString(string value)
    {
        var result = new StringBuilder();
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '\\' || index + 1 >= value.Length)
            {
                result.Append(value[index]);
                continue;
            }
            var escape = value[++index];
            if (escape is '\\' or '\'' or '"' or '/')
                result.Append(escape);
            else if (escape == 'n') result.Append('\n');
            else if (escape == 'r') result.Append('\r');
            else if (escape == 't') result.Append('\t');
            else if (escape is 'x' or 'u')
            {
                var length = escape == 'x' ? 2 : 4;
                var digits = value[(index + 1)..(index + 1 + length)];
                result.Append((char)Convert.ToInt32(digits, 16));
                index += length;
            }
            else throw new InvalidDataException("NCREC listing contains an unsupported JavaScript escape.");
        }
        return result.ToString();
    }

    private static string DecodeSource(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1252).GetString(bytes);
        }
    }

    private static string Text(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ",
            RegexOptions.Singleline)).Replace('\u00a0', ' ').Trim();

    private static string Collapse(string value) => Regex.Replace(value, @"\s+", " ").Trim();

    private static string EscapeCsv(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

    private static string Prefix(string license, string name) =>
        char.IsLetter(name.FirstOrDefault()) ? char.ToUpperInvariant(name[0]).ToString() : license[0].ToString();

    private static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, true))
            gzip.Write(bytes);
        return output.ToArray();
    }

    public sealed record ListingRecord(string LicenseNumber, string Name);
    private sealed record NcrecEvidence(
        string LicenseNumber, Dictionary<string, string> Fields, DateTimeOffset CapturedAtUtc,
        string Sha256, string ResponseEncoding, long ByteCount, string GzipBase64,
        string? CombinedFingerprint = null,
        DateTimeOffset? CampaignStartedAtUtc = null);
    private sealed record NorthCarolinaExportRow(
        long SourceRowNumber, string LicenseNumber, string Name, string Type, string Status,
        string IssueDate, string Level, bool BicEligible, DateTimeOffset CapturedAtUtc,
        string Sha256, string EvidencePath, string PrimaryFirm, string BrokerInCharge);
}

public sealed class NorthCarolinaBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class NorthCarolinaBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<NorthCarolinaBulkCollectionOptions> options,
    ILogger<NorthCarolinaBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new NorthCarolinaNcrecBulkRosterProvider(
            Path.GetFullPath(
                Path.Combine(environment.ContentRootPath, "..", "docs", "NORTH CAROLINA",
                    "LICENSING", "roster-archive")),
            Path.Combine(environment.ContentRootPath,
                string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                    ? Path.Combine("App_Data", "north-carolina-ncrec-bulk")
                    : options.Value.ArchiveDirectory, "checkpoints"),
            CampaignDetailGaps.DirectoryFor(environment.ContentRootPath, "North Carolina")), schedules);
