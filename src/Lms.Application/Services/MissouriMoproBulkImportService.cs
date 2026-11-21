using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lms.Application.Services;

public sealed record MissouriMoproRow(string File, long Line, string[] Fields, string Number, string Code,
    string Name, DateOnly? Issued, DateOnly? Expires);

public sealed record MissouriBusinessNameMatch(MissouriMoproRow Business, string? Name, string Reason,
    IReadOnlyList<MissouriMoproRow> NameSources);

public sealed class MissouriMoproBulkImportService(ApplicationDbContext db)
{
    public const string State = "Missouri";
    public const string ParserVersion = "missouri-mopro-active-individuals-v1";
    public const string SourcePage = "https://mopro.mo.gov/license/s/license-downloads";
    public const int MaxFileBytes = 32 * 1024 * 1024;
    public static IReadOnlyDictionary<string, string> Types { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["BRK"] = "Broker", ["BRA"] = "Broker Associate", ["BRO"] = "Broker Officer",
        ["BRP"] = "Broker Partner", ["BRS"] = "Broker Salesperson",
        ["PCB"] = "Prof. Corp. Broker Salesperson", ["PCS"] = "Prof. Corp. Salesperson",
        ["REA"] = "Real Estate Association", ["REC"] = "Real Estate Corporation",
        ["RPF"] = "Real Estate Partnership", ["SAL"] = "Salesperson"
    };
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        new[] { "individ", "brk", "bra", "bro", "brp", "brs", "pcb", "pcs", "rea", "rec", "rpf", "sal" }
            .Select(code => new FloridaBulkFileDefinition(code + ".zip", code + ".zip", code == "brk" ? 22 : 34)
            { SourceUrl = SourcePage }).ToArray();
    public static string[] Headers { get; } =
    [
        "prc_first_name", "prc_middle_name", "prc_last_name", "prc_suffix", "prc_entity_name",
        "ba_address", "ba_2address", "ba_city", "ba_state", "ba_zip", "ba_cnty", "ba_cntry",
        "lic_profession", "lic_number", "lst_description", "les_description", "prc_dba_name",
        "lic_orig_issue_date", "clas_description", "lic_exp_date", "ctype_description", "cl_description",
        "rel_type", "rel_first_name", "rel_middle_name", "rel_last_name", "rel_suffix", "rel_prc_name",
        "rel_lic_number", "rel_addr1", "rel_addr2", "rel_city", "rel_state", "rel_zip_code"
    ];
    public static string[] BrokerHeaders { get; } = Headers.Take(4).Concat(Headers.Skip(5).Take(17))
        .Append("prc_entity_name").ToArray();
    public static bool IsIndividual(string code) => code is not ("REA" or "REC" or "RPF") && Types.ContainsKey(code);

