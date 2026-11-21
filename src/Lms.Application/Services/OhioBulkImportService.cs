using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lms.Application.Services;

public sealed record OhioBulkRecord(int Row, string SourceLicenseType, string LicenseNumber, string Name,
    string Status, DateOnly? OriginalLicenseDate, DateOnly? IssueDate, DateOnly? ExpirationDate, string? Address,
    string? EmployerCredential, string? EmployerName, string SourceRecordJson)
{
    public string Identity => SourceLicenseType + ":" + LicenseNumber.ToUpperInvariant();
    public bool IsIndividual => OhioBulkImportService.IndividualTypes.ContainsKey(SourceLicenseType);
    public bool IsFirm => OhioBulkImportService.FirmTypes.Contains(SourceLicenseType, StringComparer.Ordinal);
    public bool IsBranch => SourceLicenseType == "Real Estate Branch Office";
    public string LicenseType => OhioBulkImportService.IndividualTypes.GetValueOrDefault(SourceLicenseType, SourceLicenseType);
}

public sealed class OhioBulkImportService(ApplicationDbContext db)
{
    public const string State = "Ohio";
    public const string ParserVersion = "ohio-commerce-roster-v1";
    public const string SourcePage = "https://elicense3.com.ohio.gov/Lookup/GenerateRoster.aspx";
    public const string DownloadPage = "https://elicense3.com.ohio.gov/Lookup/DownloadRoster.aspx";
    public const string DownloadUrl = "https://elicense3.com.ohio.gov/Lookup/FileDownload.aspx";
    public const string FileName = "ohio-real-estate-roster.csv";
    public const string RosterName = "Real Estate and Profession Licensing";
    public const int RecordColumns = 27;
    public const long MaxFileBytes = 200L * 1024 * 1024;
    public static IReadOnlyDictionary<string, string> IndividualTypes { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Real Estate Salesperson"] = "Salesperson",
            ["Real Estate Associate Broker"] = "Associate Broker",
            ["Real Estate Broker"] = "Broker",
            ["Real Estate Principal Broker"] = "Principal Broker",
            ["Real Estate Management Level Salesperson"] = "Management Level Salesperson",
            ["Real Estate Management Level Broker"] = "Management Level Broker"
        };
    public static IReadOnlyList<string> FirmTypes { get; } =
        ["Real Estate Company", "Sole Proprietor"];
    public static IReadOnlyList<string> CredentialTypes { get; } =
        Array.AsReadOnly(IndividualTypes.Keys.Concat(FirmTypes).Append("Real Estate Branch Office").ToArray());
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(FileName, FileName, RecordColumns) { SourceUrl = SourcePage }];
    public static IReadOnlyList<string> Headers { get; } = Array.AsReadOnly(new[]
    {
        "Contact ID", "First Name", "Middle Name", "Last Name", "Suffix", "Company Name", "Credential",
        "Address1", "Address2", "City", "State", "Zip Code", "Email Address", "Date Last Activity",
        "Credential Type", "Status", "First Issuance Date", "Expiration Date", "CE Due Date",
        "License Issued Date", "Address", "Employer/Supervisor Credential", "Employer/Supervisor Name",
        "Employer/Supervisor Address", "Employer/Supervisor DBA", "Employer/Supervisor Status", ""
    });

    public static List<OhioBulkRecord> ReadRecords(string path, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        var records = new List<OhioBulkRecord>();
        ReadRows(path, ct, progress, records.Add);
        return records;
    }

    public static long CheckFile(string path, CancellationToken ct = default, Action<long>? progress = null) =>
        ReadRows(path, ct, progress, null);

    private static long ReadRows(string path, CancellationToken ct, Action<long>? progress,
        Action<OhioBulkRecord>? recordFound)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        var headers = ReadCsvRecord(reader) ?? throw new InvalidDataException("Ohio roster has no header.");
        if (!headers.SequenceEqual(Headers, StringComparer.Ordinal))
            throw new InvalidDataException("Ohio roster layout changed; expected the published 27-column schema.");

        var rowNumber = 1;
        var rows = 0L;
        var hasSalespersons = false;
        var hasCompanies = false;
        while (!reader.EndOfStream)
        {
            ct.ThrowIfCancellationRequested();
            var fields = ReadCsvRecord(reader) ?? throw new InvalidDataException("Empty Ohio roster row.");
            rowNumber++;
            if (fields.Length == RecordColumns + 1 && string.IsNullOrWhiteSpace(fields[^1]))
                fields = fields[..^1];
            if (fields.Length != RecordColumns)
                throw new InvalidDataException($"Invalid Ohio row shape at record {rowNumber}.");

            var record = ParseRecord(fields, rowNumber, recordFound is not null);
            hasSalespersons |= record.SourceLicenseType == "Real Estate Salesperson";
            hasCompanies |= record.SourceLicenseType == "Real Estate Company";
            recordFound?.Invoke(record);
            rows++;
            if (rows % 10_000 == 0) progress?.Invoke(rows);
        }
        if (rows == 0) throw new InvalidDataException("Ohio roster contains no records.");
        if (!hasSalespersons || !hasCompanies)
            throw new InvalidDataException("Ohio roster must include salespersons and real-estate companies.");
        return rows;
    }

    private static string[]? ReadCsvRecord(TextReader reader)
    {
        var line = reader.ReadLine();
        if (line is null) return null;
        var value = new StringBuilder(line);
        string[] fields;
        while (!TryParseCsvRecord(value.ToString(), out fields))
        {
            line = reader.ReadLine() ?? throw new InvalidDataException("Unterminated quoted Ohio CSV field.");
            value.Append('\n').Append(line);
        }
        return fields;
    }

    private static bool TryParseCsvRecord(string line, out string[] fields)
    {
        var result = new List<string>();
        var value = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var current = line[index];
            if (current == '"')
            {
                if (quoted)
                {
                    if (index + 1 < line.Length && line[index + 1] == '"')
                    {
                        value.Append('"');
                        index++;
                    }
                    else if (index + 1 == line.Length || line[index + 1] == ','
                             || line[index + 1] is '\r' or '\n')
                    {
                        quoted = false;
                    }
                    else
                    {
                        value.Append(current);
                    }
                }
                else if (value.Length == 0)
                {
                    quoted = true;
                }
                else
                {
                    value.Append(current);
                }
            }
            else if (current == ',' && !quoted)
            {
                result.Add(value.ToString());
                value.Clear();
            }
            else
            {
                value.Append(current);
            }
        }
        if (quoted)
        {
            fields = [];
            return false;
        }
        result.Add(value.ToString());
        fields = result.ToArray();
        return true;
    }

    private static OhioBulkRecord ParseRecord(string[] fields, int rowNumber, bool retainEvidence)
    {
        var sourceType = Required(fields[14], 80, "credential type", rowNumber);
        if (!CredentialTypes.Contains(sourceType, StringComparer.Ordinal))
            throw new InvalidDataException($"Unknown Ohio credential type at line {rowNumber}.");
        var number = Required(fields[6], 80, "credential", rowNumber);
        var isIndividual = IndividualTypes.ContainsKey(sourceType);
        var name = isIndividual
            ? string.Join(' ', new[] { fields[1], fields[2], fields[3], fields[4] }
                .Select(value => value.Trim()).Where(value => value.Length > 0))
            : Null(fields[5]) ?? string.Join(' ', new[] { fields[1], fields[2], fields[3], fields[4] }
                .Select(value => value.Trim()).Where(value => value.Length > 0));
        if (name.Length == 0) name = $"Name not published ({number})";
        name = Required(name, isIndividual ? 160 : 200, "name", rowNumber);
        var address = Null(fields[20]);
        if (address is null)
            address = Null(string.Join(", ", new[] { fields[7], fields[8], fields[9], fields[10], fields[11] }
                .Select(value => value.Trim()).Where(value => value.Length > 0)));
        if (address is { Length: > 500 })
            throw new InvalidDataException($"Ohio address exceeds the directory limit at line {rowNumber}.");
        var status = Required(fields[15], 60, "status", rowNumber);
        var employerCredential = Null(fields[21]);
        if (employerCredential is { Length: > 80 })
            throw new InvalidDataException($"Ohio employer credential exceeds the directory limit at line {rowNumber}.");
        var employerName = Null(fields[22]);
        if (employerName is { Length: > 200 })
            throw new InvalidDataException($"Ohio employer name exceeds the directory limit at line {rowNumber}.");
        var source = retainEvidence
            ? JsonSerializer.Serialize(Headers.Select((header, index) =>
                new KeyValuePair<string, string>(header.Length == 0 ? $"SourceColumn{index + 1}" : header, fields[index])
            ).ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal))
            : "";
        return new(rowNumber - 1, sourceType, number, name, status,
            Date(fields[16], rowNumber), Date(fields[19], rowNumber), Date(fields[17], rowNumber),
            address, employerCredential, employerName, source);
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Ohio roster manifest.");
        if (entries.Count != 1) throw new InvalidDataException("Ohio archive must contain exactly one statewide roster.");
        var entry = entries[0];
        if (entry.File != Definitions[0].RelativePath || entry.SourceUrl != SourcePage || entry.VerifiedAtUtc == default
            || entry.Rows <= 0 || entry.Bytes is <= 0 or > MaxFileBytes || entry.Columns is null
            || entry.Columns.Count != 1 || !entry.Columns.TryGetValue(RecordColumns.ToString(CultureInfo.InvariantCulture), out var count)
            || count != entry.Rows)
            throw new InvalidDataException("Invalid Ohio roster acquisition metadata.");
        var path = FloridaBulkImportService.ArchiveFile(root, entry.File);
        await using (var file = File.OpenRead(path))
            if (file.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
                    .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Ohio archive size/hash mismatch.");
        var rows = CheckFile(path, ct, value => progress?.Invoke(Definitions[0].Name, value, entry.Bytes));
        if (rows != entry.Rows) throw new InvalidDataException("Ohio archive row count mismatch.");
        progress?.Invoke(Definitions[0].Name, rows, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var records = ReadRecords(FloridaBulkImportService.ArchiveFile(root, entries[0].File), ct);
        var people = UniqueRecords(records.Where(record => record.IsIndividual).ToList());
        var firms = UniqueRecords(records.Where(record => record.IsFirm).ToList());
        var branches = UniqueRecords(records.Where(record => record.IsBranch).ToList());
        var firmsByCredential = firms.ToDictionary(record => CredentialKey(record.LicenseNumber), StringComparer.Ordinal);
        var personIds = people.ToDictionary(record => record.Identity, _ => Guid.NewGuid(), StringComparer.Ordinal);
        var firmIds = firms.ToDictionary(record => record.Identity, _ => Guid.NewGuid(), StringComparer.Ordinal);
        var locations = branches.Select(branch => (Branch: branch,
                Firm: branch.EmployerCredential is { } number ? firmsByCredential.GetValueOrDefault(CredentialKey(number)) : null))
            .ToList();
        var affiliations = people
            .Where(person => person.EmployerCredential is { } number && firmsByCredential.ContainsKey(CredentialKey(number)))
            .Select(person => (Person: person, Firm: firmsByCredential[CredentialKey(person.EmployerCredential!)]))
            .DistinctBy(edge => (edge.Person.Identity, edge.Firm.Identity))
            .ToList();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + entries[0].Sha256.ToUpperInvariant()));
        var id = new Guid(digest.AsSpan(0, 16));

        await RegulatoryLicenseeNameIndex.EnsureAsync(db, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != records.Count
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firms.Count
                || await db.RegulatoryFirmLocations.CountAsync(row => row.SnapshotId == id, ct) != locations.Count
                || await db.RegulatoryFirmLicenseeAffiliations.CountAsync(row => row.SnapshotId == id, ct) != affiliations.Count)
                throw new InvalidDataException("Existing Ohio snapshot coverage does not match the validated archive.");
            var current = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(snapshot => snapshot.State == State))
                .Select(snapshot => snapshot.Id).FirstOrDefaultAsync(ct);
            if (current != id) { existing.ActivatedAtUtc = DateTime.UtcNow; await db.SaveChangesAsync(ct); }
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct, alreadyCurrent: current == id);
            return id;
        }

        var connection = db.Database.GetDbConnection();
        var sqlTransaction = transaction.GetDbTransaction();
        var now = DateTime.UtcNow;
        await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status", "ReviewedAtUtc", "ActivatedAtUtc"],
            [[id, State, "Ohio Department of Commerce real-estate and profession licensing roster", SourcePage, ParserVersion,
                entries[0].VerifiedAtUtc.UtcDateTime, now, RegulatorySnapshotStatuses.Approved, now, now]], ct);

        long total = 0;
        foreach (var group in records.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                group.Select(record => new object?[] { Guid.NewGuid(), id, record.Row, record.LicenseNumber,
                    record.SourceLicenseType, record.Status, record.SourceRecordJson }).ToList(), ct);
            total += group.Length;
            staged?.Invoke(total);
        }
        foreach (var group in firms.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "LicenseStatus", "LicenseIssuedDate",
                    "LicenseRenewalDate", "Address", "Industry"],
                group.Select(record => new object?[] { firmIds[record.Identity], id, State, record.LicenseNumber,
                    record.Name, record.Status, record.IssueDate, record.ExpirationDate, record.Address,
                    RegulatoryIndustries.RealEstate }).ToList(), ct);
            total += group.Length;
            staged?.Invoke(total);
        }
        foreach (var group in locations.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirmLocations",
                ["Id", "SnapshotId", "FirmId", "State", "RegistrationNumber", "Name", "Address", "Kind", "MatchMethod"],
                group.Select(location => new object?[] { Guid.NewGuid(), id,
                    location.Firm is { } firm ? firmIds[firm.Identity] : null, State,
                    location.Branch.LicenseNumber, location.Branch.Name, location.Branch.Address,
                    "Licensed branch office", location.Firm is null ? null : "Official employer/supervisor credential" }).ToList(), ct);
            total += group.Length;
            staged?.Invoke(total);
        }
        foreach (var group in people.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "LicenseLevel",
                    "LicenseStatus", "OriginalLicenseDate", "LicenseIssuedDate", "LicenseRenewalDate",
                    "RelatedLicenseNumber", "RelatedLicenseType", "RelatedLicenseName",
                    "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                group.Select(record =>
                {
                    var related = record.EmployerCredential is { } number
                        ? firmsByCredential.GetValueOrDefault(CredentialKey(number)) : null;
                    return new object?[] { personIds[record.Identity], id, State, record.LicenseNumber, record.Name,
                        record.LicenseType, record.SourceLicenseType, record.Status, record.OriginalLicenseDate,
                        record.IssueDate, record.ExpirationDate, record.EmployerCredential,
                        related?.SourceLicenseType, record.EmployerName ?? related?.Name, false, false, false };
                }).ToList(), ct);
            total += group.Length;
            staged?.Invoke(total);
        }
        foreach (var group in affiliations.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sqlTransaction, "RegulatoryFirmLicenseeAffiliations",
                ["Id", "SnapshotId", "FirmId", "LicenseeId", "RelationshipEffectiveDate", "IsBrokerInCharge"],
                group.Select(edge => new object?[] { Guid.NewGuid(), id, firmIds[edge.Firm.Identity],
                    personIds[edge.Person.Identity], null, false }).ToList(), ct);
            total += group.Length;
            staged?.Invoke(total);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static List<OhioBulkRecord> UniqueRecords(List<OhioBulkRecord> records) =>
        records.GroupBy(record => CredentialKey(record.LicenseNumber), StringComparer.Ordinal)
            .Where(group => group.Select(DirectorySignature).Distinct(StringComparer.Ordinal).Count() == 1)
            .Select(group => group.First()).ToList();

    private static string DirectorySignature(OhioBulkRecord record) => string.Join('\u001f',
        record.SourceLicenseType, record.LicenseNumber, record.Name, record.Status,
        record.OriginalLicenseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
        record.IssueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
        record.ExpirationDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
        record.Address ?? "", record.EmployerCredential ?? "", record.EmployerName ?? "");

    private static string CredentialKey(string number) => number.Trim().ToUpperInvariant();

    private static string Required(string value, int maximum, string field, int row) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().Length > maximum
            ? throw new InvalidDataException($"Missing or overlength Ohio {field} at line {row}.")
            : value.Trim();

    private static string? Null(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateOnly? Date(string value, int row)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateOnly.TryParseExact(value.Trim(), ["M/d/yyyy", "MM/dd/yyyy", "yyyy-MM-dd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new InvalidDataException($"Invalid Ohio date at line {row}.");
    }
}
