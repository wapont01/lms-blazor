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

public sealed record PuertoRicoPcsIndividual(
    long SourceRowNumber, string LicenseNumber, string FullName, string FirstName, string MiddleName,
    string LastName, string SecondLastName, string LicenseType, string SourceLicenseType,
    string LicenseStatus, string OriginalStatus, DateOnly IssueDate, DateOnly ExpirationDate,
    string City, string Board, string DataSource, string[] Fields);

public sealed record PuertoRicoPcsEntity(
    long SourceRowNumber, string LicenseNumber, string EntityName, string SourceLicenseType,
    string LicenseStatus, string OriginalStatus, DateOnly IssueDate, DateOnly ExpirationDate,
    string? City, string Board, string DataSource, string[] Fields);

public sealed class PuertoRicoPcsBulkImportService(ApplicationDbContext db)
{
    public const string State = "Puerto Rico";
    public const string ParserVersion = "puerto-rico-pcs-complete-capture-v1";
    public const string SourcePage = "https://pr.pcshq.com/lookup/es/";
    public const string IndividualsFile = "Puerto_Rico_Full_Captured_Licensees_20261012.csv";
    public const string EntitiesFile = "Puerto_Rico_Full_Captured_Business_Entities_20261012.csv";

    public static readonly string[] IndividualHeaders =
    [
        "Jurisdiction", "LicenseNumber", "FullName", "FirstName", "MiddleName", "LastName",
        "SecondLastName", "LicenseType", "LicenseStatus", "OriginalStatus", "IssueDate",
        "ExpirationDate", "City", "State", "Board", "DataSource"
    ];
    public static readonly string[] EntityHeaders =
    [
        "Jurisdiction", "LicenseNumber", "EntityName", "LicenseType", "LicenseStatus",
        "OriginalStatus", "IssueDate", "ExpirationDate", "City", "State", "Board", "DataSource"
    ];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(IndividualsFile, IndividualsFile, IndividualHeaders.Length) { SourceUrl = SourcePage },
        new(EntitiesFile, EntitiesFile, EntityHeaders.Length) { SourceUrl = SourcePage }
    ];

    public static long CheckFile(string path, string fileName, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        if (fileName == IndividualsFile) return ReadIndividuals(path, ct, progress).Count;
        if (fileName == EntitiesFile) return ReadEntities(path, ct, progress).Count;
        throw new InvalidDataException("Unknown Puerto Rico PCS source file.");
    }

    public static List<PuertoRicoPcsIndividual> ReadIndividuals(string path,
        CancellationToken ct = default, Action<long>? progress = null)
    {
        var records = new List<PuertoRicoPcsIndividual>();
        ReadRows(path, IndividualHeaders, "individual", ct, progress, (fields, row) =>
        {
            Common(fields, row, "individual");
            var number = Required(fields[1], 40, "license number", row);
            if (!(number.StartsWith("C-", StringComparison.OrdinalIgnoreCase)
                || number.StartsWith("V-", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Puerto Rico individual license identity is invalid at row {row}.");
            var sourceType = Required(fields[7], 120, "license type", row);
            var normalized = sourceType switch
            {
                "Real Estate Broker (Corredor)" => "Broker",
                "Real Estate Salesperson (Vendedor)" => "Salesperson",
                _ => throw new InvalidDataException($"Unexpected Puerto Rico individual license type at row {row}.")
            };
            records.Add(new(row, number.ToUpperInvariant(), Required(fields[2], 160, "full name", row),
                fields[3].Trim(), fields[4].Trim(), fields[5].Trim(), fields[6].Trim(), normalized, sourceType,
                Required(fields[8], 40, "license status", row), Required(fields[9], 40, "original status", row),
                Date(fields[10], "issue date", row), Date(fields[11], "expiration date", row),
                Required(fields[12], 80, "city", row), Required(fields[14], 200, "board", row),
                Required(fields[15], 500, "data source", row), fields));
        });
        if (records.Count == 0) throw new InvalidDataException("Puerto Rico individual capture is empty.");
        return records;
    }

    public static List<PuertoRicoPcsIndividual> DistinctIndividuals(
        IEnumerable<PuertoRicoPcsIndividual> records) =>
        records.GroupBy(record => record.LicenseNumber, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                if (group.Skip(1).Any(record => !record.FullName.Equals(first.FullName, StringComparison.OrdinalIgnoreCase)
                    || record.SourceLicenseType != first.SourceLicenseType))
                    throw new InvalidDataException(
                        $"Puerto Rico individual credential {first.LicenseNumber} has conflicting identity.");
                return group.OrderByDescending(record =>
                        record.LicenseStatus.Equals("Active", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(record => record.ExpirationDate)
                    .ThenByDescending(record => record.IssueDate)
                    .ThenBy(record => record.SourceRowNumber)
                    .First();
            })
            .OrderBy(record => record.SourceRowNumber)
            .ToList();

    public static List<PuertoRicoPcsEntity> ReadEntities(string path,
        CancellationToken ct = default, Action<long>? progress = null)
    {
        var records = new List<PuertoRicoPcsEntity>();
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReadRows(path, EntityHeaders, "entity", ct, progress, (fields, row) =>
        {
            Common(fields, row, "entity");
            var number = Required(fields[1], 40, "license number", row);
            if (!identities.Add(number) || !(number.All(char.IsAsciiDigit)
                || number.StartsWith("E-", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Puerto Rico entity license identity is invalid at row {row}.");
            var sourceType = Required(fields[3], 120, "license type", row);
            if (sourceType != "Real Estate Brokerage Entity (Empresa)")
                throw new InvalidDataException($"Unexpected Puerto Rico entity license type at row {row}.");
            records.Add(new(row, number.ToUpperInvariant(), Required(fields[2], 200, "entity name", row),
                sourceType, Required(fields[4], 40, "license status", row),
                Required(fields[5], 40, "original status", row), Date(fields[6], "issue date", row),
                Date(fields[7], "expiration date", row), Optional(fields[8], 80, "city", row),
                Required(fields[10], 200, "board", row), Required(fields[11], 500, "data source", row), fields));
        });
        if (records.Count == 0) throw new InvalidDataException("Puerto Rico entity capture is empty.");
        return records;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing Puerto Rico acquisition manifest.");
        if (entries.Count != Definitions.Count)
            throw new InvalidDataException("Puerto Rico archive requires both complete individual and entity CSV files.");
        var ordered = new List<FloridaBulkManifestEntry>();
        foreach (var definition in Definitions)
        {
            var matches = entries.Where(entry => entry.File == definition.RelativePath).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"Puerto Rico archive requires one {definition.Name}.");
            var entry = matches[0];
            if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0
                || entry.VerifiedAtUtc == default || entry.Columns is null || entry.Columns.Count != 1
                || !entry.Columns.TryGetValue(definition.Columns.ToString(CultureInfo.InvariantCulture), out var rows)
                || rows != entry.Rows)
                throw new InvalidDataException($"Invalid Puerto Rico acquisition metadata for {definition.Name}.");
            var path = FloridaBulkImportService.ArchiveFile(root, definition.RelativePath);
            await using var file = File.OpenRead(path);
            if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
                .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Puerto Rico archive hash or size mismatch for {definition.Name}.");
            if (CheckFile(path, definition.Name, ct, rowCount => progress?.Invoke(definition.Name, rowCount, entry.Bytes))
                != entry.Rows)
                throw new InvalidDataException($"Puerto Rico row count differs from its manifest for {definition.Name}.");
            ordered.Add(entry);
        }
        return ordered;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var individualObservations = ReadIndividuals(
            FloridaBulkImportService.ArchiveFile(root, IndividualsFile), ct);
        var people = DistinctIndividuals(individualObservations);
        var entities = ReadEntities(FloridaBulkImportService.ArchiveFile(root, EntitiesFile), ct);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion
            + string.Concat(entries.Select(entry => entry.Sha256.ToUpperInvariant()))));
        var id = new Guid(digest.AsSpan(0, 16));

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != entities.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct)
                    != individualObservations.Count + entities.Count)
                throw new InvalidDataException("Existing Puerto Rico snapshot conflicts with the validated archive.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct, alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(individualObservations.Count + entities.Count);
            return id;
        }

        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        var importedAt = DateTime.UtcNow;
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Puerto Rico PCS captured real-estate individuals and business entities (all published statuses)",
                SourcePage, ParserVersion, new DateTime(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc),
                importedAt, RegulatorySnapshotStatuses.PendingReview]], ct);

        long stagedRows = 0;
        foreach (var group in individualObservations.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                group.Select(person => new object?[]
                {
                    Guid.NewGuid(), id, person.SourceRowNumber, person.LicenseNumber, person.SourceLicenseType,
                    person.LicenseStatus, JsonSerializer.Serialize(new
                    {
                        source_file = IndividualsFile, source_row = person.SourceRowNumber,
                        fields = IndividualHeaders.Zip(person.Fields).ToDictionary(pair => pair.First, pair => pair.Second)
                    })
                }).ToList(), ct);
            stagedRows += group.Length;
            staged?.Invoke(stagedRows);
        }
        foreach (var group in people.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "LicenseIssuedDate", "OriginalLicenseDate",
                    "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(person => new object?[]
                {
                    Guid.NewGuid(), id, State, person.LicenseNumber, person.FullName, person.LicenseType,
                    person.SourceLicenseType, person.LicenseType, person.LicenseStatus, person.IssueDate,
                    person.IssueDate, person.ExpirationDate, false, false, false
                }).ToList(), ct);
        }
        foreach (var group in entities.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                group.Select(entity => new object?[]
                {
                    Guid.NewGuid(), id, personRowOffset + entity.SourceRowNumber, entity.LicenseNumber,
                    entity.SourceLicenseType, entity.LicenseStatus, JsonSerializer.Serialize(new
                    {
                        source_file = EntitiesFile, source_row = entity.SourceRowNumber,
                        fields = EntityHeaders.Zip(entity.Fields).ToDictionary(pair => pair.First, pair => pair.Second)
                    })
                }).ToList(), ct);
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "Address", "Industry"],
                group.Select(entity => new object?[]
                {
                    Guid.NewGuid(), id, State, entity.LicenseNumber, entity.EntityName, entity.LicenseStatus,
                    entity.IssueDate, entity.ExpirationDate,
                    string.Join(", ", new[] { entity.City, "PR" }.Where(value => !string.IsNullOrWhiteSpace(value))),
                    RegulatoryIndustries.RealEstate
                }).ToList(), ct);
            stagedRows += group.Length;
            staged?.Invoke(stagedRows);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        staged?.Invoke(stagedRows);
        return id;
    }

    private const long personRowOffset = 1_000_000;

    private static void Common(string[] fields, long row, string kind)
    {
        if (fields[0].Trim() != "PR" || fields[^3].Trim() != "PR")
            throw new InvalidDataException($"Puerto Rico {kind} jurisdiction is invalid at row {row}.");
    }

    private static void ReadRows(string path, string[] headers, string label, CancellationToken ct,
        Action<long>? progress, Action<string[], long> accept)
    {
        using var parser = new TextFieldParser(path, new UTF8Encoding(false, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(headers))
                throw new InvalidDataException($"Puerto Rico {label} CSV header changed.");
            long row = 1;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                row++;
                if (row > 1_000_000 || fields.Length != headers.Length)
                    throw new InvalidDataException($"Puerto Rico {label} row {row} has invalid columns.");
                accept(fields, row);
                if ((row - 1) % 10_000 == 0) progress?.Invoke(row - 1);
            }
            progress?.Invoke(row - 1);
        }
        catch (MalformedLineException ex)
        {
            throw new InvalidDataException($"Malformed Puerto Rico {label} CSV.", ex);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"Puerto Rico {label} CSV must be valid UTF-8.", ex);
        }
    }

    private static string Required(string value, int limit, string field, long row)
    {
        var result = value.Trim();
        return result.Length is > 0 && result.Length <= limit ? result
            : throw new InvalidDataException($"Invalid Puerto Rico {field} at row {row}.");
    }

    private static string? Optional(string value, int limit, string field, long row)
    {
        var result = value.Trim();
        if (result.Length > limit) throw new InvalidDataException($"Invalid Puerto Rico {field} at row {row}.");
        return result.Length == 0 ? null : result;
    }

    private static DateOnly Date(string value, string field, long row) =>
        DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var date)
            ? date
            : throw new InvalidDataException($"Invalid Puerto Rico {field} at row {row}.");
}
