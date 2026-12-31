using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed record NevadaNredImportResult(
    Guid SnapshotId,
    int SourceRows,
    int NumberedLicenses,
    int RowsWithoutLicenseNumber,
    IReadOnlyDictionary<string, int> SourceRowsByType,
    int Firms = 0,
    int FirmAffiliations = 0,
    int UnlinkedLicensees = 0);

public sealed class NevadaNredBulkImportService(ApplicationDbContext db)
{
    public const string ParserVersion = "nred-active-licensee-lists-v3-firms-2026-12";
    public const string SourceUrl = "https://www.red.nv.gov/administration/public-records-request/active-licensee-lists/";
    private const string SourceFilesUrl = "https://www.red.nv.gov/siteassets/administration/public-records/";
    public static readonly DateTime CaptureDateUtc = new(2026, 9, 26, 0, 0, 0, DateTimeKind.Utc);

    public static IReadOnlyList<string> RealEstateLicenseTypes { get; } =
        Array.AsReadOnly(new[]
        {
            "Broker", "Broker-Salesperson", "Business Broker", "Community Association Manager",
            "Property Manager", "Salesperson", "Timeshare Agent"
        });

    public static IReadOnlyList<string> AllLicenseTypes { get; } =
        Array.AsReadOnly(new[]
        {
            "Appraisal Management Company",
            "Appraiser",
            "Broker",
            "Broker-Salesperson",
            "Business Broker",
            "Community Association Manager",
            "Energy Auditor",
            "Homeowners Association",
            "Inspector of Structures",
            "Property Manager",
            "Salesperson",
            "Timeshare Agent"
        });

    private static readonly (string FileName, string LicenseType, string NumberColumn, string PublishedFileName)[] SourceFiles =
    [
        ("NRED-ACTIVE-AMC.xlsx", "Appraisal Management Company", "License No", "amc.xlsx"),
        ("NRED-ACTIVE-APPRAISERS.xlsx", "Appraiser", "License No", "appraiser.xlsx"),
        ("NRED-ACTIVE-BROKERS.xlsx", "Broker", "License No", "broker.xlsx"),
        ("NRED-ACTIVE-BROKER-SALESPERSONS.xlsx", "Broker-Salesperson", "License No", "broker-salesperson.xlsx"),
        ("NRED-ACTIVE-BUSINESS-BROKERS.xlsx", "Business Broker", "License No", "business-broker.xlsx"),
        ("NRED-ACTIVE-CAM.xlsx", "Community Association Manager", "License No", "cam.xlsx"),
        ("NRED-ACTIVE-ENERGY-AUDITORS.xlsx", "Energy Auditor", "License No", "energy-auditor.xlsx"),
        ("NRED-ACTIVE-HOA.xlsx", "Homeowners Association", "SOS#", "hoa.xlsx"),
        ("NRED-ACTIVE-IOS.xlsx", "Inspector of Structures", "License No", "ios.xlsx"),
        ("NRED-ACTIVE-PROPERTY-MANAGERS.xlsx", "Property Manager", "License No", "property-manager.xlsx"),
        ("NRED-ACTIVE-SALESPERSONS.xlsx", "Salesperson", "License No", "salesperson.xlsx"),
        ("NRED-ACTIVE-TIMESHARE-AGENTS.xlsx", "Timeshare Agent", "License No", "timeshare-agent.xlsx")
    ];

    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        Array.AsReadOnly(SourceFiles.Select(source => new FloridaBulkFileDefinition(source.FileName, source.FileName, 0)
        {
            SourceUrl = SourceFilesUrl + source.PublishedFileName,
            Encoding = "Open XML workbook"
        }).ToArray());

