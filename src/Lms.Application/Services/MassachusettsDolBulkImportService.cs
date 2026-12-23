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

public sealed record MassachusettsDolRow(
    long SourceRowNumber, string LicenseNumber, string PublishedName, string SourceLicenseType,
    string SourceStatus, DateOnly? OriginalIssueDate, DateOnly? Expiration, string SourceFile,
    int SourceRow, string? ReviewReason, string[] Fields);

public sealed class MassachusettsDolBulkImportService(ApplicationDbContext db)
{
    public const string State = "Massachusetts";
    public const string ParserVersion = "massachusetts-dol-partitioned-captures-v1";
    public const string SourcePage =
        "https://occupationallicensingandpermitting.mass.gov/madol/s/license-search-page";
    public const string CandidatesFile = "Massachusetts_Individual_Licenses_Import_Candidates_20261111.csv";
    public const string HoldsFile = "Massachusetts_Individual_Licenses_Review_Holds_20261111.csv";
    public static readonly string[] CandidateHeaders =
    [
        "LicenseNumber", "PublishedName", "SourceLicenseType", "SourceStatus", "OriginalIssueDate",
        "Expiration", "SourceFile", "SourceRow"
    ];
    public static readonly string[] HoldHeaders = [.. CandidateHeaders, "ReviewReason"];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(CandidatesFile, CandidatesFile, CandidateHeaders.Length) { SourceUrl = SourcePage },
        new(HoldsFile, HoldsFile, HoldHeaders.Length) { SourceUrl = SourcePage }
    ];

    public static long CheckFile(string path, string fileName, CancellationToken ct = default,
        Action<long>? progress = null) => ReadRows(path, fileName, ct, progress).Count;

    public static List<MassachusettsDolRow> ReadRows(string path, string fileName,
        CancellationToken ct = default, Action<long>? progress = null)
    {
        var isHold = fileName == HoldsFile;
        var headers = isHold ? HoldHeaders : fileName == CandidatesFile ? CandidateHeaders
            : throw new InvalidDataException("Unknown Massachusetts DOL source file.");
        var records = new List<MassachusettsDolRow>();
        var identities = new Dictionary<(string Number, string Type), MassachusettsDolRow>(
            new StringTupleComparer());
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(headers))
                throw new InvalidDataException($"Massachusetts {fileName} header changed.");
            long rowNumber = 1;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                rowNumber++;
                if (fields.Length != headers.Length || rowNumber > 1_000_000)
                    throw new InvalidDataException($"Massachusetts {fileName} row {rowNumber} has invalid columns.");
                var number = Required(fields[0], 40, "license number", rowNumber);
                var type = Required(fields[2], 120, "license type", rowNumber);
                var status = Required(fields[3], 40, "status", rowNumber);
                var sourceRowText = Required(fields[7], 20, "source row", rowNumber);
                if (!int.TryParse(sourceRowText, NumberStyles.None, CultureInfo.InvariantCulture, out var sourceRow)
                    || sourceRow <= 0)
                    throw new InvalidDataException($"Massachusetts source row is invalid at row {rowNumber}.");
                var row = new MassachusettsDolRow(rowNumber, number.ToUpperInvariant(),
                    Required(fields[1], 160, "published name", rowNumber), type, status,
                    Date(fields[4], "original issue date", rowNumber),
                    Date(fields[5], "expiration", rowNumber),
                    Required(fields[6], 500, "source file", rowNumber), sourceRow,
                    isHold ? Required(fields[8], 500, "review reason", rowNumber) : null, fields);
                if (!isHold && !identities.TryAdd((row.LicenseNumber, row.SourceLicenseType), row))
                    throw new InvalidDataException(
                        $"Duplicate accepted Massachusetts credential {row.LicenseNumber} at row {rowNumber}.");
                records.Add(row);
                if ((rowNumber - 1) % 10_000 == 0) progress?.Invoke(rowNumber - 1);
            }
            progress?.Invoke(rowNumber - 1);
        }
        catch (MalformedLineException ex)
        {
            throw new InvalidDataException($"Malformed Massachusetts {fileName} CSV.", ex);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"Massachusetts {fileName} must be valid UTF-8.", ex);
        }
        if (records.Count == 0) throw new InvalidDataException($"Massachusetts {fileName} is empty.");
        return records;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing Massachusetts acquisition manifest.");
        if (entries.Count != Definitions.Count)
            throw new InvalidDataException("Massachusetts archive requires accepted and held-row CSV files.");
        var ordered = new List<FloridaBulkManifestEntry>();
        foreach (var definition in Definitions)
        {
            var matches = entries.Where(entry => entry.File == definition.RelativePath).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"Massachusetts archive requires one {definition.Name}.");
            var entry = matches[0];
            if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
                || entry.Columns is null || entry.Columns.Count != 1
                || !entry.Columns.TryGetValue(definition.Columns.ToString(CultureInfo.InvariantCulture), out var rows)
                || rows != entry.Rows)
                throw new InvalidDataException($"Invalid Massachusetts metadata for {definition.Name}.");
            var path = FloridaBulkImportService.ArchiveFile(root, definition.RelativePath);
            await using var file = File.OpenRead(path);
            if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
                .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Massachusetts hash or size mismatch for {definition.Name}.");
            if (CheckFile(path, definition.Name, ct, count => progress?.Invoke(definition.Name, count, entry.Bytes))
                != entry.Rows)
                throw new InvalidDataException($"Massachusetts row count differs for {definition.Name}.");
            ordered.Add(entry);
        }
        return ordered;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var accepted = ReadRows(FloridaBulkImportService.ArchiveFile(root, CandidatesFile), CandidatesFile, ct);
        var held = ReadRows(FloridaBulkImportService.ArchiveFile(root, HoldsFile), HoldsFile, ct);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion
            + string.Concat(entries.Select(entry => entry.Sha256.ToUpperInvariant()))));
        var id = new Guid(digest.AsSpan(0, 16));
        var evidence = accepted.Concat(held).ToList();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != accepted.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != 0
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != evidence.Count)
                throw new InvalidDataException("Existing Massachusetts snapshot conflicts with the validated archive.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(evidence.Count);
            return id;
        }

        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Massachusetts DOL partitioned individual captures; business credentials remain separate",
                SourcePage, ParserVersion, new DateTime(2026, 11, 11, 0, 0, 0, DateTimeKind.Utc),
                DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);

        long stagedRows = 0;
        foreach (var group in evidence.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus",
                    "SourceRecordJson"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, row.SourceRowNumber + (row.ReviewReason is null ? 0 : 1_000_000),
                    row.LicenseNumber, row.SourceLicenseType, row.SourceStatus,
                    JsonSerializer.Serialize(new
                    {
                        source_file = row.ReviewReason is null ? CandidatesFile : HoldsFile,
                        row = row.SourceRowNumber, original_source_file = row.SourceFile,
                        original_source_row = row.SourceRow, review_reason = row.ReviewReason,
                        fields = (row.ReviewReason is null ? CandidateHeaders : HoldHeaders)
                            .Zip(row.Fields).ToDictionary(pair => pair.First, pair => pair.Second)
                    })
                }).ToList(), ct);
            stagedRows += group.Length;
            staged?.Invoke(stagedRows);
        }
        foreach (var group in accepted.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "LicenseIssuedDate", "OriginalLicenseDate",
                    "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, State, row.LicenseNumber, row.PublishedName, NormalizeType(row.SourceLicenseType),
                    row.SourceLicenseType, NormalizeLevel(row.SourceLicenseType), row.SourceStatus,
                    row.OriginalIssueDate, row.OriginalIssueDate, row.Expiration,
                    IsRestricted(row.SourceStatus), false, false
                }).ToList(), ct);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string NormalizeType(string sourceType) =>
        sourceType switch
        {
            "Real Estate Salesperson" or "Real Estate Salesperson Reciprocal" => "Salesperson",
            "Real Estate Broker" or "Real Estate Broker Reciprocal" => "Broker",
            "Real Estate Attorney Broker" => "Attorney Broker",
            "Real Estate School Instructor" => "School Instructor",
            _ => throw new InvalidDataException($"Unexpected Massachusetts license type '{sourceType}'.")
        };

    private static string NormalizeLevel(string sourceType) =>
        sourceType.EndsWith("Reciprocal", StringComparison.Ordinal) ? "Reciprocal"
            : NormalizeType(sourceType);

    private static bool IsRestricted(string status) =>
        status is "Revoked" or "Suspended" or "Surrendered by Discipline";

    private static string Required(string value, int limit, string field, long row)
    {
        var result = value.Trim();
        return result.Length is > 0 && result.Length <= limit ? result
            : throw new InvalidDataException($"Invalid Massachusetts {field} at row {row}.");
    }

    private static DateOnly? Date(string value, string field, long row)
    {
        var text = value.Trim();
        if (text.Length == 0) return null;
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var date)
            ? date
            : throw new InvalidDataException($"Invalid Massachusetts {field} at row {row}.");
    }

    private sealed class StringTupleComparer : IEqualityComparer<(string Number, string Type)>
    {
        public bool Equals((string Number, string Type) x, (string Number, string Type) y) =>
            x.Number.Equals(y.Number, StringComparison.OrdinalIgnoreCase)
            && x.Type.Equals(y.Type, StringComparison.Ordinal);
        public int GetHashCode((string Number, string Type) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Number), obj.Type);
    }
}
