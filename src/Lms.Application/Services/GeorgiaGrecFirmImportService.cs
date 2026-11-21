using System.Globalization;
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

public sealed record GeorgiaFirmObservation(string Prefix, DateTimeOffset AcquiredAtUtc,
    string ResponseSha256, string[] Fields, string History);
public sealed record GeorgiaFirmQuery(string Prefix, DateTimeOffset AcquiredAtUtc, string Sha256, long Bytes,
    string Source, GeorgiaFirmFilters Filters);
public sealed record GeorgiaFirmFilters(string EntityType, string FirmType, string AuthorizationNumber);
public sealed record GeorgiaFirmCapture(GeorgiaFirmQuery[] Queries, GeorgiaFirmObservation[] Observations);
public sealed record GeorgiaFirmCandidate(string Number, string Name, DateOnly? Renewal, string[] Dbas);
public sealed record GeorgiaFirmArchive(string Hash, DateTime RetrievedAtUtc, GeorgiaFirmCapture Capture,
    IReadOnlyList<GeorgiaFirmCandidate> ActiveFirms, int Conflicts);

public sealed class GeorgiaGrecFirmImportService(ApplicationDbContext db)
{
    public const string State = "Georgia";
    public const string ParserVersion = "georgia-grec-firm-prefix-capture-v1";
    public const string SourcePage = "https://ata.grec.state.ga.us/Account/Search";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(3);