    public static List<MissouriMoproRow> ReadRecords(string path, string file, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        var definition = Definitions.SingleOrDefault(d => d.Name == file)
            ?? throw new InvalidDataException("Unknown Missouri roster file.");
        if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException("Missouri ZIP exceeds 32 MiB.");
        using var zip = ZipFile.OpenRead(path);
        var code = Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
        var dataName = code + ".TXT";
        var descriptionName = code == "BRK" ? "FILEDESC.TXT" : "FILEREL.TXT";
        if (zip.Entries.Count != 2 || zip.Entries.Count(e => e.FullName == dataName) != 1
            || zip.Entries.Count(e => e.FullName == descriptionName) != 1
            || zip.Entries.Any(e => e.Length > 64 * 1024 * 1024)
            || zip.Entries.Single(e => e.FullName == descriptionName).Length > 16_384)
            throw new InvalidDataException("Unexpected Missouri ZIP members or uncompressed size.");
        using var reader = new StreamReader(zip.GetEntry(dataName)!.Open(), new UTF8Encoding(false, true));
        var headers = reader.ReadLine()?.Split('\t');
        var expected = code == "BRK" ? BrokerHeaders : Headers;
        if (headers is null || !headers.SequenceEqual(expected))
            throw new InvalidDataException($"Missouri {file} source headers changed.");
        var records = new List<MissouriMoproRow>();
        string? line;
        long lineNumber = 1;
        while ((line = reader.ReadLine()) is not null)
        {
            ct.ThrowIfCancellationRequested();
            lineNumber++;
            if (line.Length == 0) continue;
            var raw = line.Split('\t');
            if (raw.Length != definition.Columns || raw.Any(f => f.Length > 1024) || records.Count >= 200_000)
                throw new InvalidDataException($"Invalid Missouri row width or size in {file}, line {lineNumber}.");
            var values = code == "BRK"
                ? Headers.Select(header => Array.IndexOf(expected, header) is var index && index >= 0 ? raw[index] : "").ToArray()
                : raw;
            var number = values[13];
            var type = values[12];
            var name = string.Join(" ", values.Take(4).Where(v => v.Length > 0));
            if (number.Length is 0 or > 40 || !number.All(char.IsAsciiDigit) || !Types.ContainsKey(type)
                || code != "INDIVID" && code != type || code == "INDIVID" && !IsIndividual(type)
                || values[14] != "Active" || values[15] != "Not Expired"
                || IsIndividual(type) && name.Length > 160)
                throw new InvalidDataException($"Invalid Missouri credential in {file}, line {lineNumber}.");
            records.Add(new(file, lineNumber, values, number, type, name, Date(values[17]), Date(values[19])));
            if (records.Count % 1000 == 0) progress?.Invoke(records.Count);
        }
        progress?.Invoke(records.Count);
        return records;
    }

    private static DateOnly? Date(string value)
    {
        if (value.Length == 0) return null;
        return DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new InvalidDataException("Invalid Missouri published license date.");
    }

    public static List<MissouriMoproRow> SelectIndividuals(IReadOnlyList<MissouriMoproRow> rows)
    {
        var statewide = rows.Where(r => r.File == "individ.zip").ToList();
        if (statewide.Count == 0) throw new InvalidDataException("Missouri statewide individuals export is empty.");
        if (statewide.Select(r => (r.Code, r.Number)).Distinct().Count() != statewide.Count)
            throw new InvalidDataException("Missouri statewide export has duplicate credential identities.");
        var primary = statewide.ToDictionary(r => (r.Code, r.Number));
        var categories = rows.Where(r => r.File != "individ.zip" && IsIndividual(r.Code)).ToList();
        if (categories.Count != primary.Count || categories.Select(r => (r.Code, r.Number)).Distinct().Count() != primary.Count)
            throw new InvalidDataException("Missouri individual category coverage differs from statewide export.");
        foreach (var row in categories)
        {
            if (!primary.TryGetValue((row.Code, row.Number), out var original))
                throw new InvalidDataException("Missouri category credential missing from statewide export.");
            var compared = row.Code == "BRK" ? BrokerHeaders : Headers;
            if (compared.Any(header => row.Fields[Array.IndexOf(Headers, header)] != original.Fields[Array.IndexOf(Headers, header)]))
                throw new InvalidDataException("Missouri exports disagree; source may have changed between files.");
        }
        return statewide.Where(r => r.Fields[0].Length > 0 && r.Fields[2].Length > 0).ToList();
    }

