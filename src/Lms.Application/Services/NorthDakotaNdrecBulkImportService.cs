using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed class NorthDakotaNdrecBulkImportService(ApplicationDbContext db)
{
    public const string State = "North Dakota";
    public const string SourcePage = "https://services.realestatend.org/directory/";
    public const string FileName = "north-dakota-ndrec-roster.json";
    public const string ParserVersion = "north-dakota-ndrec-directory-v1";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
    [
        new(FileName, FileName, 13) { SourceUrl = SourcePage }
    ];

    public static long CheckFile(string path) => ReadCapture(path).Records.Count;

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken cancellationToken = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest,
            cancellationToken: cancellationToken) ?? throw new InvalidDataException("Missing North Dakota manifest.");
        if (entries.Count != 1)
            throw new InvalidDataException("North Dakota requires exactly one complete directory capture.");
        var entry = entries[0];
        if (entry.File != FileName || entry.SourceUrl != SourcePage || entry.Rows <= 0 || entry.Bytes <= 0
            || entry.VerifiedAtUtc == default || entry.Columns is null || entry.Columns.Count != 1
            || !entry.Columns.TryGetValue("13", out var count) || count != entry.Rows)
            throw new InvalidDataException("Invalid North Dakota directory manifest metadata.");
        var path = FloridaBulkImportService.ArchiveFile(root, FileName);
        await using (var file = File.OpenRead(path))
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
            if (file.Length != entry.Bytes || !hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("North Dakota directory hash or size mismatch.");
        }
        var rows = CheckFile(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (rows != entry.Rows)
            throw new InvalidDataException("North Dakota directory row count does not match the manifest.");
        progress?.Invoke(FileName, rows, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken cancellationToken = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, cancellationToken, progress);
        var path = FloridaBulkImportService.ArchiveFile(root, FileName);
        await using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        var snapshotId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + ":" + hash)).AsSpan(0, 16));
        var capture = ReadCapture(path);
        var licensees = new Dictionary<(string Number, string Type), RegulatoryLicensee>();
        var firms = new Dictionary<string, RegulatoryFirm>(StringComparer.Ordinal);
        var affiliations = new Dictionary<(Guid Licensee, Guid Firm), RegulatoryFirmLicenseeAffiliation>();
        var sourceRecords = new List<RegulatorySourceRecord>();
        foreach (var record in capture.Records)
        {
            var key = (record.LicenseNumber, record.LicenseType);
            if (!licensees.TryGetValue(key, out var licensee))
            {
                licensee = new RegulatoryLicensee
                {
                    SnapshotId = snapshotId, State = State, LicenseNumber = record.LicenseNumber,
                    Name = record.Name, LicenseType = record.LicenseType, SourceLicenseType = record.LicenseType,
                    LicenseLevel = record.LicenseType == "Salesperson" ? "Salesperson" : "Broker",
                    LicenseStatus = record.Status, LicenseIssuedDate = ParseDate(record.IssuedDate),
                    LicenseRenewalDate = ParseDate(record.ExpirationDate)
                };
                licensees.Add(key, licensee);
            }
            if (record.FirmNumber.Length > 0)
            {
                if (!firms.TryGetValue(record.FirmNumber, out var firm))
                {
                    // A directory firm number establishes identity, not firm status or a principal office.
                    firm = new RegulatoryFirm
                    {
                        SnapshotId = snapshotId, State = State, LicenseNumber = record.FirmNumber,
                        LegalName = record.Company
                    };
                    firms.Add(record.FirmNumber, firm);
                }
                affiliations.TryAdd((licensee.Id, firm.Id), new RegulatoryFirmLicenseeAffiliation
                {
                    SnapshotId = snapshotId, FirmId = firm.Id, LicenseeId = licensee.Id
                });
            }
            sourceRecords.Add(new RegulatorySourceRecord
            {
                SnapshotId = snapshotId, SourceRowNumber = record.Index + 1,
                LicenseNumber = record.LicenseNumber, LicenseType = record.LicenseType,
                LicenseStatus = record.Status, SourceRecordJson = JsonSerializer.Serialize(record)
            });
        }
        foreach (var group in affiliations.Values.GroupBy(record => record.LicenseeId))
        {
            if (group.Count() != 1) continue;
            var firm = firms.Values.Single(record => record.Id == group.Single().FirmId);
            var licensee = licensees.Values.Single(record => record.Id == group.Key);
            licensee.RelatedLicenseNumber = firm.LicenseNumber;
            licensee.RelatedLicenseType = "Firm";
            licensee.RelatedLicenseName = firm.LegalName.Length <= 160 ? firm.LegalName : null;
        }
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == snapshotId, cancellationToken);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion || existing.SourceUrl != SourcePage
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == snapshotId, cancellationToken) != licensees.Count
                || await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == snapshotId, cancellationToken) != firms.Count
                || await db.RegulatoryFirmLicenseeAffiliations.CountAsync(r => r.SnapshotId == snapshotId, cancellationToken) != affiliations.Count
                || await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == snapshotId, cancellationToken) != sourceRecords.Count)
                throw new InvalidDataException("Existing North Dakota snapshot does not match the validated capture.");
            return snapshotId;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.RegulatoryDataSnapshots.Add(new RegulatoryDataSnapshot
        {
            Id = snapshotId, State = State, SourceName = $"NDREC directory ({sourceRecords.Count:N0} rows; {licensees.Count:N0} licenses)",
            SourceUrl = SourcePage, ParserVersion = ParserVersion, RetrievedAtUtc = capture.RetrievedAtUtc.UtcDateTime,
            Status = RegulatorySnapshotStatuses.Approved, ActivatedAtUtc = DateTime.UtcNow
        });
        db.RegulatoryLicensees.AddRange(licensees.Values);
        db.RegulatoryFirms.AddRange(firms.Values);
        db.RegulatoryFirmLicenseeAffiliations.AddRange(affiliations.Values);
        db.RegulatorySourceRecords.AddRange(sourceRecords);
        await db.SaveChangesAsync(cancellationToken);
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, snapshotId, cancellationToken);
        staged?.Invoke(licensees.Count + firms.Count);
        return snapshotId;
    }

    private static NorthDakotaNdrecCapture ReadCapture(string path)
    {
        using var file = File.OpenRead(path);
        var capture = JsonSerializer.Deserialize<NorthDakotaNdrecCapture>(file, JsonOptions)
            ?? throw new InvalidDataException("Empty North Dakota directory capture.");
        if (capture.Source != SourcePage || capture.RetrievedAtUtc == default
            || capture.SearchLastName != "%%" || capture.SearchAddressState != "" || capture.PageSize != 20
            || capture.RecordsTotal <= 0 || capture.Records is null || capture.Records.Count != capture.RecordsTotal
            || capture.PageCount != (capture.RecordsTotal + 19L) / 20L)
            throw new InvalidDataException("North Dakota capture is incomplete or address-filtered.");
        var unique = new Dictionary<(string Number, string Type), NorthDakotaNdrecRecord>();
        for (var index = 0; index < capture.Records.Count; index++)
        {
            var record = capture.Records[index];
            if (record is null || record.Index != index || !Valid(record.Name, 160)
                || !Digits(record.LicenseNumber, 40)
                || record.LicenseType is not ("Salesperson" or "Broker" or "Broker Associate")
                || !Optional(record.Company, 200) || !Optional(record.FirmNumber, 40)
                || record.FirmNumber.Length > 0 && (!Digits(record.FirmNumber, 40) || record.Company.Length == 0)
                || !Optional(record.City, 160) || !Optional(record.AddressState, 2))
                throw new InvalidDataException($"Invalid North Dakota directory row {index + 1} or missing license detail.");
            ValidateDetail(record);
            var key = (record.LicenseNumber, record.LicenseType);
            if (unique.TryGetValue(key, out var prior)
                && (prior.Name != record.Name || prior.Status != record.Status
                    || prior.IssuedDate != record.IssuedDate || prior.ExpirationDate != record.ExpirationDate))
                throw new InvalidDataException($"Conflicting North Dakota license details for {record.LicenseNumber} ({record.LicenseType}).");
            unique.TryAdd(key, record);
        }
        return capture;
    }

    public static void ValidateDetail(NorthDakotaNdrecRecord record)
    {
        string? failure = null;
        if (!Valid(record.Status, 40)) failure = "license status was missing or invalid";
        else if (!Optional(record.Address, 500)) failure = "address was invalid";
        else if (record.Phone is not null && !Valid(record.Phone, 60)
            || record.Email is not null && !Valid(record.Email, 254)
            || record.Dba is not null && !Valid(record.Dba, 200))
            failure = "contact or DBA field was invalid";
        else if (record.IssuedDate is null || record.ExpirationDate is null)
            failure = "required dates were missing ("
                + string.Join(", ", new[] { record.IssuedDate is null ? "issued" : null,
                    record.ExpirationDate is null ? "expiration" : null }.OfType<string>()) + ")";
        else if (record.DetailSha256 is null || record.DetailSha256.Length != 64
            || record.DetailSha256.Any(c => !char.IsAsciiHexDigit(c)))
            failure = "response evidence hash was missing or invalid";
        if (failure is not null)
            throw new InvalidDataException(
                $"Invalid North Dakota license detail at row {record.Index + 1}: {failure}.");
        ParseDate(record.IssuedDate);
        ParseDate(record.ExpirationDate);
    }

    private static bool Valid(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value == value.Trim() && value.Length <= max;
    private static bool Optional(string? value, int max) =>
        value is not null && value == value.Trim() && value.Length <= max;
    private static bool Digits(string? value, int max) => Valid(value, max) && value!.All(char.IsAsciiDigit);
    private static DateOnly? ParseDate(string value)
    {
        if (value.Length == 0) return null;
        if (DateOnly.TryParseExact(value, ["MM/dd/yyyy", "M/d/yyyy", "MM/d/yyyy", "M/dd/yyyy"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        throw new InvalidDataException($"Invalid North Dakota directory date '{value}'.");
    }
}

public sealed record NorthDakotaNdrecCapture(string Source, DateTimeOffset RetrievedAtUtc, string SearchLastName,
    string SearchAddressState, int PageSize, int PageCount, int RecordsTotal, List<NorthDakotaNdrecRecord> Records);

public sealed record NorthDakotaNdrecRecord(int Index, string Name, string LicenseType, string LicenseNumber,
    string Company, string FirmNumber, string City, string AddressState, string Status, string IssuedDate,
    string ExpirationDate, string Address, string DetailSha256, string? Phone = null, string? Email = null,
    string? Dba = null);
