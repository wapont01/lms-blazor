using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class IndianaPlaBulkRosterProvider(
    string archiveRoot, string checkpointRoot, string? detailGapDirectory = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    private const string ReviewDirectory = "20261115-review";
    private const int DetailAttempts = 3;
    private static readonly IndianaScope[] Scopes =
    [
        new("broker", "20261112-active-brokers-with-details", "Real Estate Broker"),
        new("instructor", "20261112-active-instructors-with-details", "Real Estate Instructor Permit")
    ];

    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromDays(3650), true,
        "Hash-verified retained scope checkpoints are reused; missing or mismatched reviewed details are deferred and held.");
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => TimeSpan.FromHours(2);
    public string State => IndianaPlaBulkImportService.State;
    public string ArchiveFolder => "indiana-pla-bulk";
    public string ParserVersion => IndianaPlaBulkImportService.ParserVersion;
    public string Layout =>
        "Hash-verified retained Active Broker and Instructor details plus their published related (firm/office) licenses; reviewed accepted/held partition with bounded unresolved-detail deferral";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => IndianaPlaBulkImportService.Definitions;
    public string? RowCountUrl => null;

    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null) =>
        Task.FromResult(IndianaPlaBulkImportService.CheckFile(path, file.Name, ct, progress));

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        IndianaPlaBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<IndianaPlaBulkImportService>()
            .ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!Files.Contains(file))
            throw new InvalidDataException("Unknown Indiana PLA roster file.");
        if (File.Exists(path))
            throw new IOException("Indiana PLA roster output already exists.");
        if (!Directory.Exists(archiveRoot))
            throw new DirectoryNotFoundException($"Indiana retained roster archive is unavailable: {archiveRoot}");

        Directory.CreateDirectory(checkpointRoot);
        var reviewRoot = Path.Combine(archiveRoot, ReviewDirectory);
        var candidatePath = Path.Combine(reviewRoot, IndianaPlaBulkImportService.CandidatesFile);
        var holdPath = Path.Combine(reviewRoot, IndianaPlaBulkImportService.HoldsFile);
        var candidates = IndianaPlaBulkImportService.ReadRows(
            candidatePath, IndianaPlaBulkImportService.CandidatesFile, ct);
        var holds = IndianaPlaBulkImportService.ReadRows(
            holdPath, IndianaPlaBulkImportService.HoldsFile, ct);
        var reviewHash = CombinedHash(
            await File.ReadAllBytesAsync(candidatePath, ct),
            await File.ReadAllBytesAsync(holdPath, ct));
        var gaps = new CampaignDetailGaps(detailGapDirectory
            ?? Path.Combine(checkpointRoot, "unresolved"));
        var prepared = new List<PreparedRow>();
        foreach (var scope in Scopes)
        {
            var rows = await PrepareScopeAsync(scope, candidates, holds, reviewHash, gaps, ct,
                recordProgress);
            prepared.AddRange(rows);
        }

        var held = file.Name == IndianaPlaBulkImportService.HoldsFile;
        var relationsFile = file.Name == IndianaPlaBulkImportService.RelationsFile;
        var ordered = prepared.Where(row => relationsFile ? !row.Held : row.Held == held)
            .OrderBy(row => row.Order)
            .ThenBy(row => row.LicenseNumber, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var output = relationsFile
            ? ordered.SelectMany(row => row.Related ?? Array.Empty<string[]>()).ToList()
            : ordered.Select(row => row.Fields).ToList();
        var headers = relationsFile ? IndianaPlaBulkImportService.RelationHeaders
            : held ? IndianaPlaBulkImportService.HoldHeaders
            : IndianaPlaBulkImportService.CandidateHeaders;
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            await writer.WriteLineAsync(FormatCsv(headers));
            foreach (var row in output)
                await writer.WriteLineAsync(FormatCsv(row));
        }

        var rowsChecked = IndianaPlaBulkImportService.CheckFile(path, file.Name, ct);
        if (rowsChecked != output.Count)
            throw new InvalidDataException("Indiana PLA prepared output changed while being written.");
        var bytes = new FileInfo(path).Length;
        progress(bytes, bytes);
        recordProgress(
            $"Indiana retained review ready: {output.Count:N0} "
            + (relationsFile ? "related-license" : held ? "held" : "accepted") + " rows",
            output.Count, output.Count);
        return new(bytes, null, null);
    }

    private async Task<IReadOnlyList<PreparedRow>> PrepareScopeAsync(
        IndianaScope scope, IReadOnlyList<IndianaPlaRow> candidates, IReadOnlyList<IndianaPlaRow> holds,
        string reviewHash, CampaignDetailGaps gaps, CancellationToken ct,
        Action<string, long, long?> report)
    {
        var captureRoot = Path.Combine(archiveRoot, scope.Directory);
        var manifestPath = Path.Combine(captureRoot, "capture-manifest.json");
        var manifestHash = Convert.ToHexString(
            SHA256.HashData(await File.ReadAllBytesAsync(manifestPath, ct)));
        var checkpointPath = Path.Combine(checkpointRoot, scope.Name + ".json");
        var checkpoint = await ScrapingCollectorKit.LoadJsonAsync<ScopeCheckpoint>(checkpointPath, ct);
        if (checkpoint is not null
            && checkpoint.ParserVersion == IndianaPlaBulkImportService.ParserVersion
            && checkpoint.ManifestSha256.Equals(manifestHash, StringComparison.OrdinalIgnoreCase)
            && checkpoint.ReviewSha256.Equals(reviewHash, StringComparison.OrdinalIgnoreCase))
        {
            report($"Indiana {scope.Name} retained review restored from checkpoint",
                checkpoint.Rows.Length, checkpoint.Rows.Length);
            return checkpoint.Rows;
        }

        var capture = await IndianaPlaRetainedCapture.ReadAsync(captureRoot, ct);
        if (capture.LicenseType != scope.LicenseType)
            throw new InvalidDataException($"Indiana retained {scope.Name} capture type changed.");
        var evidence = capture.Records
            .GroupBy(record => SourceKey(record.File, record.Row), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var sourceRows = candidates.Select((row, index) => new OrderedSource(row, index, false))
            .Concat(holds.Select((row, index) => new OrderedSource(
                row, candidates.Count + index, true)))
            .Where(source => BelongsTo(source.Row, scope.Directory))
            .ToList();
        var output = new List<PreparedRow>(sourceRows.Count);
        var deferred = 0;
        foreach (var source in sourceRows)
        {
            ct.ThrowIfCancellationRequested();
            var row = source.Row;
            if (!evidence.TryGetValue(SourceKey(Path.GetFileName(row.SourceFile), row.SourceRow), out var retained))
            {
                await DeferAsync(gaps, row, "Retained source row is missing.", ct);
                output.Add(ToHeld(source));
                deferred++;
                continue;
            }

            var error = DetailError(retained, row);
            if (error is not null)
            {
                await DeferAsync(gaps, row, error, ct);
                output.Add(ToHeld(source, error));
                deferred++;
                continue;
            }

            if (source.Held)
            {
                output.Add(ToHeld(source));
            }
            else
            {
                gaps.Resolve(row.LicenseNumber);
                output.Add(new PreparedRow(source.Order, false, row.LicenseNumber, row.Fields,
                    RelatedLicenses(retained.Record, row.LicenseNumber)));
            }
            if (output.Count % 5_000 == 0)
                report($"Indiana {scope.Name}: validated retained details",
                    output.Count, sourceRows.Count);
        }

        if (output.Count != sourceRows.Count)
            throw new InvalidDataException($"Indiana {scope.Name} retained review coverage is incomplete.");
        await ScrapingCollectorKit.SaveJsonAsync(checkpointPath,
            new ScopeCheckpoint(scope.Name, manifestHash, reviewHash, output.ToArray(), DateTimeOffset.UtcNow,
                IndianaPlaBulkImportService.ParserVersion), ct);
        report($"Indiana {scope.Name}: saved checkpoint; {deferred:N0} details deferred",
            output.Count, sourceRows.Count);
        return output;
    }

    private static string? DetailError(
        IndianaPlaRetainedCapture.Evidence retained, IndianaPlaRow reviewed)
    {
        if (!retained.LicenseNumber.Equals(reviewed.LicenseNumber, StringComparison.OrdinalIgnoreCase)
            || retained.Name != reviewed.PublishedName
            || retained.LicenseType != reviewed.SourceLicenseType
            || retained.Status != reviewed.SourceStatus)
            return "Retained grid identity differs from the reviewed row.";
        var record = retained.Record;
        if (!record.TryGetProperty("Detail", out var detail)
            || detail.ValueKind != JsonValueKind.Object)
            return record.TryGetProperty("DetailUnavailable", out _)
                ? "Official detail unavailable in the retained source capture."
                : "Retained source evidence has no usable detail.";
        if (!Text(detail, "LicenseNumber").Equals(reviewed.LicenseNumber, StringComparison.OrdinalIgnoreCase))
            return "Retained detail license number differs from the reviewed row.";
        if (!MatchesDate(detail, "IssueDate", reviewed.OriginalIssueDate)
            || !MatchesDate(detail, "ExpirationDate", reviewed.Expiration))
            return "Retained detail dates differ from the reviewed row.";
        return null;
    }

    /// <summary>
    /// Reads the "Related Licenses" block of the retained official detail (lic #, name, type, status,
    /// relationship per entry) exactly as published; the importer decides which entries are firms.
    /// </summary>
    private static string[][] RelatedLicenses(JsonElement record, string licenseNumber)
    {
        if (!record.TryGetProperty("Detail", out var detail) || detail.ValueKind != JsonValueKind.Object
            || !detail.TryGetProperty("VisibleFields", out var visible) || visible.ValueKind != JsonValueKind.Object)
            return [];
        var groups = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var property in visible.EnumerateObject())
        {
            var match = RelatedField.Match(property.Name);
            if (!match.Success || property.Value.ValueKind != JsonValueKind.String) continue;
            var key = match.Groups[1].Value;
            if (!groups.TryGetValue(key, out var group))
            {
                groups[key] = group = new(StringComparer.Ordinal);
                order.Add(key);
            }
            group[match.Groups[2].Value] = (property.Value.GetString() ?? "").Trim();
        }
        var rows = new List<string[]>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in order.Select(key => groups[key]))
        {
            if (!group.TryGetValue("lic_relationship", out var relationship) || relationship.Length == 0
                || !group.TryGetValue("license_no", out var number) || number.Length == 0
                || !group.TryGetValue("licensee", out var name) || name.Length == 0
                || !group.TryGetValue("lic_type", out var type) || type.Length == 0
                || !group.TryGetValue("lic_status", out var status) || status.Length == 0)
                continue;
            if (seen.Add(number + "\n" + relationship))
                rows.Add([licenseNumber, number, name, type, status, relationship]);
        }
        return rows.ToArray();
    }

    private static readonly System.Text.RegularExpressions.Regex RelatedField = new(
        @"^(.+__ctl\d+)_(license_no|licensee|lic_type|lic_status|lic_relationship)$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static async Task DeferAsync(
        CampaignDetailGaps gaps, IndianaPlaRow row, string reason, CancellationToken ct)
    {
        if (!row.HoldReason?.Equals(reason, StringComparison.Ordinal) ?? true)
            await gaps.DeferAsync(row.LicenseNumber, reason, ct, row.PublishedName, DetailAttempts);
    }

    private static PreparedRow ToHeld(OrderedSource source, string? reason = null)
    {
        var fields = source.Row.Fields;
        if (source.Held)
            return new PreparedRow(source.Order, true, source.Row.LicenseNumber, fields);
        var heldFields = fields.Concat([reason ?? "Official detail is unresolved."]).ToArray();
        return new PreparedRow(source.Order, true, source.Row.LicenseNumber, heldFields);
    }

    private static bool BelongsTo(IndianaPlaRow row, string captureDirectory) =>
        row.SourceFile.Replace('/', '\\').Contains(
            "\\" + captureDirectory + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool MatchesDate(JsonElement detail, string property, DateOnly? reviewed)
    {
        if (!detail.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            return reviewed is null;
        if (reviewed is null || !DateOnly.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
            return false;
        return date == reviewed;
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static string SourceKey(string file, int row) =>
        Path.GetFileName(file) + "\n" + row.ToString(CultureInfo.InvariantCulture);

    private static string CombinedHash(params byte[][] inputs)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var input in inputs)
            hash.AppendData(input);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string FormatCsv(IEnumerable<string> fields) =>
        string.Join(',', fields.Select(field => field.IndexOfAny([',', '"', '\r', '\n']) < 0
            ? field
            : "\"" + field.Replace("\"", "\"\"") + "\""));

    private sealed record IndianaScope(string Name, string Directory, string LicenseType);
    private sealed record OrderedSource(IndianaPlaRow Row, int Order, bool Held);
    private sealed record ScopeCheckpoint(
        string Scope, string ManifestSha256, string ReviewSha256, PreparedRow[] Rows,
        DateTimeOffset CompletedAtUtc, string? ParserVersion = null);
    private sealed record PreparedRow(int Order, bool Held, string LicenseNumber, string[] Fields,
        string[][]? Related = null);
}

public sealed class IndianaBulkCollectionOptions : FloridaBulkCollectionOptions
{
    public string? SourceArchiveDirectory { get; set; }
}

public sealed class IndianaBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<IndianaBulkCollectionOptions> options,
    ILogger<IndianaBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new IndianaPlaBulkRosterProvider(
            Path.GetFullPath(Path.Combine(environment.ContentRootPath,
                options.Value.SourceArchiveDirectory
                ?? Path.Combine("..", "docs", "INDIANA", "roster-archive"))),
            Path.Combine(environment.ContentRootPath,
                string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                    ? Path.Combine("App_Data", "indiana-pla-bulk")
                    : options.Value.ArchiveDirectory, "checkpoints"),
            CampaignDetailGaps.DirectoryFor(environment.ContentRootPath, IndianaPlaBulkImportService.State)),
        schedules);
