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

public sealed record IndianaPlaRow(
    long SourceRowNumber, string LicenseNumber, string PublishedName, string SourceLicenseType,
    string SourceStatus, DateOnly? OriginalIssueDate, DateOnly? Expiration, string SourceFile,
    int SourceRow, string SourceId, string? HoldReason, string[] Fields);

public sealed class IndianaPlaBulkImportService(ApplicationDbContext db)
{
    public const string State = "Indiana";
    public const string ParserVersion = "indiana-pla-partitioned-review-v1";
    public const string SourcePage = "https://mylicense.in.gov/EVerification/Search.aspx";
    public const string CandidatesFile = "indiana-candidates.csv";
    public const string HoldsFile = "indiana-holds.csv";
    public static readonly string[] CandidateHeaders =
    [
        "LicenseNumber", "PublishedName", "SourceLicenseType", "SourceStatus",
        "OriginalIssueDate", "Expiration", "SourceFile", "SourceRow", "SourceId"
    ];
    public static readonly string[] HoldHeaders = [.. CandidateHeaders, "HoldReason"];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(CandidatesFile, CandidatesFile, CandidateHeaders.Length) { SourceUrl = SourcePage },
        new(HoldsFile, HoldsFile, HoldHeaders.Length) { SourceUrl = SourcePage }
    ];

    public static long CheckFile(string path, string fileName, CancellationToken ct = default,
        Action<long>? progress = null) => ReadRows(path, fileName, ct, progress).Count;

    public static List<IndianaPlaRow> ReadRows(string path, string fileName,
        CancellationToken ct = default, Action<long>? progress = null)
    {
        var held = fileName == HoldsFile;
        var headers = held ? HoldHeaders : fileName == CandidatesFile ? CandidateHeaders
            : throw new InvalidDataException("Unknown Indiana PLA source file.");
        var records = new List<IndianaPlaRow>();
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(headers))
                throw new InvalidDataException($"Indiana {fileName} header changed.");
            long rowNumber = 1;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                rowNumber++;
                if (fields.Length != headers.Length || rowNumber > 1_000_000)
                    throw new InvalidDataException($"Indiana {fileName} row {rowNumber} has invalid columns.");
                var number = Required(fields[0], 40, "license number", rowNumber);
                var type = Required(fields[2], 120, "license type", rowNumber);
                if (type is not ("Real Estate Broker" or "Real Estate Instructor Permit"))
                    throw new InvalidDataException($"Unexpected Indiana license type '{type}' at row {rowNumber}.");
                if (!int.TryParse(fields[7].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var sourceRow)
                    || sourceRow <= 0)
                    throw new InvalidDataException($"Indiana source row is invalid at row {rowNumber}.");
                var row = new IndianaPlaRow(rowNumber, number.ToUpperInvariant(),
                    Required(fields[1], 160, "published name", rowNumber), type,
                    Required(fields[3], 40, "status", rowNumber),
                    Date(fields[4], "original issue date", rowNumber),
                    Date(fields[5], "expiration", rowNumber),
                    Required(fields[6], 500, "source file", rowNumber), sourceRow,
                    Required(fields[8], 80, "source id", rowNumber),
                    held ? Required(fields[9], 500, "hold reason", rowNumber) : null, fields);
                if (!held && !identities.Add(row.LicenseNumber))
                    throw new InvalidDataException($"Duplicate accepted Indiana credential {row.LicenseNumber}.");
                records.Add(row);
                if ((rowNumber - 1) % 5_000 == 0) progress?.Invoke(rowNumber - 1);
            }
            progress?.Invoke(rowNumber - 1);
        }
        catch (MalformedLineException ex) { throw new InvalidDataException($"Malformed Indiana {fileName} CSV.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"Indiana {fileName} must be UTF-8.", ex); }
        if (records.Count == 0) throw new InvalidDataException($"Indiana {fileName} is empty.");
        return records;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing Indiana acquisition manifest.");
        if (entries.Count != Definitions.Count)
            throw new InvalidDataException("Indiana archive requires accepted and held-row CSV files.");
        var ordered = new List<FloridaBulkManifestEntry>();
        foreach (var definition in Definitions)
        {
            var matches = entries.Where(entry => entry.File == definition.RelativePath).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"Indiana archive requires one {definition.Name}.");
            var entry = matches[0];
            if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
                || entry.Columns is null || entry.Columns.Count != 1
                || !entry.Columns.TryGetValue(definition.Columns.ToString(CultureInfo.InvariantCulture), out var rows)
                || rows != entry.Rows)
                throw new InvalidDataException($"Invalid Indiana metadata for {definition.Name}.");
            var path = FloridaBulkImportService.ArchiveFile(root, definition.RelativePath);
            await using var file = File.OpenRead(path);
            if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
                .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Indiana hash or size mismatch for {definition.Name}.");
            if (CheckFile(path, definition.Name, ct, count => progress?.Invoke(definition.Name, count, entry.Bytes))
                != entry.Rows)
                throw new InvalidDataException($"Indiana row count differs for {definition.Name}.");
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
        var evidence = accepted.Concat(held).ToList();
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion
            + string.Concat(entries.Select(entry => entry.Sha256.ToUpperInvariant())))).AsSpan(0, 16));

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != accepted.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != evidence.Count
                || await db.RegulatoryFirms.AnyAsync(row => row.SnapshotId == id, ct))
                throw new InvalidDataException("Existing Indiana snapshot conflicts with the validated archive.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(evidence.Count);
            return id;
        }

        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Indiana PLA Active Broker and Instructor captures; other types and statuses unresolved",
                SourcePage, ParserVersion, new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc),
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
                    Guid.NewGuid(), id, row.SourceRowNumber + (row.HoldReason is null ? 0 : 1_000_000),
                    row.LicenseNumber, row.SourceLicenseType, row.SourceStatus,
                    JsonSerializer.Serialize(new
                    {
                        source_file = row.HoldReason is null ? CandidatesFile : HoldsFile,
                        row = row.SourceRowNumber, original_source_file = row.SourceFile,
                        original_source_row = row.SourceRow, source_id = row.SourceId,
                        hold_reason = row.HoldReason,
                        fields = (row.HoldReason is null ? CandidateHeaders : HoldHeaders)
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
                    row.SourceLicenseType, NormalizeType(row.SourceLicenseType), row.SourceStatus,
                    row.OriginalIssueDate, row.OriginalIssueDate, row.Expiration, false, false, false
                }).ToList(), ct);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string NormalizeType(string sourceType) =>
        sourceType == "Real Estate Broker" ? "Broker"
            : sourceType == "Real Estate Instructor Permit" ? "Instructor"
            : throw new InvalidDataException($"Unexpected Indiana license type '{sourceType}'.");

    private static string Required(string value, int limit, string field, long row)
    {
        var result = value.Trim();
        return result.Length is > 0 && result.Length <= limit ? result
            : throw new InvalidDataException($"Invalid Indiana {field} at row {row}.");
    }

    private static DateOnly? Date(string value, string field, long row)
    {
        var text = value.Trim();
        if (text.Length == 0) return null;
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var date)
            ? date : throw new InvalidDataException($"Invalid Indiana {field} at row {row}.");
    }
}
