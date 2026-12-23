using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.VisualBasic.FileIO;

namespace Lms.Application.Services;

public sealed record WashingtonDolRow(
    long SourceRowNumber, string RecordKind, string LicenseNumber, string PublishedName,
    string SourceLicenseType, string SourceStatus, string? SubStatus, string? DisciplinaryAction,
    string? City, string? TradeName, string? AssumedNames, string? UbiNumber, string? ReviewOutcome,
    string[] Fields);

public sealed class WashingtonDolBulkImportService(ApplicationDbContext db)
{
    public const string State = "Washington";
    public const string ParserVersion = "washington-dol-seattle-active-v1";
    public const string SourcePage = "https://professions.dol.wa.gov/s/license-lookup";
    public const string FileName = "Washington_Seattle_Full_Development_Campaign_20261011.csv";
    public static readonly string[] Headers =
    [
        "State", "RecordKind", "LicenseNumber", "PublishedName", "SourceLicenseType", "SourceStatus",
        "SubStatus", "DisciplinaryAction", "City", "QueryCity", "TradeName", "AssumedNames",
        "UbiNumber", "CampaignSegment", "UsageRestriction", "RelationshipEvidence", "CaptureDate",
        "SourceFile", "SourceUrl", "ReviewOutcome"
    ];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(FileName, FileName, Headers.Length) { SourceUrl = SourcePage }];

    public static List<WashingtonDolRow> ReadRows(string path, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        var rows = new List<WashingtonDolRow>();
        var identities = new HashSet<(string Kind, string Number, string Type)>(StringTupleComparer.Instance);
        using var parser = new TextFieldParser(path, new UTF8Encoding(true, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(Headers))
                throw new InvalidDataException("Washington Seattle campaign CSV header changed.");
            long rowNumber = 1;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                rowNumber++;
                if (fields.Length != Headers.Length || rowNumber > 1_000_000)
                    throw new InvalidDataException($"Washington row {rowNumber} has invalid columns.");
                if (fields[0].Trim() != State || fields[18].Trim() != SourcePage)
                    throw new InvalidDataException($"Washington source identity is invalid at row {rowNumber}.");
                var kind = Required(fields[1], 20, "record kind", rowNumber);
                if (kind is not ("Individual" or "Firm license"))
                    throw new InvalidDataException($"Unexpected Washington record kind at row {rowNumber}.");
                var number = Required(fields[2], 40, "license number", rowNumber);
                var type = Required(fields[4], 120, "license type", rowNumber);
                if (!identities.Add((kind, number, type)))
                    throw new InvalidDataException(
                        $"Duplicate Washington typed credential {number}/{type} at row {rowNumber}.");
                if (fields[16].Trim() != "2026-10-11")
                    throw new InvalidDataException($"Unexpected Washington capture date at row {rowNumber}.");
                rows.Add(new(rowNumber, kind, number, Required(fields[3], 200, "published name", rowNumber),
                    type, Required(fields[5], 40, "status", rowNumber), Optional(fields[6], 40),
                    Optional(fields[7], 40), Optional(fields[8], 80), Optional(fields[10], 200),
                    Optional(fields[11], 2_000), Optional(fields[12], 40), Optional(fields[19], 500), fields));
                if ((rowNumber - 1) % 5_000 == 0) progress?.Invoke(rowNumber - 1);
            }
            progress?.Invoke(rowNumber - 1);
        }
        catch (MalformedLineException ex) { throw new InvalidDataException("Malformed Washington campaign CSV.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Washington campaign CSV must be UTF-8.", ex); }
        if (rows.Count == 0) throw new InvalidDataException("Washington campaign CSV is empty.");
        return rows;
    }

    public static long CheckFile(string path, CancellationToken ct = default, Action<long>? progress = null) =>
        ReadRows(path, ct, progress).Count;

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing Washington acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != FileName)
            throw new InvalidDataException("Washington archive requires the combined Seattle campaign CSV.");
        var entry = entries[0];
        if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
            || entry.Columns is null || entry.Columns.Count != 1
            || !entry.Columns.TryGetValue(Headers.Length.ToString(CultureInfo.InvariantCulture), out var rows)
            || rows != entry.Rows)
            throw new InvalidDataException("Invalid Washington acquisition metadata.");
        var path = FloridaBulkImportService.ArchiveFile(root, FileName);
        await using var file = File.OpenRead(path);
        if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
            .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Washington campaign CSV hash or size mismatch.");
        if (CheckFile(path, ct, count => progress?.Invoke(FileName, count, entry.Bytes)) != entry.Rows)
            throw new InvalidDataException("Washington campaign row count differs from its manifest.");
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var rows = ReadRows(FloridaBulkImportService.ArchiveFile(root, FileName), ct);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + entries[0].Sha256.ToUpperInvariant()))
            .AsSpan(0, 16));
        var people = rows.Where(row => row.RecordKind == "Individual").ToList();
        var firms = rows.Where(row => row.RecordKind == "Firm license").ToList();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firms.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != rows.Count)
                throw new InvalidDataException("Existing Washington snapshot conflicts with the validated archive.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(rows.Count);
            return id;
        }
        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Washington DOL Seattle Active-only development capture",
                SourcePage, ParserVersion, new DateTime(2026, 10, 11, 0, 0, 0, DateTimeKind.Utc),
                DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);
        long stagedRows = 0;
        foreach (var group in rows.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus",
                    "SourceRecordJson"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, row.SourceRowNumber, row.LicenseNumber, row.SourceLicenseType,
                    row.SourceStatus, JsonSerializer.Serialize(new
                    {
                        source_file = FileName, source_row = row.SourceRowNumber,
                        review_outcome = row.ReviewOutcome,
                        fields = Headers.Zip(row.Fields).ToDictionary(pair => pair.First, pair => pair.Second)
                    })
                }).ToList(), ct);
            stagedRows += group.Length;
            staged?.Invoke(stagedRows);
        }
        foreach (var group in people.Chunk(200))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, State, row.LicenseNumber, row.PublishedName,
                    row.SourceLicenseType == "Real Estate Managing Broker" ? "Managing Broker" : "Broker",
                    row.SourceLicenseType,
                    row.SourceLicenseType == "Real Estate Managing Broker" ? "Managing" : "Broker",
                    row.SourceStatus, row.DisciplinaryAction?.Equals("Yes", StringComparison.OrdinalIgnoreCase) == true,
                    false, false
                }).ToList(), ct);
        }
        foreach (var group in firms.Chunk(200))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "Address", "Industry"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, State, row.LicenseNumber, row.PublishedName, row.TradeName,
                    row.SourceStatus, row.City, RegulatoryIndustries.RealEstate
                }).ToList(), ct);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string Required(string value, int limit, string field, long row)
    {
        var result = value.Trim();
        return result.Length is > 0 && result.Length <= limit ? result
            : throw new InvalidDataException($"Invalid Washington {field} at row {row}.");
    }

    private static string? Optional(string value, int limit)
    {
        var result = value.Trim();
        if (result.Length > limit) throw new InvalidDataException("Washington field exceeds the model limit.");
        return result.Length == 0 ? null : result;
    }

    private sealed class StringTupleComparer : IEqualityComparer<(string Kind, string Number, string Type)>
    {
        public static readonly StringTupleComparer Instance = new();
        public bool Equals((string Kind, string Number, string Type) x,
            (string Kind, string Number, string Type) y) =>
            x.Kind.Equals(y.Kind, StringComparison.Ordinal)
            && x.Number.Equals(y.Number, StringComparison.OrdinalIgnoreCase)
            && x.Type.Equals(y.Type, StringComparison.Ordinal);
        public int GetHashCode((string Kind, string Number, string Type) value) =>
            HashCode.Combine(value.Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(value.Number), value.Type);
    }
}
