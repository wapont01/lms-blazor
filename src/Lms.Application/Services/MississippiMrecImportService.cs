using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lms.Application.Services;

public sealed class MississippiMrecImportService(ApplicationDbContext db)
{
    public static async Task<MississippiArchive> ValidateAsync(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > 512L * 1024 * 1024)
            throw new InvalidDataException("Mississippi capture ZIP exceeds its supported size.");
        using var zip = ZipFile.OpenRead(path);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long totalBytes = 0;
        foreach (var entry in zip.Entries)
        {
            var parts = entry.FullName.Split('/');
            if (parts.Length != 2 || !MississippiMrecCapture.Kinds.Contains(parts[0])
                || entry.Length is <= 0 or > MississippiMrecCapture.MaxResponse
                || !entries.TryAdd(entry.FullName, entry) || entries.Count > 65000)
                throw new InvalidDataException("Invalid or duplicate Mississippi archive entry.");
            totalBytes += entry.Length;
            if (totalBytes > 512L * 1024 * 1024) throw new InvalidDataException("Mississippi expanded evidence is oversized.");
        }
        var used = new HashSet<string>(StringComparer.Ordinal);
        async Task<byte[]> Read(string kind, string filename)
        {
            if (string.IsNullOrWhiteSpace(filename) || filename != Path.GetFileName(filename) || filename.Contains('\\') || filename.Contains('/')
                || !entries.TryGetValue(kind + "/" + filename, out var entry) || !used.Add(entry.FullName))
                throw new InvalidDataException("Missing, unsafe or repeated Mississippi evidence file.");
            await using var stream = entry.Open();
            using var content = new MemoryStream();
            var buffer = new byte[81920];
            int count;
            while ((count = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (content.Length + count > entry.Length || content.Length + count > MississippiMrecCapture.MaxResponse)
                    throw new InvalidDataException("Mississippi ZIP entry exceeds its declared bounded size.");
                await content.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            if (content.Length != entry.Length) throw new InvalidDataException("Mississippi ZIP entry size mismatch.");
            return content.ToArray();
        }
        var rows = new List<MississippiVerifiedRow>();
        var exclusions = new List<MississippiExcluded>();
        var observations = new List<MississippiStatusObservation>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var fingerprint = new StringBuilder(MississippiMrecCapture.ParserVersion);
        var retrieved = DateTime.MinValue;
        foreach (var kind in MississippiMrecCapture.Kinds)
        {
            var bytes = await Read(kind, "manifest.json");
            fingerprint.Append(Convert.ToHexString(SHA256.HashData(bytes)));
            var manifest = JsonSerializer.Deserialize<MississippiManifest>(bytes, MississippiMrecCapture.JsonOptions)
                ?? throw new InvalidDataException("Missing Mississippi scope manifest.");
            if (manifest.Source != MississippiMrecCapture.Url(kind) || !manifest.Complete
                || manifest.Scope != new MississippiScope(kind, "ACTIVE", "", "", "", "")
                || manifest.Pages is not { Length: > 0 and <= 200 } || manifest.Details is not { Length: <= 10000 })
                throw new InvalidDataException("Mississippi manifest is incomplete or has restricted coverage.");
            if (manifest.Pages.Any(page => page is null || page.Evidence is null))
                throw new InvalidDataException("Mississippi manifest contains missing page evidence.");
            var population = manifest.Pages[0].Total;
            var excluded = manifest.Excluded ?? [];
            if (population is < 1 or > 10000 || manifest.Pages.Length != (population + 49) / 50
                || manifest.Details.Length + excluded.Length != population)
                throw new InvalidDataException("Mississippi exact statewide count is not satisfied.");
            var sourceRows = new List<MississippiRow>();
            foreach (var (page, index) in manifest.Pages.Select((page, index) => (page, index)))
            {
                var expected = Math.Min(50, population - index * 50);
                if (page is null || page.Evidence is null
                    || page.Page != index + 1 || page.Total != population || page.PageCount != manifest.Pages.Length
                    || page.Rows != expected || page.Evidence.File != $"page-{index + 1:D4}.json")
                    throw new InvalidDataException("Mississippi page sequence is invalid.");
                var content = await Read(kind, page.Evidence.File);
                var parsed = MississippiMrecCapture.ReadEvidence(content, page.Evidence);
                if (!parsed.Headers.SequenceEqual(MississippiMrecCapture.Headers(kind))
                    || parsed.Total != population || parsed.Page != index + 1
                    || parsed.PageCount != manifest.Pages.Length || parsed.Rows.Length != expected)
                    throw new InvalidDataException("Mississippi page evidence differs from manifest.");
                sourceRows.AddRange(parsed.Rows);
                retrieved = retrieved > page.Evidence.RetrievedAtUtc ? retrieved : page.Evidence.RetrievedAtUtc;
            }
            var excludedPositions = new HashSet<int>();
            foreach (var exclusion in excluded)
            {
                if (exclusion is null || exclusion.Fields is null)
                    throw new InvalidDataException("Missing excluded Mississippi company evidence.");
                var index = (exclusion.Page - 1) * 50 + exclusion.Row - 1;
                if (kind != "C" || exclusion.Row is < 1 or > 50 || index < 0 || index >= sourceRows.Count
                    || !excludedPositions.Add(index) || exclusion.Reason != "Missing license number"
                    || sourceRows[index].Fields[2].Trim().Length != 0
                    || !sourceRows[index].Fields.SequenceEqual(exclusion.Fields))
                    throw new InvalidDataException("Invalid excluded Mississippi company evidence.");
                exclusions.Add(exclusion);
            }
            var includedPositions = Enumerable.Range(0, sourceRows.Count).Where(i => !excludedPositions.Contains(i)).ToArray();
            foreach (var (detail, ordinal) in manifest.Details.Select((detail, index) => (detail, index)))
            {
                var index = includedPositions[ordinal];
                ct.ThrowIfCancellationRequested();
                var page = index / 50 + 1;
                var row = index % 50 + 1;
                if (detail is null || detail.Evidence is null || string.IsNullOrWhiteSpace(detail.License)
                    || string.IsNullOrWhiteSpace(detail.Status)
                    || detail.Page != page || detail.Row != row || detail.Evidence.File != $"detail-{page:D4}-{row:D2}.json")
                    throw new InvalidDataException("Mississippi detail sequence is missing or duplicated.");
                var source = sourceRows[index];
                var content = await Read(kind, detail.Evidence.File);
                var parsed = MississippiMrecCapture.ReadEvidence(content, detail.Evidence);
                var verified = MississippiMrecCapture.VerifyDetail(kind, source, parsed);
                if (detail.License != source.Fields[2].Trim().ToUpperInvariant()
                    || detail.Type != (kind is "S" or "B" ? verified.Type : kind)
                    || !detail.Status.Equals("Active", StringComparison.OrdinalIgnoreCase)
                    || MississippiMrecCapture.Date(detail.Effective) != verified.Effective
                    || MississippiMrecCapture.Date(detail.Expiration) != verified.Expiration
                    || MississippiMrecCapture.Date(detail.OriginalIssue) != verified.OriginalIssue
                    || !identities.Add(verified.Number))
                    throw new InvalidDataException("Mississippi detail values or unique identity differ from evidence.");
                if (detail.Lookup is { } lookup)
                {
                    if (lookup.File != $"lookup-{page:D4}-{row:D2}.json"
                        || detail.QueryNumber != MississippiMrecCapture.Numeric(detail.License, kind)
                        || lookup.Bytes + detail.Evidence.Bytes > 1024 * 1024)
                        throw new InvalidDataException("Mississippi exact-license query metadata is invalid.");
                    MississippiMrecCapture.ValidateLookup(kind, source,
                        MississippiMrecCapture.ReadEvidence(await Read(kind, lookup.File), lookup));
                }
                rows.Add(verified);
                retrieved = retrieved > detail.Evidence.RetrievedAtUtc ? retrieved : detail.Evidence.RetrievedAtUtc;
            }
            foreach (var observation in manifest.StatusObservations ?? [])
            {
                if (observation is null || observation.Evidence is null || string.IsNullOrWhiteSpace(observation.Number))
                    throw new InvalidDataException("Missing status observation evidence.");
                if (observation.Kind != kind || observation.Number != kind + "-" + MississippiMrecCapture.Numeric(observation.Number, kind)
                    || identities.Contains(observation.Number) || observation.Evidence.File != "status-" + observation.Number + ".json")
                    throw new InvalidDataException("Invalid missing-license status observation.");
                var parsed = MississippiMrecCapture.ReadEvidence(await Read(kind, observation.Evidence.File), observation.Evidence);
                var status = MississippiMrecCapture.VerifyStatusLookup(kind, observation.Number, parsed);
                if (status != observation.Status)
                    throw new InvalidDataException("Missing-license status observation conflicts with source evidence.");
                observations.Add(observation);
            }
        }
        if (entries.Count != used.Count) throw new InvalidDataException("Mississippi archive contains unreferenced evidence.");
        return new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.ToString()))), retrieved, rows,
            exclusions, observations);
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateBulkArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Mississippi acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != MississippiMrecCapture.FileName)
            throw new InvalidDataException("Mississippi requires one complete four-scope capture ZIP.");
        var entry = entries[0];
        var path = FloridaBulkImportService.ArchiveFile(root, entry.File);
        await using var file = File.OpenRead(path);
        if (entry.SourceUrl != MississippiMrecCapture.SourcePage || entry.Rows <= 0 || entry.Bytes != file.Length
            || entry.VerifiedAtUtc == default || entry.Columns is null || entry.Columns.Count != 1
            || entry.Columns.GetValueOrDefault("1") != entry.Rows
            || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct)).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Mississippi acquisition manifest integrity is invalid.");
        var archive = await ValidateAsync(path, ct);
        if (archive.Rows.Count != entry.Rows) throw new InvalidDataException("Mississippi acquisition count differs.");
        progress?.Invoke(entry.File, entry.Rows, entry.Bytes);
        return entries;
    }

    public async Task<Guid> ImportBulkArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        await ValidateBulkArchiveAsync(root, ct, progress);
        return await ImportAsync(FloridaBulkImportService.ArchiveFile(root, MississippiMrecCapture.FileName), ct, staged);
    }

    public async Task<Guid> ImportAsync(string path, CancellationToken ct = default, Action<long>? staged = null)
    {
        var archive = await ValidateAsync(path, ct);
        var id = new Guid(Convert.FromHexString(archive.Hash).AsSpan(0, 16));
        var people = archive.Rows.Where(r => r.Kind is "S" or "B").ToList();
        var firms = archive.Rows.Where(r => r.Kind is "C" or "BR").ToList();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != MississippiMrecCapture.State || existing.ParserVersion != MississippiMrecCapture.ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id, ct) != firms.Count
                || await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id, ct) != archive.Rows.Count
                    + (archive.Excluded?.Count ?? 0) + (archive.StatusObservations?.Count ?? 0)
                || await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(r => r.SnapshotId == id, ct))
                throw new InvalidDataException("Existing Mississippi snapshot differs from verified capture.");
            staged?.Invoke(archive.Rows.Count);
            await transaction.CommitAsync(ct);
            return id;
        }
        var baseline = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking()
            .Where(s => s.State == MississippiMrecCapture.State)).FirstOrDefaultAsync(ct);
        var hold = false;
        if (baseline is not null)
        {
            var previousPeople = await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == baseline.Id, ct);
            var previousFirms = await db.RegulatoryFirms.Where(r => r.SnapshotId == baseline.Id)
                .Select(r => r.LicenseNumber).ToListAsync(ct);
            var numbers = firms.Select(r => r.Number).ToHashSet(StringComparer.Ordinal);
            hold = baseline.ParserVersion == MississippiMrecCapture.ParserVersion && previousPeople > 0
                && people.Count * 100L <= previousPeople * 90L;
            hold |= previousFirms.Any(number => !numbers.Contains(number));
        }
        var now = DateTime.UtcNow;
        db.RegulatoryDataSnapshots.Add(new()
        {
            Id = id, State = MississippiMrecCapture.State, ParserVersion = MississippiMrecCapture.ParserVersion,
            SourceUrl = MississippiMrecCapture.SourcePage,
            SourceName = "MREC statewide Active salespersons, brokers, companies and branches; no inferred affiliations",
            RetrievedAtUtc = archive.RetrievedAtUtc, ImportedAtUtc = now,
            Status = hold ? RegulatorySnapshotStatuses.PendingReview : RegulatorySnapshotStatuses.Approved,
            ReviewedAtUtc = hold ? null : now, ActivatedAtUtc = hold ? null : now
        });
        await db.SaveChangesAsync(ct);
        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
        foreach (var batch in archive.Rows.Select((row, index) => (row, index)).Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, r.index + 1, r.row.Number, r.row.Type, "Active",
                    JsonSerializer.Serialize(new { row = r.row,
                        normalization = "Exact published fields and dates; compact evidence omits hidden session inputs. No affiliations or consent inferred." }) }).ToList(), ct);
        var extraRecords = (archive.Excluded ?? []).Select(exclusion => new object?[]
            { Guid.NewGuid(), id, 0, null, "C", exclusion.Fields[3],
                JsonSerializer.Serialize(new { excluded = exclusion }) })
            .Concat((archive.StatusObservations ?? []).Select(observation => new object?[]
            { Guid.NewGuid(), id, 0, observation.Number, observation.Kind, observation.Status ?? "Unknown",
                JsonSerializer.Serialize(new { statusObservation = observation }) })).ToList();
        for (var index = 0; index < extraRecords.Count; index++)
            extraRecords[index][2] = archive.Rows.Count + index + 1;
        foreach (var batch in extraRecords.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.ToList(), ct);
        foreach (var batch in people.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseStatus", "LicenseRenewalDate", "LicenseIssuedDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, MississippiMrecCapture.State, r.Number, r.Name,
                    r.Type, r.Type, "Active", r.Expiration, r.OriginalIssue, false, false, false }).ToList(), ct);
        foreach (var batch in firms.Chunk(100))
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "LicenseStatus", "LicenseRenewalDate", "Industry"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, MississippiMrecCapture.State, r.Number, r.Name,
                    "Active", r.Expiration, RegulatoryIndustries.RealEstate }).ToList(), ct);
        staged?.Invoke(archive.Rows.Count);
        await transaction.CommitAsync(ct);
        return id;
    }
}
