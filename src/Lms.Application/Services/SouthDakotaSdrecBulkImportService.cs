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

public sealed record SouthDakotaSdrecPage(int Index, int TotalRows, int PageCount, string[] RowsHtml, int Pass = 1);
public sealed record SouthDakotaSdrecCapture(string SourceUrl, DateTimeOffset AcquiredAtUtc,
    int PageSize, int TotalRows, SouthDakotaSdrecPage[] Pages, int Passes = 1)
{
    public SouthDakotaFirmCityCapture? FirmCities { get; init; }
}
public sealed record SouthDakotaSdrecRow(string SourceId, string Name, string Type, string Status,
    string City, string AddressState, string FirmName, string Phone, string Number, string RenewalYear, DateOnly? Issued);

public sealed class SouthDakotaSdrecBulkImportService(ApplicationDbContext db)
{
    public const string State = "South Dakota";
    public const string SourcePage = "https://sdrec.sd.gov/registration/licenseelist.aspx";
    public const string FirmSourcePage = "https://sdrec.sd.gov/registration/firmlist.aspx";
    public const string ParserVersion = "south-dakota-sdrec-statewide-individuals-v2";
    public const string FileName = "south-dakota-roster.json";
    public const int MaxBytes = 256 * 1024 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(FileName, FileName, 11) { SourceUrl = SourcePage }];
    public static string CredentialType(string type) => type.EndsWith(" (additional)", StringComparison.Ordinal)
        ? type[..^13] : type;
    public static bool IsRealEstate(string type) => CredentialType(type) is "Broker" or "Broker Associate"
        or "Property Manager" or "Res. Rental Agent" or "Salesperson" or "Timeshare Agent" or "Auctioneer";

    public static SouthDakotaSdrecPage ParsePage(string html, int expectedIndex)
    {
        var index = Regex.Match(html, "_currentPageIndex\":(\\d+)", RegexOptions.None, RegexTimeout);
        var total = Regex.Match(html, @"<strong>(\d+)</strong> items in <strong>(\d+)</strong> pages",
            RegexOptions.None, RegexTimeout);
        if (!index.Success || !total.Success || int.Parse(index.Groups[1].Value, CultureInfo.InvariantCulture) != expectedIndex
            || !html.Contains(">LicenseeID</th>", StringComparison.Ordinal))
            throw new InvalidDataException("South Dakota roster pagination or schema changed.");
        var rows = Regex.Matches(html, "<tr class=\"rg(?:Alt)?Row\"[^>]*>[\\s\\S]*?</tr>", RegexOptions.None, RegexTimeout)
            .Select(m => m.Value).ToArray();
        return new(expectedIndex, int.Parse(total.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(total.Groups[2].Value, CultureInfo.InvariantCulture), rows);
    }

    public static SouthDakotaSdrecRow ParseRow(string html)
    {
        var cells = Regex.Matches(html, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.None, RegexTimeout)
            .Select(m => WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, "<[^>]*>", "", RegexOptions.None, RegexTimeout))
                .Replace('\u00a0', ' ').Trim()).ToArray();
        if (cells.Length != 11) throw new InvalidDataException("South Dakota roster must have eleven columns.");
        static bool Digits(string value, int max) => value.Length > 0 && value.Length <= max && value.All(char.IsAsciiDigit);
        if (!Digits(cells[0], 20) || !Digits(cells[8], 40) || cells[8] == "0"
            || cells[1].Length is 0 or > 160 || cells[3].Length is 0 or > 40
            || cells[4].Length > 160 || cells[5].Length > 2 || cells[6].Length > 200 || cells[7].Length > 80
            || cells[9].Length != 4 || !Digits(cells[9], 4)
            || !IsRealEstate(cells[2]) && cells[2] is not ("Home Inspector" or "Reg. Home Inspector" or "Lic. Home Inspector"))
            throw new InvalidDataException($"Invalid South Dakota published license identity or source fields (type '{cells[2]}', license '{cells[8]}', renewal year '{cells[9]}').");
        DateOnly? issued = null;
        if (cells[10].Length > 0)
        {
            if (!DateOnly.TryParseExact(cells[10], ["M/d/yyyy", "MM/dd/yyyy", "MM/d/yyyy", "M/dd/yyyy"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new InvalidDataException("Invalid South Dakota issue date.");
            issued = date;
        }
        return new(cells[0], cells[1], cells[2], cells[3], cells[4], cells[5], cells[6], cells[7], cells[8], cells[9], issued);
    }

    public static SouthDakotaSdrecCapture ReadCapture(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length > MaxBytes) throw new InvalidDataException("South Dakota capture exceeds 256 MiB.");
        using var stream = File.OpenRead(path);
        var capture = JsonSerializer.Deserialize<SouthDakotaSdrecCapture>(stream)
            ?? throw new InvalidDataException("Missing South Dakota roster capture.");
        if (capture.SourceUrl != SourcePage || capture.AcquiredAtUtc == default || capture.PageSize != 25
            || capture.TotalRows is <= 0 or > 300_000 || capture.Pages is null
            || capture.Passes is < 1 or > 3 || capture.Pages.Length is 0 or > 12_000
            || capture.Pages.Any(p => p is null || p.RowsHtml is null)
            || capture.TotalRows != capture.Pages.Sum(p => p.RowsHtml.Length))
            throw new InvalidDataException("Incomplete South Dakota statewide roster capture.");
        var position = 0;
        for (var pass = 1; pass <= capture.Passes; pass++)
        {
            var index = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (position == capture.Pages.Length) throw new InvalidDataException("Missing South Dakota roster page.");
                var page = capture.Pages[position++];
                if (page.Pass != pass || page.Index != index || page.TotalRows is <= 0 or > 100_000
                    || page.PageCount != (page.TotalRows + 24) / 25 || page.Index >= page.PageCount
                    || page.RowsHtml.Length != Math.Min(25, page.TotalRows - index * 25))
                    throw new InvalidDataException("Missing, incomplete or reordered South Dakota roster page.");
                foreach (var html in page.RowsHtml)
                {
                    if (html is null || html.Length > 16_384) throw new InvalidDataException("Invalid South Dakota source row.");
                    ParseRow(html);
                }
                if (++index == page.PageCount) break;
            }
        }
        if (position != capture.Pages.Length) throw new InvalidDataException("Unexpected South Dakota roster pages.");
        capture.FirmCities?.ToSupplement();
        return capture;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct);
        if (entries is null || entries.Count != 1) throw new InvalidDataException("South Dakota requires its complete roster capture and manifest.");
        var entry = entries[0];
        if (entry.File != FileName || entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0
            || entry.VerifiedAtUtc == default || entry.Columns.Count != 1
            || !entry.Columns.TryGetValue("11", out var count) || count != entry.Rows)
            throw new InvalidDataException("Invalid South Dakota acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, FileName);
        await using var file = File.OpenRead(path);
        if (file.Length != entry.Bytes || !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)),
            entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("South Dakota capture integrity check failed.");
        var capture = ReadCapture(path, ct);
        if (capture.TotalRows != entry.Rows || entry.SourceRowCount is { } reported && reported != capture.TotalRows)
            throw new InvalidDataException("South Dakota capture row count differs from its manifest.");
        progress?.Invoke(FileName, capture.TotalRows, file.Length);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null,
        SouthDakotaFirmCitySupplement? firmCities = null)
    {
        await ValidateArchiveAsync(root, ct, progress);
        var capture = ReadCapture(FloridaBulkImportService.ArchiveFile(root, FileName), ct);
        firmCities ??= capture.FirmCities?.ToSupplement();
        var observations = capture.Pages.SelectMany(p => p.RowsHtml.Select(html =>
            (Row: ParseRow(html), p.Pass, Page: p.Index + 1, Html: html))).ToList();
        var rows = observations.Select(o => o.Row).ToList();
        var groups = rows.Where(r => IsRealEstate(r.Type)).GroupBy(r => (r.Number, Type: CredentialType(r.Type))).ToList();
        var conflicts = groups.Where(g => g.Select(r => (r.SourceId, r.Name, r.Issued)).Distinct().Count() != 1)
            .Select(g => g.Key).ToHashSet();
        var records = new List<SouthDakotaSdrecRow>();
        foreach (var group in groups)
        {
            if (conflicts.Contains(group.Key)) continue;
            records.Add(group.Last() with { Type = group.Key.Type });
        }
        if (records.Count == 0) throw new InvalidDataException("South Dakota capture has no real-estate credentials.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var current = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(s => s.State == State))
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
        if (firmCities is null && current is { } currentId)
        {
            var metadata = await db.RegulatorySourceRecords.AsNoTracking().SingleOrDefaultAsync(r =>
                r.SnapshotId == currentId && r.LicenseType == SouthDakotaFirmCitySupplement.MetadataType, ct);
            if (metadata is not null)
            {
                var coverage = JsonSerializer.Deserialize<SouthDakotaFirmCitySupplement>(metadata.SourceRecordJson)
                    ?? throw new InvalidDataException("Missing stored firm city coverage.");
                var evidence = await db.RegulatorySourceRecords.AsNoTracking()
                    .Where(r => r.SnapshotId == currentId && r.LicenseType == SouthDakotaFirmCitySupplement.EvidenceType)
                    .OrderBy(r => r.SourceRowNumber).Select(r => r.SourceRecordJson).ToListAsync(ct);
                firmCities = coverage with { Rows = evidence.Select(json =>
                    JsonSerializer.Deserialize<SouthDakotaFirmCityEvidence>(json)
                    ?? throw new InvalidDataException("Missing stored firm city evidence.")).ToArray() };
            }
        }
        var firms = firmCities?.ValidatedFirms() ?? [];
        var extraEvidence = firmCities is null ? 0 : firmCities.Rows.Length + 1;
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + JsonSerializer.Serialize(rows)
            + (firmCities is null ? "" : "|partial-city-firms-v1|" + firmCities.Hash))).AsSpan(0, 16));
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id, ct) != rows.Count + extraEvidence
                || await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id, ct) != records.Count
                || await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id, ct) != firms.Count
                || await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(r => r.SnapshotId == id, ct))
                throw new InvalidDataException("Existing South Dakota snapshot disagrees with source evidence.");
            if (current != id && existing.Status == RegulatorySnapshotStatuses.Approved)
            {
                if (await OmitsPublishedFirmsAsync(current, firms, ct))
                {
                    existing.Status = RegulatorySnapshotStatuses.PendingReview;
                    existing.ActivatedAtUtc = null;
                    existing.ReviewedAtUtc = null;
                    existing.ReviewedByUserId = null;
                }
                else existing.ActivatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct, alreadyCurrent: current == id);
            return id;
        }
        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        var now = DateTime.UtcNow;
        var retrieved = firmCities is not null && firmCities.AcquiredAtUtc > capture.AcquiredAtUtc
            ? firmCities.AcquiredAtUtc : capture.AcquiredAtUtc;
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status", "ReviewedAtUtc", "ActivatedAtUtc"],
            [[id, State, firmCities is null
                ? $"SDREC public individual roster union ({capture.Passes} passes); {conflicts.Count} conflicting identities evidence only; firms not covered"
                : $"SDREC individuals + city firms; {firmCities.CompletedCities.Length} completed/{firmCities.FailedCities.Length} failed cities; partial; no affiliations",
                SourcePage, ParserVersion, retrieved.UtcDateTime, now, RegulatorySnapshotStatuses.Approved, now, now]], ct);
        long total = 0;
        foreach (var batch in observations.Select((observation, index) => (Observation: observation, Index: index)).Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, r.Index + 1,
                    r.Observation.Row.Number, r.Observation.Row.Type, r.Observation.Row.Status,
                    JsonSerializer.Serialize(new { row = r.Observation.Row, pass = r.Observation.Pass, page = r.Observation.Page,
                        normalization = conflicts.Contains((r.Observation.Row.Number, CredentialType(r.Observation.Row.Type)))
                            ? "Conflicting license identity; source evidence only"
                            : IsRealEstate(r.Observation.Row.Type) ? "Imported; duplicates and additional office rows collapsed; latest observed status retained" : "Home inspector; source evidence only",
                        source_html = r.Observation.Html }) }).ToList(), ct);
            total += batch.Length; staged?.Invoke(total);
        }
        foreach (var batch in records.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "LicenseLevel", "LicenseStatus",
                    "LicenseIssuedDate", "OriginalLicenseDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, State, r.Number, r.Name, r.Type,
                    r.Type == "Broker" ? "Managing Broker" : r.Type == "Broker Associate" ? "Broker" : r.Type,
                    r.Status, r.Issued, r.Issued, false, false, false }).ToList(), ct);
            total += batch.Length; staged?.Invoke(total);
        }
        if (firmCities is not null)
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseType", "SourceRecordJson"],
                [[Guid.NewGuid(), id, rows.Count + 1, SouthDakotaFirmCitySupplement.MetadataType,
                    JsonSerializer.Serialize(firmCities with { Rows = [] })]], ct);
            foreach (var batch in firmCities.Rows.Select((row, index) => (Row: row, Index: index)).Chunk(100))
                await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                    ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                    batch.Select(r => new object?[] { Guid.NewGuid(), id, rows.Count + r.Index + 2,
                        SouthDakotaFirmCitySupplement.ParseRow(r.Row.Html).Number, SouthDakotaFirmCitySupplement.EvidenceType,
                        SouthDakotaFirmCitySupplement.UnpublishedStatus, JsonSerializer.Serialize(r.Row) }).ToList(), ct);
            foreach (var batch in firms.Chunk(100))
                await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                    ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "LicenseStatus", "LicenseIssuedDate", "Address", "Industry"],
                    batch.Select(r => new object?[] { Guid.NewGuid(), id, State, r.Number, r.Name,
                        SouthDakotaFirmCitySupplement.UnpublishedStatus, r.Issued,
                        string.Join(", ", new[] { r.Address, r.City, r.AddressState }.Where(v => v.Length > 0)),
                        RegulatoryIndustries.RealEstate }).ToList(), ct);
        }
        if (await OmitsPublishedFirmsAsync(current, firms, ct))
        {
            var incoming = await db.RegulatoryDataSnapshots.SingleAsync(s => s.Id == id, ct);
            incoming.Status = RegulatorySnapshotStatuses.PendingReview;
            incoming.ActivatedAtUtc = null;
            incoming.ReviewedAtUtc = null;
            await db.SaveChangesAsync(ct);
        }
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private async Task<bool> OmitsPublishedFirmsAsync(Guid? baselineId, IReadOnlyList<SouthDakotaFirmCityRow> firms,
        CancellationToken ct)
    {
        if (baselineId is null) return false;
        var previousLicenses = await db.RegulatoryFirms.Where(r => r.SnapshotId == baselineId)
            .Select(r => r.LicenseNumber).ToListAsync(ct);
        var incomingLicenses = firms.Select(f => f.Number).ToHashSet(StringComparer.Ordinal);
        return previousLicenses.Any(number => !incomingLicenses.Contains(number));
    }
}
