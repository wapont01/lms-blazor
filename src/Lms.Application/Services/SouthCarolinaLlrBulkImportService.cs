using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lms.Application.Services;

public sealed class SouthCarolinaLlrBulkImportService(ApplicationDbContext db)
{
    public const string State = "South Carolina";
    public const string ParserVersion = "sc-llr-columbia20-links-v1";
    public const string SourcePage = "https://verify.llronline.com/LicLookup/Rec/Rec.aspx?div=19";
    public static readonly string[] Files =
    [
        "SC LLR Columbia 20 License Types.json",
        "SC LLR Columbia 20 Links 01.json",
        "SC LLR Columbia 20 Links 02.json",
        "SC LLR Columbia 20 Links 03.json"
    ];
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        Files.Select(file => new FloridaBulkFileDefinition(file, file, 1) { SourceUrl = SourcePage }).ToList();

    public static async Task<Capture> ReadAsync(string root, CancellationToken ct = default)
    {
        using var types = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, Files[0]), ct));
        if (!types.RootElement.TryGetProperty("classifications", out var classifications)
            || classifications.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("South Carolina license classifications are invalid.");
        var typesByNumber = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in classifications.EnumerateArray())
            if (item.TryGetProperty("l", out var numberElement) && item.TryGetProperty("t", out var typeElement)
                && numberElement.ValueKind == JsonValueKind.String && typeElement.ValueKind == JsonValueKind.String
                && numberElement.GetString() is { Length: > 0 } number
                && typeElement.GetString() is { Length: > 0 } type)
                typesByNumber.TryAdd(number, type);
        var firms = new Dictionary<string, Firm>();
        var people = new Dictionary<(string Number, string Type), Person>();
        var edges = new HashSet<(string Firm, string Person, string Type)>();
        foreach (var file in Files.Skip(1))
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, file), ct));
            if (document.RootElement.GetProperty("state").GetString() != State
                || !document.RootElement.TryGetProperty("firms", out var sourceFirms)
                || sourceFirms.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"South Carolina capture {file} is invalid.");
            foreach (var source in sourceFirms.EnumerateArray())
            {
                var firm = new Firm(String(source, "l"), String(source, "n"),
                    Optional(source, "s"), Optional(source, "i"));
                firms.TryAdd(firm.Number, firm);
                if (!source.TryGetProperty("r", out var related) || related.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in related.EnumerateArray())
                {
                    var number = String(item, "l");
                    var rawName = String(item, "n");
                    var (name, renewal) = SplitNameDate(rawName);
                    var type = typesByNumber.GetValueOrDefault(number, "Licensee");
                    people.TryAdd((number, type), new(number, name, type, renewal));
                    if (!edges.Add((firm.Number, number, type)))
                        throw new InvalidDataException("Duplicate South Carolina firm/licensee relationship.");
                }
            }
        }
        if (firms.Count == 0 || people.Count == 0 || edges.Count != 102)
            throw new InvalidDataException("South Carolina retained sample coverage is incomplete.");
        return new(firms.Values.ToList(), people.Values.ToList(), edges.ToList());
    }

    public static async Task<long> CheckFileAsync(string root, CancellationToken ct = default)
    {
        var capture = await ReadAsync(root, ct);
        return capture.Firms.Count + capture.People.Count;
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateArchiveAsync(
        string root, CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var stream = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(stream,
            cancellationToken: ct) ?? throw new InvalidDataException("Missing South Carolina acquisition manifest.");
        if (entries.Count != Definitions.Count)
            throw new InvalidDataException("South Carolina archive requires classifications and all three link batches.");
        foreach (var definition in Definitions)
        {
            var entry = entries.SingleOrDefault(row => row.File == definition.RelativePath)
                ?? throw new InvalidDataException($"Missing South Carolina file {definition.Name}.");
            var path = FloridaBulkImportService.ArchiveFile(root, definition.RelativePath);
            await using var file = File.OpenRead(path);
            if (entry.SourceUrl != SourcePage || entry.Bytes <= 0 || entry.Rows <= 0 || entry.VerifiedAtUtc == default
                || file.Length != entry.Bytes
                || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
                    .Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"South Carolina hash/metadata mismatch for {definition.Name}.");
            progress?.Invoke(definition.Name, entry.Rows, entry.Bytes);
        }
        await ReadAsync(root, ct);
        return entries;
    }

    public async Task<Guid> ImportArchiveAsync(string root, CancellationToken ct = default,
        Action<string, long, long>? progress = null, Action<long>? staged = null)
    {
        var entries = await ValidateArchiveAsync(root, ct, progress);
        var capture = await ReadAsync(root, ct);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion
            + string.Concat(entries.Select(entry => entry.Sha256.ToUpperInvariant())))).AsSpan(0, 16));
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
        {
            if (await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != capture.Firms.Count
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != capture.People.Count)
                throw new InvalidDataException("Existing South Carolina snapshot conflicts with validated capture.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            return id;
        }
        db.RegulatoryDataSnapshots.Add(new RegulatoryDataSnapshot
        {
            Id = id, State = State, SourceName = "South Carolina LLR Columbia bounded office capture",
            SourceUrl = SourcePage, ParserVersion = ParserVersion,
            RetrievedAtUtc = new DateTime(2026, 9, 20, 0, 0, 0, DateTimeKind.Utc),
            Status = RegulatorySnapshotStatuses.PendingReview
        });
        var firmIds = capture.Firms.ToDictionary(row => row.Number, _ => Guid.NewGuid());
        var personIds = capture.People.ToDictionary(row => (row.Number, row.Type), _ => Guid.NewGuid());
        foreach (var firm in capture.Firms)
        {
            var (name, address) = SplitFirmAddress(firm.RawName);
            db.RegulatoryFirms.Add(new RegulatoryFirm
            {
                Id = firmIds[firm.Number], SnapshotId = id, State = State, LicenseNumber = firm.Number,
                LegalName = name, Address = address, LicenseStatus = firm.Status,
                LicenseIssuedDate = ParseDate(firm.Issued), Industry = RegulatoryIndustries.RealEstate
            });
        }
        foreach (var person in capture.People)
            db.RegulatoryLicensees.Add(new RegulatoryLicensee
            {
                Id = personIds[(person.Number, person.Type)], SnapshotId = id, State = State,
                LicenseNumber = person.Number, Name = person.Name, LicenseType = person.Type,
                SourceLicenseType = person.Type, LicenseStatus = "Active", LicenseRenewalDate = person.Renewal
            });
        foreach (var edge in capture.Edges)
            db.RegulatoryFirmLicenseeAffiliations.Add(new RegulatoryFirmLicenseeAffiliation
            {
                SnapshotId = id, FirmId = firmIds[edge.Firm], LicenseeId = personIds[(edge.Person, edge.Type)],
                IsBrokerInCharge = edge.Type.Contains("in Charge", StringComparison.OrdinalIgnoreCase)
            });
        await db.SaveChangesAsync(ct);
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        staged?.Invoke(capture.Firms.Count + capture.People.Count);
        return id;
    }

    private static string String(JsonElement element, string property) =>
        element.GetProperty(property).GetString() is { Length: > 0 } value ? value
            : throw new InvalidDataException($"Missing South Carolina field {property}.");
    private static string? Optional(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() : null : null;
    private static DateOnly? ParseDate(string? value) =>
        value is not null && DateOnly.TryParseExact(value, "M/d/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;
    private static (string Name, DateOnly? Renewal) SplitNameDate(string raw)
    {
        var match = System.Text.RegularExpressions.Regex.Match(raw, @"^(?<name>.+?)\s+(?<date>\d{2}/\d{2}/\d{4})$");
        return match.Success ? (match.Groups["name"].Value, ParseDate(match.Groups["date"].Value)) : (raw, null);
    }
    private static (string Name, string? Address) SplitFirmAddress(string raw)
    {
        var match = System.Text.RegularExpressions.Regex.Match(raw,
            @"^(?<name>.+?)\s+(?<address>\d[\w-]*\s.+,\s*SC\s*\d{5}(?:-\d{4})?)$");
        return match.Success ? (match.Groups["name"].Value, match.Groups["address"].Value) : (raw, null);
    }
    public sealed record Firm(string Number, string RawName, string? Status, string? Issued);
    public sealed record Person(string Number, string Name, string Type, DateOnly? Renewal);
    public sealed record Capture(List<Firm> Firms, List<Person> People,
        List<(string Firm, string Person, string Type)> Edges);
}