    public static async Task<GeorgiaFirmArchive> ValidateAsync(string root, CancellationToken ct = default)
    {
        var path = Path.Combine(root, "capture.json");
        if (new FileInfo(path).Length is <= 0 or > 256 * 1024 * 1024)
            throw new InvalidDataException("Georgia capture exceeds its size limit.");
        await using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        stream.Position = 0;
        var capture = await JsonSerializer.DeserializeAsync<GeorgiaFirmCapture>(stream, JsonOptions, ct)
            ?? throw new InvalidDataException("Missing Georgia capture.");
        if (capture.Queries is not { Length: > 0 and <= 20000 }
            || capture.Observations is not { Length: > 0 and <= 500000 })
            throw new InvalidDataException("Invalid Georgia capture population.");
        var observations = capture.Observations.ToLookup(r => r.Prefix, StringComparer.Ordinal);
        var queries = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var query in capture.Queries)
        {
            ct.ThrowIfCancellationRequested();
            if (query.Prefix is null || query.Prefix.Length > 8 || !query.Prefix.All(char.IsAsciiDigit)
                || query.Source != SourcePage || query.AcquiredAtUtc == default || query.Bytes is <= 0 or > 4 * 1024 * 1024
                || query.Filters is null || query.Filters.EntityType != "Company" || query.Filters.FirmType != "RE-FM"
                || query.Filters.AuthorizationNumber != query.Prefix || queries.ContainsKey(query.Prefix))
                throw new InvalidDataException("Invalid or duplicate Georgia company query.");
            var response = await File.ReadAllBytesAsync(Path.Combine(root, "responses",
                (query.Prefix.Length == 0 ? "all" : query.Prefix) + ".html"), ct);
            if (response.Length != query.Bytes || !Convert.ToHexString(SHA256.HashData(response))
                .Equals(query.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Georgia response hash or size mismatch.");
            var html = new UTF8Encoding(false, true).GetString(response);
            var table = Regex.Matches(html, @"<table\b[^>]*>[\s\S]*?</table>", RegexOptions.IgnoreCase, RegexTimeout)
                .Select(m => m.Value).SingleOrDefault(t => t.Contains("Broker's License #", StringComparison.Ordinal));
            var actual = new List<string[]>();
            if (table is null)
            {
                if (!html.Contains("No records found.", StringComparison.Ordinal))
                    throw new InvalidDataException("Georgia response is not a verified empty result.");
            }
            else
            {
                var headers = Regex.Matches(table, @"<th\b[^>]*>([\s\S]*?)</th>", RegexOptions.IgnoreCase, RegexTimeout)
                    .Select(m => Text(m.Groups[1].Value)).ToArray();
                string[] expected = ["Firm Name", "Firm Location", "License", "License Status", "Renewal Due Date",
                    "Phone", "Email", "DBAName", "# of Active Agents", "Broker's License #", "History"];
                if (!headers.SequenceEqual(expected))
                    throw new InvalidDataException("Georgia company headers changed.");
                foreach (Match row in Regex.Matches(table, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase, RegexTimeout))
                {
                    if (!Regex.IsMatch(row.Value, @"<td\b", RegexOptions.IgnoreCase, RegexTimeout)) continue;
                    var fields = Regex.Matches(row.Groups[1].Value, @"<td\b[^>]*>([\s\S]*?)(?=</td>|<td\b|$)",
                            RegexOptions.IgnoreCase, RegexTimeout)
                        .Select(m => Text(m.Groups[1].Value)).ToArray();
                    actual.Add(fields);
                }
            }
            var saved = observations[query.Prefix].ToList();
            if (actual.Count > 50 || actual.Count != saved.Count)
                throw new InvalidDataException("Georgia response row count disagrees with capture.");
            for (var index = 0; index < saved.Count; index++)
            {
                var row = saved[index];
                var f = row.Fields;
                if (f is not { Length: 11 } || f.Any(v => v is null || v.Length > 1024)
                    || !f.SequenceEqual(actual[index]) || row.AcquiredAtUtc != query.AcquiredAtUtc
                    || !row.ResponseSha256.Equals(query.Sha256, StringComparison.OrdinalIgnoreCase)
                    || f[0].Length is 0 or > 200 || f[2].Length is 0 or > 40 || !f[2].All(char.IsAsciiDigit)
                    || !f[2].StartsWith(query.Prefix, StringComparison.Ordinal) || f[3].Length is 0 or > 40
                    || !int.TryParse(f[8], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                    || row.History != $"/Account/ViewHistoryCertification?pAuthorizationNumber={f[2]}&pAuthorizationType=BKFM")
                    throw new InvalidDataException("Invalid Georgia firm identity or retained row.");
                Date(f[4]);
            }
            queries.Add(query.Prefix, actual.Count);
        }
        if (observations.Any(g => !queries.ContainsKey(g.Key)))
            throw new InvalidDataException("Georgia observation lacks query evidence.");
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Visit(string prefix)
        {
            if (!queries.TryGetValue(prefix, out var count))
                throw new InvalidDataException("Incomplete Georgia numeric-prefix coverage.");
            visited.Add(prefix);
            if (count == 50)
            {
                if (prefix.Length == 8) throw new InvalidDataException("Georgia terminal prefix is truncated.");
                foreach (var digit in "0123456789") Visit(prefix + digit);
            }
        }
        Visit("");
        if (visited.Count != queries.Count) throw new InvalidDataException("Unexpected Georgia query outside coverage tree.");
        var firms = new List<GeorgiaFirmCandidate>();
        var conflicts = 0;
        foreach (var group in capture.Observations.GroupBy(r => r.Fields[2], StringComparer.Ordinal))
        {
            var cores = group.Select(r => JsonSerializer.Serialize(new[]
                { r.Fields[0], r.Fields[3], r.Fields[4], r.Fields[9] })).Distinct(StringComparer.Ordinal).Count();
            if (cores != 1) { conflicts++; continue; }
            var first = group.First().Fields;
            if (first[3] != "ACTIVE") continue;
            var dbas = group.Select(r => r.Fields[7]).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            firms.Add(new(first[2], first[0], Date(first[4]), dbas));
        }
        if (firms.Count == 0) throw new InvalidDataException("Georgia has no consistent active firm candidates.");
        return new(hash, capture.Queries.Max(q => q.AcquiredAtUtc).UtcDateTime, capture, firms, conflicts);
    }

    private static string Text(string html) => WebUtility.HtmlDecode(
        Regex.Replace(html, "<[^>]*>", "", RegexOptions.None, RegexTimeout)).Trim();
    private static DateOnly? Date(string value) => value.Length == 0 ? null
        : DateOnly.TryParseExact(value, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new InvalidDataException("Invalid Georgia published renewal date.");

    public async Task<Guid> ImportAsync(string root, CancellationToken ct = default)
    {
        var archive = await ValidateAsync(root, ct);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + archive.Hash)).AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (existing is not null)
        {
            var inheritedPeople = await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id, ct);
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id, ct) != archive.ActiveFirms.Count
                || await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id, ct)
                    != archive.Capture.Observations.Length + inheritedPeople
                || await db.RegulatoryFirmLocations.AnyAsync(r => r.SnapshotId == id, ct)
                || await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(r => r.SnapshotId == id, ct))
                throw new InvalidDataException("Existing Georgia snapshot differs from validated capture.");
            await transaction.CommitAsync(ct);
            return id;
        }
        var baseline = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking().Where(s => s.State == State))
            .FirstOrDefaultAsync(ct);
        var originalPeople = baseline is null ? [] : await db.RegulatoryLicensees.AsNoTracking()
            .Where(p => p.SnapshotId == baseline.Id).ToListAsync(ct);
        var previousFirms = baseline is null ? [] : await db.RegulatoryFirms.AsNoTracking()
            .Where(f => f.SnapshotId == baseline.Id && f.LicenseStatus == "ACTIVE").Select(f => f.LicenseNumber).ToListAsync(ct);
        var numbers = archive.ActiveFirms.Select(f => f.Number).ToHashSet(StringComparer.Ordinal);
        var hold = previousFirms.Any(number => !numbers.Contains(number));
        var now = DateTime.UtcNow;
        var snapshot = new RegulatoryDataSnapshot
        {
            Id = id, State = State, ParserVersion = ParserVersion, SourceUrl = SourcePage,
            SourceName = "GREC active firm lookup; partial coverage; inherited individuals are older evidence; no new affiliations",
            RetrievedAtUtc = archive.RetrievedAtUtc, ImportedAtUtc = now,
            Status = hold ? RegulatorySnapshotStatuses.PendingReview : RegulatorySnapshotStatuses.Approved,
            ReviewedAtUtc = hold ? null : now, ActivatedAtUtc = hold ? null : now
        };
        db.RegulatoryDataSnapshots.Add(snapshot);
        foreach (var original in originalPeople)
        {
            var person = (RegulatoryLicensee)db.Entry(original).CurrentValues.ToObject();
            person.Id = Guid.NewGuid(); person.SnapshotId = id;
            db.RegulatoryLicensees.Add(person);
            db.RegulatorySourceRecords.Add(new()
            {
                SnapshotId = id, SourceRowNumber = archive.Capture.Observations.Length
                    + db.ChangeTracker.Entries<RegulatoryLicensee>().Count(e => e.State == EntityState.Added),
                LicenseNumber = person.LicenseNumber, LicenseType = person.LicenseType, LicenseStatus = person.LicenseStatus,
                SourceRecordJson = JsonSerializer.Serialize(new { inheritedSnapshot = baseline!.Id,
                    acquiredAtUtc = baseline.RetrievedAtUtc, individual = original,
                    normalization = "Preserved older individual fields; not refreshed by firm-only collection; no new affiliation" })
            });
        }
        await db.SaveChangesAsync(ct);
        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
        foreach (var batch in archive.Capture.Observations.Select((row, index) => (row, index)).Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, r.index + 1, r.row.Fields[2], "Real Estate Company",
                    r.row.Fields[3], JsonSerializer.Serialize(new
                    {
                        observation = r.row,
                        normalization = "Only consistent ACTIVE identity groups imported; all DBA/contact/city variants retained. Multiple DBAs are not collapsed to an arbitrary primary DBA. No street address, consent or affiliation inferred."
                    }) }).ToList(), ct);
        foreach (var batch in archive.ActiveFirms.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseRenewalDate", "Industry"],
                batch.Select(f => new object?[] { Guid.NewGuid(), id, State, f.Number, f.Name,
                    f.Dbas.Length == 1 && f.Dbas[0].Length <= 200 ? f.Dbas[0] : null,
                    "ACTIVE", f.Renewal, RegulatoryIndustries.RealEstate }).ToList(), ct);
        await transaction.CommitAsync(ct);
        return id;
    }
}
