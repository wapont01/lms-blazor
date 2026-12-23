using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed record PennsylvaniaPalsRow(
    int? IsFacility,
    long? PersonId,
    long? LicenseId,
    string? FullName,
    string? FirstName,
    string? MiddleName,
    string? LastName,
    string? NameSuffix,
    string? FacilityName,
    string LicenseNumber,
    string LicenceType,
    string Status,
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? State,
    string? County,
    string? Country,
    string? Zipcode,
    string? ProfessionType,
    string? BoardName,
    int? TotalRecords,
    JsonElement? Detail = null);

public sealed record PennsylvaniaPalsCapture(
    string State,
    string ParserVersion,
    string SourceUrl,
    string CheckedAtUtc,
    PennsylvaniaPalsRow[] Individuals,
    PennsylvaniaPalsRow[] Facilities,
    Dictionary<string, int> ReportedTotals,
    string[] Warnings);

public sealed class PennsylvaniaPalsBulkImportService(ApplicationDbContext db)
{
    public const string State = "Pennsylvania";
    public const string ParserVersion = "pennsylvania-pals-adaptive-v1";
    public const string SourceUrl = "https://www.pals.pa.gov/#!/page/search";
    public const string CaptureFileName = "pennsylvania-pals-capture.json";
    public const string IndividualsTotalKey = "Individuals";
    public const string FacilitiesTotalKey = "Facilities";
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourceUrl, Encoding = "utf-8 JSON" }];

    // Profile details make the full statewide capture larger than 512 MiB; it is streamed, never buffered whole.
    public const long MaxCaptureBytes = 1024L * 1024 * 1024;
    private const int SaveBatchSize = 250;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static PennsylvaniaPalsCapture ReadCapture(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > MaxCaptureBytes)
            throw new InvalidDataException("Pennsylvania capture JSON is empty or exceeds 1 GiB.");
        PennsylvaniaPalsCapture capture;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            capture = JsonSerializer.Deserialize<PennsylvaniaPalsCapture>(stream, JsonOptions)
                ?? throw new InvalidDataException("Pennsylvania capture JSON is empty.");
        Validate(capture, ct);
        return capture;
    }

    public static long CheckFile(string path, CancellationToken ct = default)
    {
        var capture = ReadCapture(path, ct);
        return capture.Individuals.Length + capture.Facilities.Length;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null) =>
        (await ValidateArchiveCoreAsync(root, ct, progress)).Entries;

    private static async Task<(IReadOnlyList<FloridaBulkManifestEntry> Entries, PennsylvaniaPalsCapture Capture)>
        ValidateArchiveCoreAsync(string root, CancellationToken ct, Action<string, long, long>? progress)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest,
            JsonOptions, ct) ?? throw new InvalidDataException("Missing Pennsylvania acquisition manifest.");
        var entry = entries.SingleOrDefault(item => item.File == CaptureFileName);
        if (entries.Count != 1 || entry is null || entry.SourceUrl != SourceUrl
            || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default)
            throw new InvalidDataException("Invalid Pennsylvania acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        await using (var stream = File.OpenRead(path))
        {
            if (stream.Length != entry.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(stream, ct))
                .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Pennsylvania archive hash/size mismatch.");
        }
        var capture = ReadCapture(path, ct);
        if (capture.Individuals.Length + capture.Facilities.Length != entry.Rows)
            throw new InvalidDataException("Pennsylvania archive row count differs from its manifest.");
        progress?.Invoke(CaptureFileName, entry.Rows, entry.Bytes);
        return (entries, capture);
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var (_, capture) = await ValidateArchiveCoreAsync(root, ct, progress);
        var totalRows = capture.Individuals.Length + capture.Facilities.Length;
        byte[] fingerprint;
        using (var hashing = new HashingWriteStream())
        {
            // Same bytes as SerializeToUtf8Bytes, so snapshot identities stay stable without a second buffer.
            JsonSerializer.Serialize(hashing, new { capture.Individuals, capture.Facilities }, JsonOptions);
            fingerprint = hashing.Finish();
        }
        var id = new Guid(fingerprint.AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != capture.Individuals.Length
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != capture.Facilities.Length
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != totalRows)
                throw new InvalidDataException("Existing Pennsylvania snapshot differs from the verified capture.");
            staged?.Invoke(totalRows);
            await transaction.CommitAsync(ct);
            return id;
        }

        var now = DateTime.UtcNow;
        var retrievedAt = DateTime.TryParse(capture.CheckedAtUtc, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal, out var parsedAt) ? parsedAt : now;
        db.RegulatoryDataSnapshots.Add(new RegulatoryDataSnapshot
        {
            Id = id,
            State = State,
            ParserVersion = ParserVersion,
            SourceName = "Pennsylvania PALS public individual and facility roster",
            SourceUrl = SourceUrl,
            RetrievedAtUtc = retrievedAt,
            ImportedAtUtc = now,
            Status = RegulatorySnapshotStatuses.PendingReview,
            ReviewedAtUtc = null,
            ActivatedAtUtc = null
        });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var licenseeByNumber = new Dictionary<string, RegulatoryLicensee>(StringComparer.OrdinalIgnoreCase);
        foreach (var individual in capture.Individuals)
        {
            licenseeByNumber[individual.LicenseNumber] = new RegulatoryLicensee
            {
                SnapshotId = id,
                State = State,
                LicenseNumber = individual.LicenseNumber,
                Name = DisplayName(individual),
                LicenseType = individual.LicenceType,
                SourceLicenseType = individual.LicenceType,
                LicenseStatus = MapStatus(individual.Status),
                LicenseIssuedDate = DetailDate(individual.Detail, "IssueDate"),
                LicenseRenewalDate = DetailDate(individual.Detail, "ExpiryDate")
            };
        }

        var firmByNumber = new Dictionary<string, RegulatoryFirm>(StringComparer.OrdinalIgnoreCase);
        foreach (var facility in capture.Facilities)
        {
            var address = JoinAddress(facility);
            firmByNumber[facility.LicenseNumber] = new RegulatoryFirm
            {
                SnapshotId = id,
                State = State,
                LicenseNumber = facility.LicenseNumber,
                LegalName = DisplayName(facility),
                Address = address.Length > 0 ? address : DetailAddress(facility.Detail),
                LicenseStatus = MapStatus(facility.Status),
                LicenseIssuedDate = DetailDate(facility.Detail, "IssueDate"),
                LicenseRenewalDate = DetailDate(facility.Detail, "ExpiryDate")
            };
        }

        // Batched saves keep EF change tracking bounded; IDs are client-generated so links survive Clear().
        foreach (var batch in licenseeByNumber.Values.Chunk(SaveBatchSize))
        {
            ct.ThrowIfCancellationRequested();
            db.RegulatoryLicensees.AddRange(batch);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        foreach (var batch in firmByNumber.Values.Chunk(SaveBatchSize))
        {
            ct.ThrowIfCancellationRequested();
            db.RegulatoryFirms.AddRange(batch);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        foreach (var batch in DetailAffiliations(capture, licenseeByNumber, firmByNumber).Chunk(SaveBatchSize))
        {
            ct.ThrowIfCancellationRequested();
            db.RegulatoryFirmLicenseeAffiliations.AddRange(batch.Select(link => new RegulatoryFirmLicenseeAffiliation
            {
                SnapshotId = id,
                FirmId = link.Firm.Id,
                LicenseeId = link.Licensee.Id,
                RelationshipEffectiveDate = link.EffectiveDate
            }));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        var rowNumber = 0;
        foreach (var batch in capture.Individuals.Concat(capture.Facilities).Chunk(SaveBatchSize))
        {
            ct.ThrowIfCancellationRequested();
            db.RegulatorySourceRecords.AddRange(batch.Select(row => new RegulatorySourceRecord
            {
                SnapshotId = id,
                SourceRowNumber = ++rowNumber,
                LicenseNumber = row.LicenseNumber,
                LicenseType = row.LicenceType,
                LicenseStatus = row.Status,
                SourceRecordJson = JsonSerializer.Serialize(row, JsonOptions)
            }));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            staged?.Invoke(rowNumber);
        }

        await transaction.CommitAsync(ct);
        return id;
    }

    public static string DisplayName(PennsylvaniaPalsRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.FacilityName)) return row.FacilityName.Trim();
        if (!string.IsNullOrWhiteSpace(row.FullName)) return CollapseSpaces(row.FullName);
        return CollapseSpaces(string.Join(' ', new[] { row.FirstName, row.MiddleName, row.LastName, row.NameSuffix }
            .Where(value => !string.IsNullOrWhiteSpace(value))));
    }

    private static void Validate(PennsylvaniaPalsCapture capture, CancellationToken ct)
    {
        if (capture.State != State || capture.ParserVersion != ParserVersion || capture.SourceUrl != SourceUrl
            || !DateTime.TryParse(capture.CheckedAtUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out _)
            || capture.Individuals is null || capture.Facilities is null || capture.ReportedTotals is null
            || capture.Warnings is null)
            throw new InvalidDataException("Pennsylvania capture metadata is invalid.");
        if (!capture.ReportedTotals.TryGetValue(IndividualsTotalKey, out var individualTotal)
            || !capture.ReportedTotals.TryGetValue(FacilitiesTotalKey, out var facilityTotal)
            || individualTotal != capture.Individuals.Length || facilityTotal != capture.Facilities.Length
            || capture.Individuals.Length == 0 || capture.Individuals.Any(row => row.IsFacility == 1)
            || capture.Facilities.Any(row => row.IsFacility == 0))
            throw new InvalidDataException("Pennsylvania capture totals do not reconcile.");

        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in capture.Individuals.Concat(capture.Facilities))
        {
            ct.ThrowIfCancellationRequested();
            // PALS occasionally publishes a blank status; MapStatus records it as Unknown rather than rejecting the roster.
            if (string.IsNullOrWhiteSpace(row.LicenseNumber) || string.IsNullOrWhiteSpace(row.LicenceType)
                || row.Status is null || string.IsNullOrWhiteSpace(DisplayName(row))
                || !identities.Add(row.LicenseNumber))
                throw new InvalidDataException("Pennsylvania capture contains an invalid or repeated credential.");
        }
    }

    private static string JoinAddress(PennsylvaniaPalsRow row) =>
        CollapseSpaces(string.Join(", ", new[] { row.AddressLine1, row.AddressLine2, row.City, row.State,
            row.Zipcode }.Where(value => !string.IsNullOrWhiteSpace(value))));

    private static string CollapseSpaces(string? value) =>
        string.Join(' ', (value ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string MapStatus(string? status) =>
        status?.Trim().Equals("Active", StringComparison.OrdinalIgnoreCase) == true ? "Active"
            : string.IsNullOrWhiteSpace(status) ? "Unknown" : status.Trim();

    private static readonly string[] DetailDateFormats =
        ["M/d/yyyy", "MM/dd/yyyy", "M/d/yyyy h:mm:ss tt", "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss"];

    private static bool TryDetailProperty(JsonElement? detail, string name, out JsonElement value)
    {
        value = default;
        if (detail is not { ValueKind: JsonValueKind.Object } element) return false;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        return false;
    }

    internal static string? DetailText(JsonElement? detail, string name) =>
        TryDetailProperty(detail, name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
            ? CollapseSpaces(value.GetString())
            : null;

    internal static DateOnly? DetailDate(JsonElement? detail, string name) =>
        DateOnly.TryParseExact(DetailText(detail, name), DetailDateFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed) ? parsed : null;

    // PALS profiles carry street lines in AddressLine1-3 and a preformatted "CITY, ST ZIP" in AddressLine4.
    internal static string? DetailAddress(JsonElement? detail)
    {
        var lines = new[] { "AddressLine1", "AddressLine2", "AddressLine3" }
            .Select(name => DetailText(detail, name)).ToList();
        lines.Add(DetailText(detail, "AddressLine4") ?? string.Join(' ', new[]
            {
                DetailText(detail, "City") is { } city ? city + "," : null,
                DetailText(detail, "StateName"), DetailText(detail, "zipcode")
            }.Where(value => value is not null)).TrimEnd(','));
        var address = string.Join(", ", lines.Where(value => !string.IsNullOrWhiteSpace(value)));
        return address.Length == 0 ? null : address;
    }

    // Links come from either side's PrerequisiteInformation (e.g. a salesperson's employing broker
    // or a facility's licensees); only exact license numbers present in this capture are linked.
    internal static IReadOnlyList<(RegulatoryFirm Firm, RegulatoryLicensee Licensee, DateOnly? EffectiveDate)>
        DetailAffiliations(PennsylvaniaPalsCapture capture,
            IReadOnlyDictionary<string, RegulatoryLicensee> licenseeByNumber,
            IReadOnlyDictionary<string, RegulatoryFirm> firmByNumber)
    {
        var links = new Dictionary<(Guid, Guid), (RegulatoryFirm Firm, RegulatoryLicensee Licensee, DateOnly? Date)>();
        void Link(RegulatoryFirm firm, RegulatoryLicensee licensee, DateOnly? date)
        {
            var key = (firm.Id, licensee.Id);
            if (!links.TryGetValue(key, out var existing))
                links[key] = (firm, licensee, date);
            else if (date.HasValue && (!existing.Date.HasValue || date < existing.Date))
                links[key] = existing with { Date = date };
        }
        foreach (var row in capture.Individuals.Concat(capture.Facilities))
        {
            if (!TryDetailProperty(row.Detail, "PrerequisiteInformation", out var related)
                || related.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var item in related.EnumerateArray())
            {
                if (DetailText(item, "Relationship") is null
                    || DetailText(item, "LicenseNumber") is not { } otherNumber)
                    continue;
                var date = DetailDate(item, "AssociationDate");
                if (row.IsFacility == 1)
                {
                    if (firmByNumber.TryGetValue(row.LicenseNumber, out var firm)
                        && licenseeByNumber.TryGetValue(otherNumber, out var licensee))
                        Link(firm, licensee, date);
                }
                else if (licenseeByNumber.TryGetValue(row.LicenseNumber, out var licensee)
                    && firmByNumber.TryGetValue(otherNumber, out var firm))
                {
                    Link(firm, licensee, date);
                }
            }
        }
        return links.Values.Select(link => (link.Firm, link.Licensee, link.Date)).ToArray();
    }

    private sealed class HashingWriteStream : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public byte[] Finish() => hash.GetHashAndReset();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
        protected override void Dispose(bool disposing)
        {
            if (disposing) hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