    public static List<MissouriBusinessNameMatch> MatchBusinesses(IReadOnlyList<MissouriMoproRow> rows)
    {
        var individuals = rows.Where(r => r.File == "individ.zip").ToList();
        var peopleByNumber = individuals.ToLookup(r => r.Number, StringComparer.Ordinal);
        var businesses = rows.Where(r => !IsIndividual(r.Code)).ToList();
        if (businesses.Select(r => (r.Code, r.Number)).Distinct().Count() != businesses.Count)
            throw new InvalidDataException("Missouri business export has duplicate credential identities.");
        var businessNumbers = businesses.ToLookup(r => r.Number, StringComparer.Ordinal);
        var relatedNames = individuals.Where(r => r.Fields[22] == "Professional Affiliation"
                && !string.IsNullOrWhiteSpace(r.Fields[27]) && r.Fields[28].Length > 0)
            .ToLookup(r => r.Fields[28], StringComparer.Ordinal);
        return businesses.Select(business =>
        {
            var sources = relatedNames[business.Number].ToList();
            var names = sources.Select(r => r.Fields[27]).ToList();
            if (!string.IsNullOrWhiteSpace(business.Fields[4])) names.Add(business.Fields[4]);
            var variants = names.GroupBy(n => string.Join(" ", n.Split((char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries)), StringComparer.OrdinalIgnoreCase).ToList();
            var reason = businessNumbers[business.Number].Count() != 1 || peopleByNumber.Contains(business.Number)
                ? "Ambiguous license identity; business evidence only"
                : variants.Count > 1 ? "Conflicting published business names; evidence only"
                : variants.Count == 0 ? "No exact-license published business name; evidence only"
                : variants[0].Key.Length > 200 ? "Published business name exceeds supported length; evidence only"
                : "Imported firm; exact-license published name; not independently verified legal name";
            var name = reason.StartsWith("Imported firm;", StringComparison.Ordinal) ? variants[0].Key : null;
            if (name is not null && (business.Fields[16].Length > 200
                || string.Join(", ", business.Fields.Skip(5).Take(6).Where(v => v.Length > 0)).Length > 500))
                throw new InvalidDataException("Missouri matched firm DBA or address exceeds supported length.");
            return new MissouriBusinessNameMatch(business, name, reason, sources);
        }).ToList();
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct);
        if (entries is null || entries.Count != Definitions.Count
            || entries.Select(e => e.File).Distinct(StringComparer.Ordinal).Count() != Definitions.Count)
            throw new InvalidDataException("Missouri requires all twelve original ZIPs and manifest.");
        var records = new List<MissouriMoproRow>();
        foreach (var definition in Definitions)
        {
            var entry = entries.SingleOrDefault(e => e.File == definition.Name)
                ?? throw new InvalidDataException($"Missing Missouri file {definition.Name}.");
            var key = definition.Columns.ToString(CultureInfo.InvariantCulture);
            if (entry.SourceUrl != SourcePage || entry.Rows < 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default
                || entry.Columns.Count != 1 || !entry.Columns.TryGetValue(key, out var count) || count != entry.Rows)
                throw new InvalidDataException("Invalid Missouri acquisition manifest.");
            var path = FloridaBulkImportService.ArchiveFile(root, entry.File);
            await using var input = File.OpenRead(path);
            if (input.Length != entry.Bytes || !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(input, ct)),
                entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Missouri original ZIP integrity check failed.");
            var rows = ReadRecords(path, definition.Name, ct);
            if (rows.Count != entry.Rows) throw new InvalidDataException("Missouri source row count mismatch.");
            records.AddRange(rows);
            progress?.Invoke(definition.Name, rows.Count, input.Length);
        }
        SelectIndividuals(records);
        MatchBusinesses(records);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var rows = Definitions.SelectMany(d => ReadRecords(FloridaBulkImportService.ArchiveFile(root, d.Name), d.Name, ct)).ToList();
        var people = SelectIndividuals(rows);
        var matches = MatchBusinesses(rows);
        var firms = matches.Where(m => m.Name is not null).ToList();
        var byIdentity = matches.ToDictionary(m => (m.Business.Code, m.Business.Number));
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + "|exact-license-firms-v1|" + string.Join("|", Definitions.Select(d =>
            entries.Single(e => e.File == d.Name).Sha256.ToLowerInvariant())))).AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var current = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.Where(s => s.State == State))
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || await db.RegulatorySourceRecords.CountAsync(r => r.SnapshotId == id, ct) != rows.Count
                || await db.RegulatoryLicensees.CountAsync(r => r.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(r => r.SnapshotId == id, ct) != firms.Count
                || await db.RegulatoryFirmLocations.AnyAsync(r => r.SnapshotId == id, ct)
                || await db.RegulatoryFirmLicenseeAffiliations.AnyAsync(r => r.SnapshotId == id, ct))
                throw new InvalidDataException("Existing Missouri snapshot differs from source evidence.");
            if (existing.Status == RegulatorySnapshotStatuses.Approved && current != id)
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
        var sql = transaction.GetDbTransaction();
        var now = DateTime.UtcNow;
        await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status", "ReviewedAtUtc", "ActivatedAtUtc"],
            [[id, State, $"MO PRO Active individuals + exact-license named firms; {matches.Count - firms.Count} unresolved firms; no affiliations",
                SourcePage, ParserVersion, entries.Max(e => e.VerifiedAtUtc).UtcDateTime, now, RegulatorySnapshotStatuses.Approved, now, now]], ct);
        long total = 0;
        foreach (var batch in rows.Select((row, index) => (Row: row, Index: index)).Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, r.Index + 1, r.Row.Number, Types[r.Row.Code], "Active",
                    JsonSerializer.Serialize(new { file = r.Row.File, line = r.Row.Line, headers = Headers, fields = r.Row.Fields,
                        businessNameMatch = IsIndividual(r.Row.Code) ? null : new
                        {
                            name = byIdentity[(r.Row.Code, r.Row.Number)].Name,
                            sources = byIdentity[(r.Row.Code, r.Row.Number)].NameSources.Select(s => new
                            {
                                file = s.File, line = s.Line, code = s.Code, license = s.Number,
                                relatedLicense = s.Fields[28], publishedName = s.Fields[27]
                            })
                        },
                        normalization = !IsIndividual(r.Row.Code) ? byIdentity[(r.Row.Code, r.Row.Number)].Reason
                            : r.Row.Fields[0].Length == 0 || r.Row.Fields[2].Length == 0 ? "Missing individual name; source evidence only"
                            : r.Row.File == "individ.zip" ? "Imported individual credential" : "Overlapping category evidence; not imported twice" }) }).ToList(), ct);
            total += batch.Length; staged?.Invoke(total);
        }
        foreach (var batch in people.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "LicenseLevel", "LicenseStatus",
                    "LicenseIssuedDate", "OriginalLicenseDate", "LicenseRenewalDate", "IsRestricted", "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(r => new object?[] { Guid.NewGuid(), id, State, r.Number, r.Name, Types[r.Code], Types[r.Code],
                    "Active", r.Issued, r.Issued, r.Expires, false, false, false }).ToList(), ct);
            total += batch.Length; staged?.Invoke(total);
        }
        foreach (var batch in firms.Chunk(100))
        {
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "Address", "Industry"],
                batch.Select(m => new object?[]
                {
                    Guid.NewGuid(), id, State, m.Business.Number, m.Name,
                    m.Business.Fields[16].Length > 0 ? m.Business.Fields[16] : null,
                    "Active", m.Business.Issued, m.Business.Expires,
                    string.Join(", ", m.Business.Fields.Skip(5).Take(6).Where(v => v.Length > 0)),
                    RegulatoryIndustries.RealEstate
                }).ToList(), ct);
            total += batch.Length; staged?.Invoke(total);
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

    private async Task<bool> OmitsPublishedFirmsAsync(Guid? baselineId,
        IReadOnlyList<MissouriBusinessNameMatch> firms, CancellationToken ct)
    {
        if (baselineId is null) return false;
        var previous = await db.RegulatoryFirms.Where(r => r.SnapshotId == baselineId)
            .Select(r => r.LicenseNumber).ToListAsync(ct);
        var incoming = firms.Select(m => m.Business.Number).ToHashSet(StringComparer.Ordinal);
        return previous.Any(number => !incoming.Contains(number));
    }
}
