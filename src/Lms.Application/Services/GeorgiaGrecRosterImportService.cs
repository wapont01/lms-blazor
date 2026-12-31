using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lms.Application.Services;

public sealed record GeorgiaRosterQuery(string Kind, string Prefix, DateTime RetrievedAtUtc, string Html, string Sha256, long Bytes);
public sealed record GeorgiaRosterCapture(string Source, bool Complete, GeorgiaRosterQuery[] Queries);
public sealed record GeorgiaRosterEvidence(string Kind, string Prefix, DateTime RetrievedAtUtc, string File, string Sha256, long Bytes);
public sealed record GeorgiaRosterZipCapture(string Source, bool Complete, GeorgiaRosterEvidence[] Queries);
public sealed record GeorgiaRosterRow(string Kind, string[] Fields, string History);
public sealed record GeorgiaRosterArchive(string Hash, DateTime RetrievedAtUtc, IReadOnlyList<GeorgiaRosterRow> Rows);

public sealed class GeorgiaGrecRosterImportService(ApplicationDbContext db)
{
    public const string State = "Georgia";
    public const string SourcePage = "https://ata.grec.state.ga.us/Account/Search";
    public const string ParserVersion = "georgia-grec-roster-prefix-v1";
    public const string FileName = "georgia-grec-roster.json";
    public const string ZipFileName = "georgia-grec-roster.zip";
    private const long MaxArchive = 512L * 1024 * 1024;
    private const long MaxExpandedArchive = 8L * 1024 * 1024 * 1024;
    private const int MaxManifest = 64 * 1024 * 1024;
    private const int MaxZipEntries = 100000;
    private const int MaxResponse = 4 * 1024 * 1024;
    private const string Caveat = "Not a certified census: single-digit licenses cannot be queried; a short license ending at a saturated prefix can be hidden by the 50-row cap.";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(ZipFileName, ZipFileName, 1) { SourceUrl = SourcePage }];

    public static GeorgiaRosterRow[] Parse(string kind, string prefix, string html)
    {
        if (kind is not ("RE-PR" or "Company") || prefix is not { Length: >= 2 and <= 8 } || prefix[0] == '0'
            || !prefix.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(html)
            || html.Length > MaxResponse || Utf8.GetByteCount(html) > MaxResponse)
            throw new InvalidDataException("Invalid Georgia lookup scope or response size.");
        if (Regex.IsMatch(html, @"cf-chl-|g-recaptcha|hcaptcha|verify (?:that )?you are human|access denied|just a moment|captcha challenge",
                RegexOptions.IgnoreCase, Timeout))
            throw new InvalidDataException("Georgia returned an access challenge.");
        string[] expected = kind == "RE-PR"
            ? ["Full Name", "License", "License Type", "License Status", "Renewal Due Date", "Firm Name", "Firm Role", "History"]
            : ["Firm Name", "Firm Location", "License", "License Status", "Renewal Due Date", "Phone", "Email",
                "DBAName", "# of Active Agents", "Broker's License #", "History"];
        var tables = Regex.Matches(html, @"<table\b[^>]*>[\s\S]*?</table>", RegexOptions.IgnoreCase, Timeout)
            .Select(m => m.Value).Where(t => Regex.IsMatch(t, @"<th\b", RegexOptions.IgnoreCase, Timeout)).ToArray();
        var matching = tables.Where(t => Regex.Matches(t, @"<th\b[^>]*>([\s\S]*?)</th>", RegexOptions.IgnoreCase, Timeout)
            .Select(m => Text(m.Groups[1].Value)).SequenceEqual(expected)).ToArray();
        if (matching.Length == 0)
        {
            if (tables.Length != 0 || !Text(html).Contains("No records found.", StringComparison.Ordinal))
                throw new InvalidDataException("Georgia response lacks the expected headers or explicit empty result.");
            return [];
        }
        if (matching.Length != 1)
            throw new InvalidDataException("Ambiguous Georgia result tables.");
        var rows = new List<GeorgiaRosterRow>();
        foreach (Match row in Regex.Matches(matching[0], @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase, Timeout))
        {
            if (!Regex.IsMatch(row.Value, @"<td\b", RegexOptions.IgnoreCase, Timeout)) continue;
            var cells = Regex.Matches(row.Groups[1].Value, @"<td\b[^>]*>([\s\S]*?)(?=</td>|<td\b|$)",
                RegexOptions.IgnoreCase, Timeout).Select(m => m.Groups[1].Value).ToArray();
            var fields = cells.Select(Text).ToArray();
            var numberIndex = kind == "RE-PR" ? 1 : 2;
            if (fields.Length != expected.Length || fields.Any(f => f.Length > 1024)
                || fields[0].Length == 0 || fields[0].Length > (kind == "RE-PR" ? 160 : 200)
                || fields[numberIndex].Length is 0 or > 40 || fields[numberIndex][0] == '0' || !fields[numberIndex].All(char.IsAsciiDigit)
                || !fields[numberIndex].StartsWith(prefix, StringComparison.Ordinal)
                || fields[3].Length is 0 or > 40
                || kind == "RE-PR" && fields[2] is not ("SLSP" or "BRKR" or "CAM")
                || kind == "Company" && !int.TryParse(fields[8], NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new InvalidDataException("Invalid Georgia result identity or fields.");
            Date(fields[4]);
            var type = kind == "RE-PR" ? fields[2] : "BKFM";
            var history = $"/Account/ViewHistoryCertification?pAuthorizationNumber={fields[numberIndex]}&pAuthorizationType={type}";
            var links = Regex.Matches(cells[^1], """\bhref\s*=\s*(?:"([^"]*)"|'([^']*)')""",
                RegexOptions.IgnoreCase, Timeout);
            if (links.Count != 1 || WebUtility.HtmlDecode(links[0].Groups[1].Success
                    ? links[0].Groups[1].Value : links[0].Groups[2].Value) != history)
                throw new InvalidDataException("Georgia history link differs from its published credential.");
            rows.Add(new(kind, fields, history));
            if (rows.Count > 50) throw new InvalidDataException("Georgia lookup exceeded its 50-row cap.");
        }
        return rows.ToArray();
    }

    public static async Task<GeorgiaRosterArchive> ValidateAsync(string path, CancellationToken ct = default) =>
        (await ReadAsync(path, ct)).Archive;

    private static async Task<(GeorgiaRosterArchive Archive, Dictionary<string, List<GeorgiaRosterEvidence>> Provenance)>
        ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > MaxArchive)
            throw new InvalidDataException("Georgia roster archive exceeds its bounded size.");
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        stream.Position = 0;
        var counts = new Dictionary<(string Kind, string Prefix), int>();
        var unique = new Dictionary<string, GeorgiaRosterRow>(StringComparer.Ordinal);
        var provenance = new Dictionary<string, List<GeorgiaRosterEvidence>>(StringComparer.Ordinal);
        var cores = new Dictionary<(string Kind, string Number), string>();
        var retrieved = DateTime.MinValue;
        void CheckMetadata(GeorgiaRosterEvidence query)
        {
            ct.ThrowIfCancellationRequested();
            if (query is null || query.Kind is not ("RE-PR" or "Company") || query.Prefix is not { Length: >= 2 and <= 8 }
                || query.Prefix[0] == '0' || !query.Prefix.All(char.IsAsciiDigit)
                || !Timestamp(query.RetrievedAtUtc) || query.Bytes is <= 0 or > MaxResponse || !Hash(query.Sha256)
                || counts.ContainsKey((query.Kind, query.Prefix)))
                throw new InvalidDataException("Invalid or duplicate Georgia query metadata.");
        }
        void Observe(GeorgiaRosterEvidence query, byte[] response)
        {
            if (response.Length != query.Bytes
                || !Convert.ToHexString(SHA256.HashData(response)).Equals(query.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Georgia response hash or byte count mismatch.");
            string html;
            try { html = Utf8.GetString(response); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid Georgia response UTF-8.", ex); }
            var rows = Parse(query.Kind, query.Prefix, html);
            counts.Add((query.Kind, query.Prefix), rows.Length);
            retrieved = retrieved > query.RetrievedAtUtc ? retrieved : query.RetrievedAtUtc;
            foreach (var row in rows)
            {
                var f = row.Fields;
                var core = JsonSerializer.Serialize(row.Kind == "RE-PR"
                    ? new[] { f[0], f[2], f[3], f[4] } : new[] { f[0], "BKFM", f[3], f[4] });
                var identity = (row.Kind, Number(row));
                if (cores.TryGetValue(identity, out var previous) && previous != core)
                    throw new InvalidDataException("Conflicting Georgia credential name, type, status or date.");
                cores[identity] = core;
                var key = RowKey(row);
                if (unique.TryAdd(key, row)) provenance.Add(key, []);
                provenance[key].Add(query);
            }
        }
        if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count is < 181 or > MaxZipEntries)
                throw new InvalidDataException("Invalid Georgia ZIP entry count.");
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            long expanded = 0;
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var manifest = entry.FullName == FileName;
                if (!manifest && !Regex.IsMatch(entry.FullName, @"\Aqueries/(RE-PR|Company)-[1-9][0-9]{1,7}\.html\z",
                        RegexOptions.None, Timeout)
                    || entry.Length <= 0 || entry.Length > (manifest ? MaxManifest : MaxResponse)
                    || !entries.TryAdd(entry.FullName, entry))
                    throw new InvalidDataException("Unsafe, duplicate or oversized Georgia ZIP entry.");
                expanded += entry.Length;
                if (expanded > MaxExpandedArchive)
                    throw new InvalidDataException("Georgia expanded archive exceeds 8 GiB.");
            }
            if (!entries.Remove(FileName, out var manifestEntry))
                throw new InvalidDataException("Missing Georgia ZIP manifest.");
            var capture = Deserialize<GeorgiaRosterZipCapture>(await ReadEntryAsync(manifestEntry, MaxManifest, ct));
            if (capture.Source != SourcePage || !capture.Complete || capture.Queries is not { Length: >= 180 and <= MaxZipEntries })
                throw new InvalidDataException("Georgia requires complete individual and company prefix evidence.");
            foreach (var query in capture.Queries)
            {
                CheckMetadata(query);
                if (query.File != $"queries/{query.Kind}-{query.Prefix}.html"
                    || !entries.Remove(query.File, out var entry) || entry.Length != query.Bytes)
                    throw new InvalidDataException("Missing, repeated or mismatched Georgia response entry.");
                Observe(query, await ReadEntryAsync(entry, MaxResponse, ct));
            }
            if (entries.Count != 0) throw new InvalidDataException("Unreferenced Georgia ZIP evidence.");
        }
        else
        {
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, ct);
            if (stream.ReadByte() != -1) throw new InvalidDataException("Georgia roster grew beyond its declared size.");
            var capture = Deserialize<GeorgiaRosterCapture>(bytes);
            if (capture.Source != SourcePage || !capture.Complete || capture.Queries is not { Length: >= 180 and <= 20000 })
                throw new InvalidDataException("Georgia requires complete individual and company prefix evidence.");
            foreach (var query in capture.Queries)
            {
                if (query is null || query.Html is null || query.Html.Length > MaxResponse)
                    throw new InvalidDataException("Missing or oversized Georgia response.");
                var evidence = new GeorgiaRosterEvidence(query.Kind, query.Prefix, query.RetrievedAtUtc, FileName, query.Sha256, query.Bytes);
                CheckMetadata(evidence);
                byte[] response;
                try { response = Utf8.GetBytes(query.Html); }
                catch (EncoderFallbackException ex) { throw new InvalidDataException("Invalid Georgia response UTF-8.", ex); }
                Observe(evidence, response);
            }
        }
        var visited = new HashSet<(string Kind, string Prefix)>();
        void Visit(string kind, string prefix)
        {
            ct.ThrowIfCancellationRequested();
            if (!counts.TryGetValue((kind, prefix), out var count))
                throw new InvalidDataException("Incomplete Georgia numeric-prefix coverage.");
            visited.Add((kind, prefix));
            if (count != 50) return;
            if (prefix.Length == 8) throw new InvalidDataException("Georgia terminal prefix remains capped.");
            foreach (var digit in "0123456789") Visit(kind, prefix + digit);
        }
        for (var root = 10; root <= 99; root++)
        {
            Visit("RE-PR", root.ToString(CultureInfo.InvariantCulture));
            Visit("Company", root.ToString(CultureInfo.InvariantCulture));
        }
        if (visited.Count != counts.Count) throw new InvalidDataException("Georgia capture contains orphan queries.");
        var archive = new GeorgiaRosterArchive(hash, retrieved, unique.Values.ToArray());
        return (archive, provenance);
    }

    private static T Deserialize<T>(byte[] bytes) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new InvalidDataException("Missing Georgia capture."); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid Georgia capture JSON.", ex); }
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, int limit, CancellationToken ct)
    {
        if (entry.Length is <= 0 || entry.Length > limit)
            throw new InvalidDataException("Georgia ZIP entry exceeds its supported size.");
        await using var source = entry.Open();
        var bytes = new byte[checked((int)entry.Length)];
        try { await source.ReadExactlyAsync(bytes, ct); }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated Georgia ZIP entry.", ex); }
        var probe = new byte[1];
        if (await source.ReadAsync(probe, ct) != 0)
            throw new InvalidDataException("Georgia ZIP entry exceeds its declared expanded size.");
        return bytes;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateBulkArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        var manifestPath = FloridaBulkImportService.ArchiveFile(root, "manifest.json");
        if (new FileInfo(manifestPath).Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException("Invalid Georgia acquisition manifest size.");
        await using var stream = File.OpenRead(manifestPath);
        List<FloridaBulkManifestEntry> entries;
        try
        {
            entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream, JsonOptions, ct)
                ?? throw new InvalidDataException("Missing Georgia acquisition manifest.");
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid Georgia acquisition manifest JSON.", ex); }
        if (entries.Count != 1 || entries[0] is null || entries[0].File is not (FileName or ZipFileName))
            throw new InvalidDataException("Georgia requires one complete two-scope roster JSON or ZIP.");
        var entry = entries[0];
        var path = FloridaBulkImportService.ArchiveFile(root, entry.File);
        if (entry.SourceUrl != SourcePage || entry.Rows < 0 || entry.Bytes is <= 0 or > MaxArchive
            || entry.Bytes != new FileInfo(path).Length || !Hash(entry.Sha256)
            || !Timestamp(entry.VerifiedAtUtc.UtcDateTime) || entry.Columns is not { Count: 1 }
            || entry.Columns.GetValueOrDefault("1", -1) != entry.Rows)
            throw new InvalidDataException("Invalid Georgia acquisition manifest integrity.");
        var archive = await ValidateAsync(path, ct);
        if (!archive.Hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase) || archive.Rows.Count != entry.Rows)
            throw new InvalidDataException("Georgia acquisition hash or unique-row count differs.");
        progress?.Invoke(entry.File, entry.Rows, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportBulkArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null,         Action<long>? staged = null, IReadOnlySet<string>? types = null)
    {
        var entries = await ValidateBulkArchiveAsync(root, ct, progress);
        return await ImportAsync(FloridaBulkImportService.ArchiveFile(root, entries[0].File), ct, staged, types);
    }

    public async Task<Guid> ImportAsync(string path, CancellationToken ct = default, Action<long>? staged = null,
        IReadOnlySet<string>? types = null)
    {
        var (archive, provenance) = await ReadAsync(path, ct);
        IReadOnlyList<GeorgiaRosterRow> rows = types is null ? archive.Rows
            : archive.Rows.Where(r => types.Contains(r.Kind == "RE-PR" ? r.Fields[2] : "BKFM")).ToArray();
        var selectionKey = types is null ? "" : "|" + string.Join(",", types.Order(StringComparer.Ordinal));
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + archive.Hash + selectionKey)).AsSpan(0, 16));
        var people = rows.Where(r => r.Kind == "RE-PR").GroupBy(Number).Select(g => g.First()).ToList();
        var firms = rows.Where(r => r.Kind == "Company").GroupBy(Number).ToList();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id, ct) != firms.Count
                || await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id, ct) != rows.Count
                || await db.RegulatoryFirmLocations.AnyAsync(r => r.SnapshotId == id, ct)
                || await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(r => r.SnapshotId == id, ct))
                throw new InvalidDataException("Existing Georgia snapshot differs from verified capture.");
            staged?.Invoke(rows.Count);
            await transaction.CommitAsync(ct);
            return id;
        }
        var baseline = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking().Where(s => s.State == State))
            .FirstOrDefaultAsync(ct);
        var hold = false;
        if (baseline is not null)
        {
            var previousPeople = await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == baseline.Id, ct);
            var previousFirms = await db.RegulatoryFirms.Where(r => r.SnapshotId == baseline.Id)
                .Select(r => r.LicenseNumber).ToListAsync(ct);
            var numbers = firms.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            hold = baseline.ParserVersion == ParserVersion && previousPeople > 0
                && people.Count * 100L <= previousPeople * 90L;
            hold |= previousFirms.Any(n => !string.IsNullOrEmpty(n) && n.All(char.IsAsciiDigit) && !numbers.Contains(n));
        }
        var now = DateTime.UtcNow;
        db.RegulatoryDataSnapshots.Add(new()
        {
            Id = id, State = State, ParserVersion = ParserVersion, SourceUrl = SourcePage,
            SourceName = "GREC all-status; NOT certified census: single-digit licenses unqueryable; short licenses hidden at saturated 50-row cap",
            RetrievedAtUtc = archive.RetrievedAtUtc, ImportedAtUtc = now,
            Status = hold ? RegulatorySnapshotStatuses.PendingReview : RegulatorySnapshotStatuses.Approved,
            ReviewedAtUtc = hold ? null : now, ActivatedAtUtc = hold ? null : now
        });
        await db.SaveChangesAsync(ct);
        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
        foreach (var batch in rows.Select((row, index) => (row, index)).Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, r.index + 1, Number(r.row),
                    r.row.Kind == "RE-PR" ? r.row.Fields[2] : "BKFM", r.row.Fields[3],
                    JsonSerializer.Serialize(new
                    {
                        row = r.row, source = SourcePage, artifact = Path.GetFileName(path), archiveSha256 = archive.Hash,
                        parserVersion = ParserVersion,
                        queries = provenance[RowKey(r.row)],
                        normalization = Caveat + " All returned statuses retained. Original response observations remain in the full JSON artifact or ZIP evidence artifact. No affiliations, contact consent, issue dates or inherited freshness inferred."
                    }, JsonOptions) }).ToList(), ct);
        foreach (var batch in people.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseStatus", "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, State, Number(r), r.Fields[0],
                    r.Fields[2] switch { "SLSP" => "Salesperson", "BRKR" => "Broker", "CAM" => "Community Association Manager",
                        _ => throw new InvalidDataException("Unsupported Georgia individual license type.") },
                    r.Fields[2], r.Fields[3], Date(r.Fields[4]), false, false, false }).ToList(), ct);
        foreach (var batch in firms.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseRenewalDate", "Industry"],
                batch.Select(g =>
                {
                    var f = g.First().Fields;
                    var dbas = g.Select(r => r.Fields[7]).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
                    return new object?[] { Guid.NewGuid(), id, State, g.Key, f[0],
                        dbas.Length == 1 && dbas[0].Length <= 200 ? dbas[0] : null, f[3], Date(f[4]), RegulatoryIndustries.RealEstate };
                }).ToList(), ct);
        staged?.Invoke(rows.Count);
        await transaction.CommitAsync(ct);
        return id;
    }

    private static string Number(GeorgiaRosterRow row) => row.Fields[row.Kind == "RE-PR" ? 1 : 2];
    private static string RowKey(GeorgiaRosterRow row) => JsonSerializer.Serialize(row, JsonOptions);
    private static bool Hash(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);
    private static bool Timestamp(DateTime date) => date != default && date.Kind == DateTimeKind.Utc && date <= DateTime.UtcNow.AddMinutes(5);
    private static string Text(string value) => WebUtility.HtmlDecode(Regex.Replace(
        Regex.Replace(value, @"<(script|style)\b[^>]*>[\s\S]*?</\1>", "", RegexOptions.IgnoreCase, Timeout),
        "<[^>]*>", "", RegexOptions.None, Timeout)).Trim();
    private static DateOnly? Date(string value) => value.Length == 0 ? null
        : DateOnly.TryParseExact(value, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new InvalidDataException("Invalid Georgia published renewal date.");
}
