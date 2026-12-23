using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed record GeorgiaSampleQuery(string Prefix, DateTime AcquiredAtUtc, long Bytes, string Sha256, int Rows);
public sealed record GeorgiaSamplePerson(string[] Fields, string History, string Prefix, int Index);
public sealed record GeorgiaIndividualSample(string Source, string Purpose, GeorgiaSampleQuery[] Queries, GeorgiaSamplePerson[] Selected);

public sealed class GeorgiaIndividualSampleImportService(ApplicationDbContext db)
{
    public const string ParserVersion = "ga-grec-individual-functional-sample-v1";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public static async Task<(GeorgiaIndividualSample Sample, string Hash)> ValidateAsync(string root, CancellationToken ct = default)
    {
        var path = Path.Combine(root, "sample.json");
        if (new FileInfo(path).Length is <= 0 or > 4 * 1024 * 1024)
            throw new InvalidDataException("Georgia sample exceeds its size limit.");
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var sample = JsonSerializer.Deserialize<GeorgiaIndividualSample>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Missing Georgia sample.");
        if (sample.Source != GeorgiaGrecFirmImportService.SourcePage || !sample.Purpose.Contains("not statewide", StringComparison.Ordinal)
            || sample.Queries is not { Length: > 0 and <= 35 } || sample.Selected is not { Length: 200 }
            || sample.Selected.Any(person => person.Fields is not { Length: 8 })
            || sample.Selected.Select(person => person.Fields[1]).Distinct(StringComparer.Ordinal).Count() != 200)
            throw new InvalidDataException("Georgia requires 200 distinct, explicitly labeled sample records.");
        var queries = new Dictionary<string, string[][]>(StringComparer.Ordinal);
        foreach (var query in sample.Queries)
        {
            ct.ThrowIfCancellationRequested();
            if (query.Prefix is not { Length: 2 } || !query.Prefix.All(char.IsAsciiDigit)
                || query.AcquiredAtUtc == default || query.AcquiredAtUtc > DateTime.UtcNow.AddMinutes(5)
                || query.Bytes is <= 0 or > 4 * 1024 * 1024 || queries.ContainsKey(query.Prefix))
                throw new InvalidDataException("Invalid Georgia sample query.");
            var response = await File.ReadAllBytesAsync(Path.Combine(root, "responses", query.Prefix + ".html"), ct);
            if (response.Length != query.Bytes || !Convert.ToHexString(SHA256.HashData(response)).Equals(query.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Georgia response hash or length mismatch.");
            var html = new System.Text.UTF8Encoding(false, true).GetString(response);
            foreach (var (name, value) in new[] { ("EntityType", "RE-PR"), ("AuthorizationNumber", query.Prefix),
                ("FirmType", ""), ("City", ""), ("Name", ""), ("LastName", "") })
            {
                if (!Regex.IsMatch(html, $"<input\\b[^>]*name=\"{name}\"[^>]*value=\"{value}\"", RegexOptions.None, Timeout))
                    throw new InvalidDataException("Georgia response query fields do not match the sample scope.");
            }
            var table = Regex.Matches(html, @"<table\b[^>]*>[\s\S]*?</table>", RegexOptions.IgnoreCase, Timeout)
                .Select(match => match.Value).SingleOrDefault(value => value.Contains("License Type", StringComparison.Ordinal));
            var rows = new List<string[]>();
            if (table is null)
            {
                if (!html.Contains("No records found.", StringComparison.Ordinal))
                    throw new InvalidDataException("Unrecognized Georgia response or access challenge.");
            }
            else
            {
                var headers = Regex.Matches(table, @"<th\b[^>]*>([\s\S]*?)</th>", RegexOptions.IgnoreCase, Timeout)
                    .Select(match => Text(match.Groups[1].Value));
                if (!headers.SequenceEqual(new[] { "Full Name", "License", "License Type", "License Status",
                    "Renewal Due Date", "Firm Name", "Firm Role", "History" }))
                    throw new InvalidDataException("Georgia individual headers changed.");
                foreach (Match row in Regex.Matches(table, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase, Timeout))
                {
                    if (!row.Value.Contains("<td", StringComparison.OrdinalIgnoreCase)) continue;
                    var fields = Regex.Matches(row.Groups[1].Value, @"<td\b[^>]*>([\s\S]*?)(?=</td>|<td\b|$)",
                        RegexOptions.IgnoreCase, Timeout).Select(match => Text(match.Groups[1].Value)).ToArray();
                    if (fields.Length != 8 || !fields[1].All(char.IsAsciiDigit) || !fields[1].StartsWith(query.Prefix, StringComparison.Ordinal))
                        throw new InvalidDataException("Invalid Georgia individual result.");
                    rows.Add(fields);
                }
            }
            if (rows.Count != query.Rows || rows.Count > 50)
                throw new InvalidDataException("Georgia sample response count mismatch.");
            queries.Add(query.Prefix, rows.ToArray());
        }
        foreach (var person in sample.Selected)
        {
            var fields = person.Fields;
            if (!queries.TryGetValue(person.Prefix, out var rows) || person.Index < 0 || person.Index >= rows.Length
                || !fields.SequenceEqual(rows[person.Index]) || fields[0].Length is 0 or > 200
                || fields[1].Length is 0 or > 40 || fields[2] is not ("SLSP" or "BRKR" or "CAM")
                || fields[3].Length is 0 or > 100 || fields.Any(value => value.Length > 1024)
                || person.History != $"/Account/ViewHistoryCertification?pAuthorizationNumber={fields[1]}&pAuthorizationType={fields[2]}")
                throw new InvalidDataException("Selected Georgia person differs from retained official evidence.");
            Date(fields[4]);
        }
        return (sample, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    public async Task<Guid> ImportAsync(string root, CancellationToken ct = default)
    {
        var (sample, hash) = await ValidateAsync(root, ct);
        var id = new Guid(Convert.FromHexString(hash).AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != "Georgia" || existing.ParserVersion != ParserVersion
                || await db.RegulatoryLicensees.CountAsync(person => person.SnapshotId == id, ct) != 200)
                throw new InvalidDataException("Existing Georgia sample differs from its verified capture.");
            return id;
        }
        var baseline = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking().Where(snapshot => snapshot.State == "Georgia")).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Georgia sample import requires an existing roster whose firms can be preserved.");
        var firms = await db.RegulatoryFirms.AsNoTracking().Where(firm => firm.SnapshotId == baseline.Id).ToListAsync(ct);
        var now = DateTime.UtcNow;
        db.RegulatoryDataSnapshots.Add(new()
        {
            Id = id, State = "Georgia", SourceName = "GREC 200-individual functional-test sample; NOT statewide totals; inherited firms are older evidence",
            SourceUrl = sample.Source, ParserVersion = ParserVersion, RetrievedAtUtc = sample.Queries.Max(query => query.AcquiredAtUtc),
            ImportedAtUtc = now, Status = RegulatorySnapshotStatuses.Approved, ReviewedAtUtc = now, ActivatedAtUtc = now
        });
        foreach (var (person, index) in sample.Selected.Select((person, index) => (person, index)))
        {
            var fields = person.Fields;
            db.RegulatoryLicensees.Add(new()
            {
                SnapshotId = id, State = "Georgia", LicenseNumber = fields[1], Name = fields[0],
                SourceLicenseType = fields[2], LicenseType = fields[2] switch
                { "SLSP" => "Salesperson", "BRKR" => "Broker", _ => "Community Association Manager" },
                LicenseStatus = fields[3], LicenseRenewalDate = Date(fields[4])
            });
            db.RegulatorySourceRecords.Add(new()
            {
                SnapshotId = id, SourceRowNumber = index + 1, LicenseNumber = fields[1], LicenseType = fields[2], LicenseStatus = fields[3],
                SourceRecordJson = JsonSerializer.Serialize(new { sample.Purpose, person,
                    query = sample.Queries.Single(query => query.Prefix == person.Prefix),
                    normalization = "Convenience sample, not representative. No contact, education hours or affiliations inferred." })
            });
        }
        await db.SaveChangesAsync(ct);
        foreach (var batch in firms.Select((firm, index) => (firm, index)).Chunk(200))
        {
            foreach (var (original, index) in batch)
            {
                var firm = (RegulatoryFirm)db.Entry(original).CurrentValues.ToObject();
                firm.Id = Guid.NewGuid(); firm.SnapshotId = id;
                db.RegulatoryFirms.Add(firm);
                db.RegulatorySourceRecords.Add(new()
                {
                    SnapshotId = id, SourceRowNumber = 201 + index, LicenseNumber = firm.LicenseNumber,
                    LicenseType = "Inherited firm", LicenseStatus = firm.LicenseStatus,
                    SourceRecordJson = JsonSerializer.Serialize(new { inheritedSnapshot = baseline.Id,
                        acquiredAtUtc = baseline.RetrievedAtUtc, firm = original, normalization = "Older firm evidence preserved; not refreshed by individual sample." })
                });
            }
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return id;
    }

    private static string Text(string value) => WebUtility.HtmlDecode(Regex.Replace(value, "<[^>]*>", "", RegexOptions.None, Timeout)).Trim();
    private static DateOnly? Date(string value) => value.Length == 0 ? null
        : DateOnly.TryParseExact(value, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new InvalidDataException("Invalid Georgia sample renewal date.");
}