    private static readonly XNamespace SpreadsheetNamespace =
        "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    public async Task<NevadaNredImportResult> ImportCaptureAsync(
        string? workspaceRoot = null, CancellationToken ct = default)
    {
        var sourceRoot = CaptureSeedRoot.Resolve(workspaceRoot)
            ?? throw new DirectoryNotFoundException("Could not locate the workspace source root.");
        var captureRoot = Path.Combine(sourceRoot, "data", "rosters", "nevada", "undated");
        var manifestPath = Path.Combine(captureRoot, "manifest.json");
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct));
        var entries = manifest.RootElement.GetProperty("Files").EnumerateArray()
            .ToDictionary(entry => Path.GetFileName(entry.GetProperty("Path").GetString()!), StringComparer.OrdinalIgnoreCase);
        var sources = SourceFiles.Select(source =>
        {
            if (!entries.TryGetValue(source.FileName, out var entry))
                throw new InvalidDataException($"Nevada source manifest is missing {source.FileName}.");
            return new FloridaBulkManifestEntry(entry.GetProperty("Path").GetString()!, 0,
                entry.GetProperty("Bytes").GetInt64(), entry.GetProperty("Sha256").GetString()!,
                Definitions.Single(file => file.Name == source.FileName).Url, new(CaptureDateUtc),
                "existing capture", new());
        }).ToArray();
        return await ImportSourcesAsync(captureRoot, sources, CaptureDateUtc, ct);
    }

    public static long CheckFile(string path, string fileName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var source = SourceFiles.Single(source => source.FileName == fileName);
        return ReadWorkbook(path, source.FileName, source.LicenseType, source.NumberColumn, ct).Count;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var manifest = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(manifest, cancellationToken: ct)
            ?? throw new InvalidDataException("Nevada archive manifest is empty.");
        if (entries.Count != Definitions.Count)
            throw new InvalidDataException("Nevada archive must contain all 12 supported NRED lists.");
        foreach (var definition in Definitions)
        {
            var matches = entries.Where(entry => entry.File == definition.RelativePath).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"Nevada archive requires one {definition.Name}.");
            var entry = matches[0];
            if (entry.SourceUrl != definition.Url || entry.Rows <= 0 || entry.Bytes <= 0 || entry.VerifiedAtUtc == default)
                throw new InvalidDataException($"Invalid Nevada acquisition evidence for {definition.Name}.");
            var path = FloridaBulkImportService.ArchiveFile(root, entry.File);
            await using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
            if (stream.Length != entry.Bytes || !hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Nevada archive hash/size mismatch for {definition.Name}.");
            if (CheckFile(path, definition.Name, ct) != entry.Rows)
                throw new InvalidDataException($"Nevada archive row count mismatch for {definition.Name}.");
            progress?.Invoke(definition.Name, entry.Rows, entry.Bytes);
        }
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var result = await ImportSourcesAsync(root, entries, entries.Max(entry => entry.VerifiedAtUtc).UtcDateTime, ct, staged);
        return result.SnapshotId;
    }

    private async Task<NevadaNredImportResult> ImportSourcesAsync(
        string captureRoot, IReadOnlyList<FloridaBulkManifestEntry> entries, DateTime retrievedAtUtc,
        CancellationToken ct, Action<long>? staged = null)
    {
        var rows = new List<NevadaNredSourceRow>();
        var hashes = new List<string>(SourceFiles.Length);
        var rowsByType = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var source in SourceFiles)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries.Single(entry => Path.GetFileName(entry.File) == source.FileName);
            var path = FloridaBulkImportService.ArchiveFile(captureRoot, entry.File);
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists || fileInfo.Length != entry.Bytes)
                throw new InvalidDataException($"Nevada source size mismatch for {source.FileName}.");
            await using (var stream = File.OpenRead(path))
            {
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                var expectedHash = entry.Sha256;
                if (!hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Nevada source hash mismatch for {source.FileName}.");
                hashes.Add(hash);
            }

            var sourceRows = ReadWorkbook(path, source.FileName, source.LicenseType, source.NumberColumn, ct);
            rowsByType.Add(source.LicenseType, sourceRows.Count);
            rows.AddRange(sourceRows);
        }

        if (rows.Count == 0)
            throw new InvalidDataException("Nevada source workbooks contained no rows.");

        var licensees = Deduplicate(rows);
        if (licensees.Count == 0)
            throw new InvalidDataException("Nevada source workbooks contained no usable numbered licenses.");
        var firms = BuildFirms(licensees);
        var digestInput = ParserVersion + string.Concat(hashes.OrderBy(value => value, StringComparer.Ordinal));
        var snapshotHash = SHA256.HashData(Encoding.UTF8.GetBytes(digestInput));
        var snapshotId = new Guid(snapshotHash.AsSpan(0, 16));
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(snapshot => snapshot.Id == snapshotId, ct);
        if (existing is not null)
        {
            var sourceCount = await db.RegulatorySourceRecords.CountAsync(record => record.SnapshotId == snapshotId, ct);
            var licenseeCount = await db.RegulatoryLicensees.CountAsync(record => record.SnapshotId == snapshotId, ct);
            var firmCount = await db.RegulatoryFirms.CountAsync(record => record.SnapshotId == snapshotId, ct);
            var linkCount = await db.RegulatoryFirmLicenseeAffiliations.CountAsync(record => record.SnapshotId == snapshotId, ct);
            if (existing.State != "Nevada" || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.Approved or RegulatorySnapshotStatuses.PendingReview)
                || sourceCount != rows.Count || licenseeCount != licensees.Count
                || firmCount != firms.Firms.Count || linkCount != firms.Links.Count)
                throw new InvalidDataException("Existing all-category Nevada snapshot does not match the validated sources.");
            await using var existingTransaction = await db.Database.BeginTransactionAsync(ct);
            var currentId = await RegulatoryRoster.Published(db.RegulatoryDataSnapshots.AsNoTracking()
                    .Where(snapshot => snapshot.State == "Nevada")).Select(snapshot => (Guid?)snapshot.Id)
                .FirstOrDefaultAsync(ct);
            if (existing.Status == RegulatorySnapshotStatuses.Approved
                && (currentId != snapshotId || existing.ActivatedAtUtc is null))
            {
                existing.ActivatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            await BulkRosterPublicationGuard.CommitAsync(db, existingTransaction, snapshotId, ct, alreadyCurrent: currentId == snapshotId);
            return new(snapshotId, rows.Count, licensees.Count,
                rows.Count(row => row.LicenseNumber is null), rowsByType,
                firms.Firms.Count, firms.Links.Count, firms.Unlinked);
        }

        var importedAt = DateTime.UtcNow;
        var snapshot = new RegulatoryDataSnapshot
        {
            Id = snapshotId,
            State = "Nevada",
            SourceName = $"Nevada NRED active licensing lists (12 source types); {firms.Firms.Count} firm(s), "
                + $"{firms.Links.Count} link(s), {firms.Unlinked} unlinked",
            SourceUrl = SourceUrl,
            ParserVersion = ParserVersion,
            RetrievedAtUtc = retrievedAtUtc,
            ImportedAtUtc = importedAt,
            ActivatedAtUtc = importedAt,
            ReviewedAtUtc = importedAt,
            Status = RegulatorySnapshotStatuses.Approved
        };

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.RegulatoryDataSnapshots.Add(snapshot);
        await db.SaveChangesAsync(ct);

        long rowNumber = 0;
        foreach (var batch in rows.Chunk(250))
        {
            db.RegulatorySourceRecords.AddRange(batch.Select(row => new RegulatorySourceRecord
            {
                SnapshotId = snapshotId,
                SourceRowNumber = ++rowNumber,
                LicenseNumber = row.LicenseNumber,
                LicenseType = row.LicenseType,
                LicenseStatus = "Active",
                SourceRecordJson = JsonSerializer.Serialize(new
                {
                    row.SourceFile,
                    row.SourceFields
                })
            }));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            staged?.Invoke(rowNumber);
        }

        var licenseeIds = licensees.Select(_ => Guid.NewGuid()).ToArray();
        var licenseeIndex = 0;
        foreach (var batch in licensees.Chunk(250))
        {
            db.RegulatoryLicensees.AddRange(batch.Select(row => new RegulatoryLicensee
            {
                Id = licenseeIds[licenseeIndex++],
                SnapshotId = snapshotId,
                State = "Nevada",
                LicenseNumber = row.LicenseNumber,
                Name = row.Name,
                LicenseType = row.LicenseType,
                SourceLicenseType = row.LicenseType,
                LicenseLevel = row.LicenseType.Length <= 20 ? row.LicenseType : null,
                LicenseStatus = "Active",
                LicenseIssuedDate = row.FirstIssuedDate,
                OriginalLicenseDate = row.FirstIssuedDate,
                LicenseRenewalDate = row.ExpirationDate,
                RelatedLicenseName = row.Company,
                RelatedLicenseType = row.Company is null ? null : "Company"
            }));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        var firmIds = firms.Firms.Select(_ => Guid.NewGuid()).ToArray();
        var firmIndex = 0;
        foreach (var batch in firms.Firms.Chunk(250))
        {
            ct.ThrowIfCancellationRequested();
            db.RegulatoryFirms.AddRange(batch.Select(firm => new RegulatoryFirm
            {
                Id = firmIds[firmIndex++],
                SnapshotId = snapshotId,
                State = "Nevada",
                LicenseNumber = firm.LicenseNumber,
                LegalName = Truncate(firm.LegalName, 200)!,
                LicenseStatus = "Active",
                Address = Truncate(firm.Address, 500),
                QualifyingBrokerName = Truncate(firm.BrokerName, 160),
                Industry = firm.Industry
            }));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        foreach (var batch in firms.Links.Chunk(250))
        {
            ct.ThrowIfCancellationRequested();
            db.RegulatoryFirmLicenseeAffiliations.AddRange(batch.Select(link => new RegulatoryFirmLicenseeAffiliation
            {
                SnapshotId = snapshotId,
                FirmId = firmIds[link.Firm],
                LicenseeId = licenseeIds[link.Licensee],
                IsBrokerInCharge = link.IsBroker,
                BrokerInChargeName = link.IsBroker ? Truncate(firms.Firms[link.Firm].BrokerName, 160) : null
            }));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        await BulkRosterPublicationGuard.CommitAsync(db, transaction, snapshotId, ct);
        return new(snapshotId, rows.Count, licensees.Count,
            rows.Count(row => row.LicenseNumber is null), rowsByType,
            firms.Firms.Count, firms.Links.Count, firms.Unlinked);
    }

    private static readonly HashSet<string> AffiliatedLicenseTypes =
        new(["Salesperson", "Broker-Salesperson", "Property Manager", "Business Broker"], StringComparer.Ordinal);

    /// <summary>
    /// NRED's lists license people, not offices: a brokerage exists only as the company printed on its broker's row.
    /// Each broker row with a company becomes that firm (its license number is the firm number), and each Appraisal
    /// Management Company row is its own firm. Salespersons, broker-salespersons, property managers and business
    /// brokers are linked to the single broker firm with the same normalized company; when a company has several
    /// brokers, the one at the same address and city is used, otherwise the licensee stays unlinked.
    /// </summary>
    private static NevadaNredFirms BuildFirms(IReadOnlyList<RegulatoryLicenseeSource> licensees)
    {
        var firms = new List<NevadaNredFirm>();
        var numbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var links = new List<NevadaNredFirmLink>();
        var brokersByCompany = new Dictionary<string, List<(int Firm, string Office)>>(StringComparer.Ordinal);
        var firmByLicensee = new Dictionary<int, int>();
        var order = Enumerable.Range(0, licensees.Count)
            .OrderBy(index => licensees[index].LicenseNumber, StringComparer.Ordinal).ToArray();
        foreach (var index in order)
        {
            var row = licensees[index];
            var isBroker = row.LicenseType == "Broker";
            if (!isBroker && row.LicenseType != "Appraisal Management Company") continue;
            var legalName = isBroker ? row.Company : row.Company ?? row.Name;
            if (legalName is null || !numbers.Add(row.LicenseNumber)) continue;
            firmByLicensee[index] = firms.Count;
            firms.Add(new(row.LicenseNumber, legalName, FormatAddress(row), isBroker ? row.Name : null,
                isBroker ? RegulatoryIndustries.RealEstate : RegulatoryIndustries.Appraisal));
            if (!isBroker) continue;
            var key = Normalize(row.Company!);
            var list = brokersByCompany.TryGetValue(key, out var known) ? known : brokersByCompany[key] = [];
            list.Add((firms.Count - 1, Office(row)));
        }

        var unlinked = 0;
        for (var index = 0; index < licensees.Count; index++)
        {
            var row = licensees[index];
            if (row.LicenseType == "Broker")
            {
                if (firmByLicensee.TryGetValue(index, out var own)) links.Add(new(own, index, true));
                continue;
            }
            if (!AffiliatedLicenseTypes.Contains(row.LicenseType) || row.Company is null) continue;
            var company = Normalize(row.Company);
            if (company == Normalize(row.Name)) continue;
            var matches = brokersByCompany.TryGetValue(company, out var candidates)
                ? candidates.Count == 1 ? candidates : candidates.Where(candidate => candidate.Office == Office(row)).ToList()
                : [];
            if (matches.Count != 1)
            {
                unlinked++;
                continue;
            }
            links.Add(new(matches[0].Firm, index, false));
        }
        return new(firms, links, unlinked);
    }

    private static string Normalize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.ToUpperInvariant())
        {
            if (char.IsLetterOrDigit(character)) builder.Append(character);
            else if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
        }
        return builder.ToString().TrimEnd();
    }

    private static string Office(RegulatoryLicenseeSource row) =>
        Normalize(row.Address ?? string.Empty) + "|" + Normalize(row.City ?? string.Empty);

    private static string? FormatAddress(RegulatoryLicenseeSource row)
    {
        var region = string.Join(" ", new[] { row.StateCode, row.Zip }.Where(part => part is not null));
        var parts = new[] { row.Address, row.City, region.Length > 0 ? region : null }.Where(part => part is not null).ToArray();
        return parts.Length == 0 ? null : string.Join(", ", parts);
    }

    private static string? Truncate(string? value, int length) =>
        value is null ? null : value.Length <= length ? value : value[..length];

    private static List<NevadaNredSourceRow> ReadWorkbook(
        string path, string fileName, string licenseType, string numberColumn, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(path);
        var sharedStrings = ReadSharedStrings(archive);
        var sheetEntry = archive.GetEntry("xl/worksheets/sheet1.xml")
            ?? throw new InvalidDataException($"Nevada workbook '{fileName}' has no first worksheet.");
        using var sheetStream = sheetEntry.Open();
        var sheet = XDocument.Load(sheetStream);
        var sourceRows = sheet.Root?.Element(SpreadsheetNamespace + "sheetData")?
            .Elements(SpreadsheetNamespace + "row").ToArray();
        if (sourceRows is null || sourceRows.Length < 2)
            throw new InvalidDataException($"Nevada workbook '{fileName}' contains no data rows.");

        var headers = ReadRow(sourceRows[0], sharedStrings);
        if (headers.Length == 0 || headers.Any(string.IsNullOrWhiteSpace)
            || headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length)
            throw new InvalidDataException($"Nevada workbook '{fileName}' has invalid column headers.");
        var columns = headers.Select((value, index) => (Name: value.Trim(), Index: index))
            .ToDictionary(column => column.Name, column => column.Index, StringComparer.OrdinalIgnoreCase);
        foreach (var required in new[] { numberColumn, "Name" })
            if (!columns.ContainsKey(required))
                throw new InvalidDataException($"Nevada workbook '{fileName}' is missing column '{required}'.");

        var result = new List<NevadaNredSourceRow>(sourceRows.Length - 1);
        foreach (var sourceRow in sourceRows.Skip(1))
        {
            ct.ThrowIfCancellationRequested();
            var values = ReadRow(sourceRow, sharedStrings);
            if (values.All(string.IsNullOrWhiteSpace))
                continue;
            string Value(string key) => columns.TryGetValue(key, out var index) && index < values.Length
                ? values[index].Trim() : string.Empty;

            var sourceFields = headers.Select((header, index) =>
                    new KeyValuePair<string, string>(header.Trim(), index < values.Length ? values[index].Trim() : string.Empty))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var number = Optional(Value(numberColumn));
            var name = Optional(Value("Name"));
            var company = Optional(Value("Company"));
            result.Add(new(fileName, licenseType, number, name, company,
                ParseDate(Value("First Issuance Date"), fileName, sourceRow),
                ParseDate(Value("Expiration Date"), fileName, sourceRow),
                Optional(Value("Address")), Optional(Value("City")), Optional(Value("State")), Optional(Value("Zip Code")),
                sourceFields));
        }
        return result;
    }

    private static List<RegulatoryLicenseeSource> Deduplicate(IReadOnlyList<NevadaNredSourceRow> rows)
    {
        var byIdentity = new Dictionary<string, RegulatoryLicenseeSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row.LicenseType == "Homeowners Association" || row.LicenseNumber is null || row.Name is null
                || row.LicenseNumber.Equals("SAME AS MASTER", StringComparison.OrdinalIgnoreCase))
                continue;
            if (row.LicenseNumber.Length > 40 || row.Name.Length > 160 || row.LicenseType.Length > 40
                || row.Company?.Length > 160)
                throw new InvalidDataException($"Nevada {row.LicenseType} data exceeds the LMS field limits.");

            var key = $"{row.LicenseType}\u001f{row.LicenseNumber}";
            var candidate = new RegulatoryLicenseeSource(row.LicenseNumber, row.Name, row.LicenseType,
                row.Company, row.FirstIssuedDate, row.ExpirationDate, row.Address, row.City, row.StateCode, row.Zip);
            if (!byIdentity.TryGetValue(key, out var existing))
            {
                byIdentity.Add(key, candidate);
                continue;
            }

            var dateComparison = Nullable.Compare(candidate.ExpirationDate, existing.ExpirationDate);
            if (dateComparison > 0)
            {
                byIdentity[key] = candidate;
                continue;
            }
            if (dateComparison < 0)
                continue;
            if (candidate.Name != existing.Name || candidate.FirstIssuedDate != existing.FirstIssuedDate
                || candidate.Company != existing.Company)
                throw new InvalidDataException($"Nevada {row.LicenseType} has conflicting duplicate license '{row.LicenseNumber}'.");
        }
        return byIdentity.Values.ToList();
    }

    private static string[] ReadRow(XElement row, IReadOnlyList<string> sharedStrings)
    {
        var cells = new Dictionary<int, string>();
        foreach (var cell in row.Elements(SpreadsheetNamespace + "c"))
        {
            var reference = cell.Attribute("r")?.Value
                ?? throw new InvalidDataException("A Nevada workbook cell has no reference.");
            var columnIndex = GetColumnIndex(reference);
            var type = cell.Attribute("t")?.Value;
            var value = type == "inlineStr"
                ? string.Concat(cell.Descendants(SpreadsheetNamespace + "t").Select(text => text.Value))
                : cell.Element(SpreadsheetNamespace + "v")?.Value ?? string.Empty;
            if (type == "s")
            {
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || index < 0 || index >= sharedStrings.Count)
                    throw new InvalidDataException($"Nevada workbook cell '{reference}' has an invalid shared string.");
                value = sharedStrings[index];
            }
            cells[columnIndex] = value;
        }

        if (cells.Count == 0)
            return [];
        var values = Enumerable.Repeat(string.Empty, cells.Keys.Max() + 1).ToArray();
        foreach (var (index, value) in cells)
            values[index] = value;
        return values;
    }

    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        var entry = archive.GetEntry("xl/sharedStrings.xml");
        if (entry is null)
            return [];
        using var stream = entry.Open();
        var document = XDocument.Load(stream);
        return document.Root?.Elements(SpreadsheetNamespace + "si")
            .Select(item => string.Concat(item.Descendants(SpreadsheetNamespace + "t").Select(text => text.Value)))
            .ToList() ?? throw new InvalidDataException("Nevada workbook shared strings are invalid.");
    }

    private static int GetColumnIndex(string reference)
    {
        var index = 0;
        var found = false;
        foreach (var character in reference)
        {
            var upper = char.ToUpperInvariant(character);
            if (upper is < 'A' or > 'Z')
                break;
            found = true;
            index = checked(index * 26 + upper - 'A' + 1);
        }
        if (!found)
            throw new InvalidDataException($"Nevada workbook cell reference '{reference}' is invalid.");
        return index - 1;
    }

    private static DateOnly? ParseDate(string value, string fileName, XElement row)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Equals("N/A", StringComparison.OrdinalIgnoreCase))
            return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial))
        {
            try
            {
                return DateOnly.FromDateTime(DateTime.FromOADate(serial));
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"Nevada workbook '{fileName}' has an invalid date at row {row.Attribute("r")?.Value}.", exception);
            }
        }
        if (DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        throw new InvalidDataException($"Nevada workbook '{fileName}' has an invalid date '{value}' at row {row.Attribute("r")?.Value}.");
    }

    private static string? Optional(string value) =>
        string.IsNullOrWhiteSpace(value) || value.Equals("N/A", StringComparison.OrdinalIgnoreCase) ? null : value.Trim();

    private sealed record NevadaNredSourceRow(
        string SourceFile,
        string LicenseType,
        string? LicenseNumber,
        string? Name,
        string? Company,
        DateOnly? FirstIssuedDate,
        DateOnly? ExpirationDate,
        string? Address,
        string? City,
        string? StateCode,
        string? Zip,
        IReadOnlyDictionary<string, string> SourceFields);

    private sealed record RegulatoryLicenseeSource(
        string LicenseNumber,
        string Name,
        string LicenseType,
        string? Company,
        DateOnly? FirstIssuedDate,
        DateOnly? ExpirationDate,
        string? Address,
        string? City,
        string? StateCode,
        string? Zip);

    private sealed record NevadaNredFirm(
        string LicenseNumber, string LegalName, string? Address, string? BrokerName, string Industry);

    private sealed record NevadaNredFirmLink(int Firm, int Licensee, bool IsBroker);

    private sealed record NevadaNredFirms(
        IReadOnlyList<NevadaNredFirm> Firms, IReadOnlyList<NevadaNredFirmLink> Links, int Unlinked);
}
