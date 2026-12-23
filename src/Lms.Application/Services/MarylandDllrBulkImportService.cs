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

public sealed record MarylandDllrRow(
    long SourceRowNumber, string Name, string? TradeName, string Address, string City, string State,
    string Zip, DateOnly Expiration, string Category, string RegistrationNumber,
    string? BranchOfficerManager, string? TeamLeader, string? PracticeRestriction,
    string LocationRegistrationNumber, string LocationSuffix, string? LocationTradeName,
    string? LocationAddress, string SourceStatusBasis, string SourceUrl, int SourcePage, string[] Fields);

public sealed class MarylandDllrBulkImportService(ApplicationDbContext db)
{
    public const string State = "Maryland";
    public const string ParserVersion = "maryland-dllr-baltimore-location-v1";
    public const string SourcePage = "https://www.dllr.state.md.us/cgi-bin/ElectronicLicensing/OP_search/OP_search.cgi?calling_app=RE::RE_name_lookup";
    public const string FileName = "Maryland_Baltimore_Location_Personal_Licensees_20261011.csv";
    public static readonly string[] Headers =
    [
        "Name", "TradeName", "Address", "City", "State", "Zip", "Expiration", "Category",
        "RegistrationNumber", "BranchOfficerManager", "TeamLeader", "PracticeRestriction",
        "LocationRegistrationNumber", "LocationSuffix", "LocationTradeName", "LocationAddress",
        "SourceStatusBasis", "SourceUrl", "SourcePage", "CaptureDate"
    ];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(FileName, FileName, Headers.Length) { SourceUrl = SourcePage }];

    public static List<MarylandDllrRow> ReadRows(string path, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        var rows = new List<MarylandDllrRow>();
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var parser = new TextFieldParser(path, new UTF8Encoding(true, true), true)
        {
            TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false
        };
        parser.SetDelimiters(",");
        try
        {
            if (parser.EndOfData || !parser.ReadFields()!.SequenceEqual(Headers))
                throw new InvalidDataException("Maryland Baltimore roster CSV header changed.");
            long rowNumber = 1;
            while (!parser.EndOfData)
            {
                ct.ThrowIfCancellationRequested();
                var fields = parser.ReadFields()!;
                rowNumber++;
                if (fields.Length != Headers.Length || rowNumber > 1_000_000)
                    throw new InvalidDataException($"Maryland row {rowNumber} has invalid columns.");
                if (fields[4].Trim() != "MD" || fields[3].Trim() is not ("BALTIMORE" or "BALTIMORE CITY")
                    || fields[19].Trim() != "2026-10-11")
                    throw new InvalidDataException($"Maryland source identity is invalid at row {rowNumber}.");
                var category = Required(fields[7], 40, "category", rowNumber);
                if (category is not ("SALESPERSON" or "ASSOCIATE BROKER" or "BROKER"))
                    throw new InvalidDataException($"Unexpected Maryland category at row {rowNumber}.");
                var number = Required(fields[8], 40, "registration number", rowNumber);
                if (!identities.Add(number))
                    throw new InvalidDataException($"Duplicate Maryland registration number {number}.");
                if (!int.TryParse(fields[18].Trim(), NumberStyles.None, CultureInfo.InvariantCulture,
                    out var sourcePage) || sourcePage <= 0)
                    throw new InvalidDataException($"Invalid Maryland source page at row {rowNumber}.");
                rows.Add(new(rowNumber, Required(fields[0], 160, "name", rowNumber),
                    Optional(fields[1], 200), Required(fields[2], 500, "address", rowNumber),
                    fields[3].Trim(), fields[4].Trim(), Required(fields[5], 20, "ZIP", rowNumber),
                    Date(fields[6], "expiration", rowNumber), category, number,
                    Optional(fields[9], 160), Optional(fields[10], 160), Optional(fields[11], 500),
                    Required(fields[12], 40, "location registration number", rowNumber),
                    Required(fields[13], 20, "location suffix", rowNumber), Optional(fields[14], 200),
                    Optional(fields[15], 500), Required(fields[16], 500, "status basis", rowNumber),
                    Required(fields[17], 1000, "source URL", rowNumber), sourcePage, fields));
                if ((rowNumber - 1) % 1_000 == 0) progress?.Invoke(rowNumber - 1);
            }
            progress?.Invoke(rowNumber - 1);
        }
        catch (MalformedLineException ex) { throw new InvalidDataException("Malformed Maryland roster CSV.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Maryland roster CSV must be UTF-8.", ex); }
        if (rows.Count == 0) throw new InvalidDataException("Maryland roster CSV is empty.");
        return rows;
    }

    public static long CheckFile(string path, CancellationToken ct = default, Action<long>? progress = null) =>
        ReadRows(path, ct, progress).Count;

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing Maryland acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != FileName)
            throw new InvalidDataException("Maryland archive requires the Baltimore personal-license CSV.");
        var entry = entries[0];
        if (entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
            || entry.Columns is null || entry.Columns.Count != 1
            || !entry.Columns.TryGetValue(Headers.Length.ToString(CultureInfo.InvariantCulture), out var rows)
            || rows != entry.Rows)
            throw new InvalidDataException("Invalid Maryland acquisition metadata.");
        var path = FloridaBulkImportService.ArchiveFile(root, FileName);
        await using var file = File.OpenRead(path);
        if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
            .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Maryland roster hash or size mismatch.");
        if (CheckFile(path, ct, count => progress?.Invoke(FileName, count, entry.Bytes)) != entry.Rows)
            throw new InvalidDataException("Maryland row count differs from its manifest.");
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var rows = ReadRows(FloridaBulkImportService.ArchiveFile(root, FileName), ct);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + entries[0].Sha256.ToUpperInvariant()))
            .AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != rows.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != rows.Count)
                throw new InvalidDataException("Existing Maryland snapshot conflicts with the validated archive.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(rows.Count);
            return id;
        }
        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Maryland DLLR Baltimore linked-location personal-license capture; one source error",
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
                    Guid.NewGuid(), id, row.SourceRowNumber, row.RegistrationNumber, row.Category, null,
                    JsonSerializer.Serialize(new
                    {
                        source_file = FileName, source_row = row.SourceRowNumber,
                        location_registration_number = row.LocationRegistrationNumber,
                        branch_officer_manager = row.BranchOfficerManager, team_leader = row.TeamLeader,
                        practice_restriction = row.PracticeRestriction,
                        fields = Headers.Zip(row.Fields).ToDictionary(item => item.First, item => item.Second)
                    })
                }).ToList(), ct);
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseRenewalDate", "RelatedLicenseNumber", "RelatedLicenseName",
                    "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(row => new object?[]
                {
                    Guid.NewGuid(), id, State, row.RegistrationNumber, row.Name, NormalizeType(row.Category),
                    row.Category, NormalizeType(row.Category), row.Expiration,
                    row.LocationRegistrationNumber, row.LocationTradeName ?? row.TradeName,
                    row.PracticeRestriction is not null, false, false
                }).ToList(), ct);
            stagedRows += group.Length;
            staged?.Invoke(stagedRows);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string NormalizeType(string category) =>
        category == "SALESPERSON" ? "Salesperson"
            : category == "ASSOCIATE BROKER" ? "Associate Broker"
            : category == "BROKER" ? "Broker"
            : throw new InvalidDataException($"Unexpected Maryland category '{category}'.");

    private static string Required(string value, int limit, string field, long row)
    {
        var result = value.Trim();
        return result.Length is > 0 && result.Length <= limit ? result
            : throw new InvalidDataException($"Invalid Maryland {field} at row {row}.");
    }
    private static string? Optional(string value, int limit)
    {
        var result = value.Trim();
        if (result is "Blank") return null;
        if (result.Length > limit) throw new InvalidDataException("Maryland field exceeds the model limit.");
        return result.Length == 0 ? null : result;
    }
    private static DateOnly Date(string value, string field, long row) =>
        DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var date) ? date : throw new InvalidDataException($"Invalid Maryland {field} at row {row}.");
}
