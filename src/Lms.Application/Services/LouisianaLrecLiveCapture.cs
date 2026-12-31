using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lms.Application.Services;

public sealed record LouisianaLrecPart(string File, int Records, long Bytes, string Sha256);
public sealed record LouisianaLrecDeferred(string Key, string Reason);
/// <summary>
/// <see cref="Zips"/> and <see cref="NumberRanges"/> (inclusive) declare every query the capture must contain.
/// </summary>
public sealed record LouisianaLrecManifest(DateTime CapturedAtUtc, string[] Zips, long[][] NumberRanges,
    LouisianaLrecPart[] Queries, LouisianaLrecPart[] Profiles, LouisianaLrecDeferred[] Deferred,
    LouisianaLrecPart[]? Education = null, LouisianaLrecPart[]? History = null);
/// <summary>One continuing-education class; a class applied to several years lists one credit per year.</summary>
public sealed record LouisianaLrecCourse(DateOnly? Date, string Course, string? Provider, string? Method, string? Hours,
    LouisianaLrecCredit[] Credits);
public sealed record LouisianaLrecCredit(string Year, string Hours);
/// <summary>One prior or current supervision/brokerage relationship from the licensee's history page.</summary>
public sealed record LouisianaLrecBrokerage(string Name, string Account, DateOnly? Start, DateOnly? End);
/// <summary>One result row: from the account search, the "near me" search or a profile's supervision table.</summary>
public sealed record LouisianaLrecListing(string Key, string Account, string Name, string? AccountType, bool NotActive);
public sealed record LouisianaLrecSupervision(string Key, string Account, string Name, DateOnly? Effective,
    DateOnly? Expires, string Status);
public sealed record LouisianaLrecRecord(string Key, string Account, string AccountType, string Kind, string Name,
    string? Aka, string Status, bool NotValid, DateOnly? Issued, DateOnly? Expires, string? Address, string? City,
    string? Phone, string? Email, string? SupervisorKey, string? SupervisorName, string? SupervisorRole,
    LouisianaLrecSupervision[] Supervision, string? Deferred, string? HoldReason)
{
    /// <summary>Null when the profile links no education page or the page was not captured.</summary>
    public LouisianaLrecCourse[]? Education { get; init; }
    public LouisianaLrecBrokerage[]? History { get; init; }
}
public sealed record LouisianaLrecArchive(string Hash, DateTime CapturedAtUtc, IReadOnlyList<LouisianaLrecRecord> Records,
    int Queries, int CappedQueries);

/// <summary>
/// Live Louisiana LREC capture: statewide "license near me" searches per ZIP and an account-number scan discover
/// every license key; each key's public profile, supervisor/sponsor and supervision table are then captured.
/// </summary>
public sealed class LouisianaLrecLiveCapture(ApplicationDbContext db)
{
    public const string State = LouisianaLrecBulkImportService.State;
    public const string SourcePage = "https://portal.lrec.gov/public/search";
    public const string BaseUrl = "https://portal.lrec.gov";
    public const string ParserVersion = "louisiana-lrec-live-v1";
    public const string CaptureFileName = "louisiana-lrec-live.zip";
    public const string Individual = "individual";
    public const string Firm = "firm";
    public const string Branch = "branch";
    public const string Unknown = "unknown";
    public const string Sponsor = "Current Sponsor";
    public const string Supervisor = "Current Supervisor";
    public const string BranchOfficeKind = "Branch office";
    public const int NearMeCap = 500;
    public const string StatewideZip = "70809";
    public const int StatewideRadius = 1000;
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourcePage }];
    /// <summary>"Near me" license definitions: individuals and companies per ZIP; branches and time shares statewide.</summary>
    public static IReadOnlyList<(int Id, string AccountType, bool PerZip)> NearTypes { get; } =
    [
        (3, "Salesperson", true), (2, "Broker", true), (54, "Associate Broker", true), (42, "Broker Company", true),
        (43, "Broker Branch", false), (11, "Time Share Developer", false)
    ];
    private static readonly Dictionary<string, string> Kinds = new(StringComparer.Ordinal)
    {
        ["Salesperson"] = Individual, ["Broker"] = Individual, ["Associate Broker"] = Individual,
        ["Broker Company"] = Firm, ["Time Share Developer"] = Firm, ["Broker Branch"] = Branch
    };
    private static readonly HashSet<string> KnownLabels = new(StringComparer.Ordinal)
    {
        "Name", "Address", "Phone", "Email", "Account Type", "Status", "License #", "First Issued Date",
        "Expiration Date", "Education"
    };
    private const int EntryLimit = 128 * 1024 * 1024;
    private const long ArchiveLimit = 4L * 1024 * 1024 * 1024;
    private const long ExpandedLimit = 16L * 1024 * 1024 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex EducationLink = new(@"LRECEducationListing/\?key='([^']+)'", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex HistoryLink = new(@"LRECBrokerageHistory/\?key='([^']+)'", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex KeyCall = new(@"ShowAccountDetails\(\s*'([^']+)'\s*\)", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex Anchor = new(@"<a\s[^>]*ShowAccountDetails\(\s*'([^']+)'\s*\)[^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.Singleline, RegexTimeout);
    private static readonly Regex Row = new(@"<tr[^>]*>(.*?)</tr>", RegexOptions.Compiled | RegexOptions.Singleline, RegexTimeout);
    private static readonly Regex Cell = new(@"<td[^>]*>(.*?)</td>", RegexOptions.Compiled | RegexOptions.Singleline, RegexTimeout);
    private static readonly Regex Fieldset = new(@"<fieldset>\s*<legend>\s*(.*?)\s*</legend>(.*?)</fieldset>",
        RegexOptions.Compiled | RegexOptions.Singleline, RegexTimeout);
    private static readonly Regex Field = new(
        @"<div class=""display-label"">\s*(.*?)\s*</div>\s*<div class=""display-field"">(.*?)</div>",
        RegexOptions.Compiled | RegexOptions.Singleline, RegexTimeout);
    private static readonly Regex Break = new(@"<br\s*/?>", RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex Tag = new(@"<[^>]*>", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex Space = new(@"\s+", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex AccountDigits = new(@"^[A-Z]+\.0*(\d{1,12})", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex OldBranch = new(@"^(BROK\.\d+\.[A-Z])\d+-BRNC$", RegexOptions.Compiled, RegexTimeout);

    public static string NearQuery(int typeId, string zip, int radius) =>
        $"near:{typeId.ToString(CultureInfo.InvariantCulture)}:{zip}:{radius.ToString(CultureInfo.InvariantCulture)}";
    public static string NumberQuery(long number) => "number:" + number.ToString(CultureInfo.InvariantCulture);
    public static string QueryPartFile(int index) => $"queries/part-{index.ToString("D5", CultureInfo.InvariantCulture)}.jsonl";
    public static string ProfilePartFile(int index) => $"profiles/part-{index.ToString("D5", CultureInfo.InvariantCulture)}.jsonl";
    public static string EducationPartFile(int index) => $"education/part-{index.ToString("D5", CultureInfo.InvariantCulture)}.jsonl";
    public static string HistoryPartFile(int index) => $"history/part-{index.ToString("D5", CultureInfo.InvariantCulture)}.jsonl";
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string EducationUrl(string key) =>
        $"{BaseUrl}/Public/LRECEducationListing/?key='{Uri.EscapeDataString(key)}'";
    public static string HistoryUrl(string key) =>
        $"{BaseUrl}/Public/LRECBrokerageHistory/?key='{Uri.EscapeDataString(key)}'";

    /// <summary>Whether a profile links its own education and supervision/brokerage history pages.</summary>
    public static (bool Education, bool History) Extras(string key, string html) =>
        (EducationLink.Matches(html).Any(link => CanonicalKey(link.Groups[1].Value) == key),
            HistoryLink.Matches(html).Any(link => CanonicalKey(link.Groups[1].Value) == key));

    public static LouisianaLrecCourse[] ParseEducation(string html)
    {
        var courses = new List<LouisianaLrecCourse>();
        foreach (var cells in ExtraRows(html, "Education Listing for", "<th>Class Date</th>"))
            switch (cells.Length)
            {
                case 6:
                    var lines = Break.Split(cells[1]).Select(Clean).Where(line => line.Length > 0).ToArray();
                    if (lines.Length == 0) throw new InvalidDataException("Louisiana education row has no course.");
                    courses.Add(new(Date(Clean(cells[0]), "class date", []), lines[0],
                        lines.Length > 1 ? string.Join(" ", lines.Skip(1)) : null, NullIfEmpty(Clean(cells[2])),
                        NullIfEmpty(Clean(cells[3])), [new(Clean(cells[4]), Clean(cells[5]))]));
                    break;
                // Further years a multi-year class applies to.
                case 2 when courses.Count > 0:
                    courses[^1] = courses[^1] with { Credits = [.. courses[^1].Credits, new(Clean(cells[0]), Clean(cells[1]))] };
                    break;
                default:
                    throw new InvalidDataException("Louisiana education row has an unexpected layout.");
            }
        return courses.ToArray();
    }

    public static LouisianaLrecBrokerage[] ParseHistory(string html) =>
        ExtraRows(html, "Brokerage Listing for", "<th>Brokerage</th>").Select(cells => cells.Length == 4
            ? new LouisianaLrecBrokerage(Clean(cells[0]), NormalizeAccount(cells[1]), Date(Clean(cells[2]), "start date", []),
                Date(Clean(cells[3]), "end date", []))
            : throw new InvalidDataException("Louisiana brokerage history row has an unexpected layout.")).ToArray();

    private static IEnumerable<string[]> ExtraRows(string html, string heading, string header)
    {
        if (!html.Contains(heading, StringComparison.Ordinal))
            throw new InvalidDataException($"Louisiana page is not a '{heading}' page.");
        var start = html.IndexOf(header, StringComparison.Ordinal);
        if (start < 0) return [];
        var body = html.IndexOf("<tbody>", start, StringComparison.Ordinal);
        var end = body < 0 ? -1 : html.IndexOf("</tbody>", body, StringComparison.Ordinal);
        if (end < 0) throw new InvalidDataException($"Louisiana '{heading}' page has an incomplete table.");
        return Row.Matches(html[body..end])
            .Select(row => Cell.Matches(row.Groups[1].Value).Select(cell => cell.Groups[1].Value).ToArray()).ToList();
    }

    /// <summary>Keys are published URL-encoded with varying escape casing; compare them decoded.</summary>
    public static string CanonicalKey(string key) => Uri.UnescapeDataString(key.Trim());
    public static string ProfileUrl(string key) =>
        $"{BaseUrl}/Public/_ShowAccountDetails/?key={Uri.EscapeDataString(key)}&Source=Search";

    /// <summary>Every query the manifest declares, in collection order.</summary>
    public static IEnumerable<string> ExpectedQueries(IEnumerable<string> zips, IEnumerable<long[]> ranges)
    {
        var zipList = zips.ToList();
        foreach (var (id, _, perZip) in NearTypes)
            if (perZip)
                foreach (var zip in zipList) yield return NearQuery(id, zip, 0);
            else yield return NearQuery(id, StatewideZip, StatewideRadius);
        foreach (var range in ranges)
            for (var number = range[0]; number <= range[1]; number++) yield return NumberQuery(number);
    }

    public static string? NearAccountType(string query)
    {
        var parts = query.Split(':');
        return parts.Length == 4 && parts[0] == "near" && int.TryParse(parts[1], CultureInfo.InvariantCulture, out var id)
            ? NearTypes.FirstOrDefault(type => type.Id == id).AccountType : null;
    }

    /// <summary>The numeric part of an account ("SALE.09164-ACT" is 9164), used to plan the number scan.</summary>
    public static long? AccountNumber(string account)
    {
        var match = AccountDigits.Match(account);
        return match.Success && long.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var number)
            ? number : null;
    }

    public static string NormalizeAccount(string text) => Space.Replace(Clean(text), "");

    /// <summary>Plain text of an HTML fragment: decoded, tags removed, whitespace collapsed.</summary>
    public static string Clean(string html) =>
        Space.Replace(WebUtility.HtmlDecode(Tag.Replace(html, " ")).Replace('\u2011', '-').Replace('\u00a0', ' '), " ").Trim();

    /// <summary>Parses an account-search or "near me" result page; every account link must yield one row.</summary>
    public static LouisianaLrecListing[] ParseListing(string html, string? accountType = null)
    {
        if (html.Contains("No results found for search criteria.", StringComparison.Ordinal) && !KeyCall.IsMatch(html))
            return [];
        var start = html.IndexOf("id=\"AccountSearchTable\"", StringComparison.Ordinal);
        var body = start < 0 ? -1 : html.IndexOf("<tbody>", start, StringComparison.Ordinal);
        var end = body < 0 ? -1 : html.IndexOf("</tbody>", body, StringComparison.Ordinal);
        if (end < 0) throw new InvalidDataException("Louisiana result page has no result table.");
        var nearMe = html.IndexOf("<th>Distance</th>", start, StringComparison.Ordinal) is var distance
            && distance > 0 && distance < body;
        var rows = new List<LouisianaLrecListing>();
        foreach (Match row in Row.Matches(html[body..end]))
        {
            var cells = Cell.Matches(row.Groups[1].Value).Select(cell => cell.Groups[1].Value).ToArray();
            var link = cells.Length == 0 ? Match.Empty : Anchor.Match(cells[0]);
            if (cells.Length != (nearMe ? 4 : 3) || !link.Success)
                throw new InvalidDataException("Louisiana result row has an unexpected layout.");
            var notActive = cells[0].Contains("License Not Active", StringComparison.Ordinal);
            var name = nearMe ? Clean(cells[1]) : Clean(Break.Split(cells[2])[0]);
            rows.Add(new(CanonicalKey(link.Groups[1].Value), NormalizeAccount(link.Groups[2].Value), name,
                nearMe ? accountType : Clean(cells[1]), notActive));
        }
        if (rows.Count != KeyCall.Matches(html).Count || rows.Any(row => row.Key.Length == 0 || row.Account.Length == 0))
            throw new InvalidDataException("Louisiana result page has account links outside complete rows.");
        return rows.ToArray();
    }

    /// <summary>
    /// Parses one public profile. Pages that are not profiles throw; unexpected but well-formed content is kept and
    /// marked for review through <see cref="LouisianaLrecRecord.HoldReason"/>.
    /// </summary>
    public static LouisianaLrecRecord ParseProfile(string key, string html)
    {
        var reasons = new List<string>();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        string? supervisorKey = null, supervisorName = null, supervisorRole = null;
        var supervision = new List<LouisianaLrecSupervision>();
        var links = 0;
        foreach (Match section in Fieldset.Matches(html))
        {
            var legend = Clean(section.Groups[1].Value);
            var content = section.Groups[2].Value;
            switch (legend)
            {
                case "Contact" or "License":
                    foreach (Match field in Field.Matches(content))
                    {
                        var label = Clean(field.Groups[1].Value);
                        if (!fields.TryAdd(label, field.Groups[2].Value)) reasons.Add($"Repeated profile field '{label}'.");
                        else if (!KnownLabels.Contains(label)) reasons.Add($"Unrecognized profile field '{label}'.");
                    }
                    break;
                // Branch profiles label their sponsoring broker plain "Sponsor".
                case Sponsor or Supervisor or "Sponsor":
                    var anchors = Anchor.Matches(content);
                    if (anchors.Count > 1 || supervisorRole is not null)
                        throw new InvalidDataException("Louisiana profile lists more than one supervisor.");
                    supervisorRole = legend == Supervisor ? Supervisor : Sponsor;
                    if (anchors.Count == 1)
                    {
                        supervisorKey = CanonicalKey(anchors[0].Groups[1].Value);
                        supervisorName = Clean(anchors[0].Groups[2].Value);
                        links++;
                    }
                    break;
                case "Current Supervision":
                    var body = content.IndexOf("<tbody>", StringComparison.Ordinal);
                    foreach (Match row in body < 0 ? Enumerable.Empty<Match>() : Row.Matches(content[body..]))
                    {
                        var cells = Cell.Matches(row.Groups[1].Value).Select(cell => cell.Groups[1].Value).ToArray();
                        var link = cells.Length == 0 ? Match.Empty : Anchor.Match(cells[0]);
                        if (cells.Length != 6 || !link.Success)
                            throw new InvalidDataException("Louisiana supervision row has an unexpected layout.");
                        supervision.Add(new(CanonicalKey(link.Groups[1].Value), NormalizeAccount(cells[1]),
                            Clean(link.Groups[2].Value), Date(Clean(cells[2]), "supervision effective date", reasons),
                            Date(Clean(cells[3]), "supervision expiration date", reasons), Clean(cells[4])));
                        links++;
                    }
                    break;
                default:
                    reasons.Add($"Unrecognized profile section '{legend}'.");
                    break;
            }
        }
        if (links != KeyCall.Matches(html).Count)
            throw new InvalidDataException("Louisiana profile has account links outside recognized sections.");
        if (!fields.TryGetValue("Account Type", out var typeHtml) || !fields.TryGetValue("License #", out var accountHtml)
            || !fields.TryGetValue("Name", out var nameHtml) || !fields.TryGetValue("Status", out var statusHtml))
            throw new InvalidDataException("Louisiana profile is missing its name, account type, license or status.");

        var accountType = Clean(typeHtml);
        var baseType = accountType.EndsWith(" - INA", StringComparison.Ordinal) ? accountType[..^6] : accountType;
        var kind = Kinds.GetValueOrDefault(baseType) ?? Unknown;
        if (kind == Unknown) reasons.Add($"Unrecognized account type '{accountType}'.");
        var nameParts = Regex.Split(nameHtml, @"<br\s*/?>\s*AKA:", RegexOptions.IgnoreCase, RegexTimeout);
        var name = Clean(nameParts[0]);
        var aka = nameParts.Length > 1 ? Clean(string.Join(" ", nameParts.Skip(1))) : null;
        var statusEnd = statusHtml.IndexOf("<span", StringComparison.OrdinalIgnoreCase);
        var status = Clean(statusEnd < 0 ? statusHtml : statusHtml[..statusEnd]);
        var notValid = statusHtml.Contains("License Not Valid", StringComparison.Ordinal);
        var account = NormalizeAccount(accountHtml);
        string? address = null, city = null;
        if (fields.TryGetValue("Address", out var addressHtml))
        {
            var lines = Break.Split(addressHtml).Select(Clean).Where(line => line.Length > 0).ToArray();
            address = lines.Length == 0 ? null : string.Join(", ", lines);
            var comma = lines.Length == 0 ? -1 : lines[^1].LastIndexOf(',');
            city = comma > 0 ? lines[^1][..comma].Trim() : null;
        }
        if (account.Length is 0 or > 40) reasons.Add("Missing or overlength license number.");
        if (name.Length == 0 || name.Length > (kind == Individual ? 160 : 200)) reasons.Add("Missing or overlength name.");
        if (status.Length is 0 or > 40) reasons.Add("Missing or overlength status.");
        if (address is { Length: > 500 }) reasons.Add("Overlength address.");
        if (kind == Individual && supervisorRole == Sponsor || kind == Firm && supervisorRole == Supervisor)
            reasons.Add($"Unexpected '{supervisorRole}' section for {accountType}.");
        return new(key, account, accountType, kind, name, aka is { Length: > 0 } ? aka : null, status, notValid,
            Date(Clean(fields.GetValueOrDefault("First Issued Date") ?? ""), "first issued date", reasons),
            Date(Clean(fields.GetValueOrDefault("Expiration Date") ?? ""), "expiration date", reasons),
            address, city, NullIfEmpty(Clean(fields.GetValueOrDefault("Phone") ?? "")),
            NullIfEmpty(Clean(fields.GetValueOrDefault("Email") ?? "")), supervisorKey, supervisorName, supervisorRole,
            supervision.ToArray(), null, reasons.Count == 0 ? null : string.Join(" ", reasons.Distinct()));
    }

    /// <summary>Keys a profile links to, which must also be captured.</summary>
    public static IEnumerable<string> References(LouisianaLrecRecord record) =>
        record.Supervision.Select(row => row.Key).Concat(record.SupervisorKey is { } key ? [key] : []);

    public static string QueryLine(string query, string html) => Line(writer =>
    {
        writer.WriteString("q", query);
        writer.WriteString("fp", Hash(query + "\n" + html));
        writer.WriteString("html", html);
    });

    public static string ProfileLine(string key, string html) => Line(writer =>
    {
        writer.WriteString("key", key);
        writer.WriteString("fp", Hash(key + "\n" + html));
        writer.WriteString("html", html);
    });

    public static (string Query, string Html) ReadQueryLine(string line)
    {
        using var document = JsonDocument.Parse(line);
        var (query, html) = (Text(document.RootElement, "q"), Text(document.RootElement, "html"));
        if (query.Length == 0 || Text(document.RootElement, "fp") != Hash(query + "\n" + html))
            throw new InvalidDataException("Louisiana query line is incomplete or its fingerprint differs.");
        return (query, html);
    }

    public static (string Key, string Html) ReadProfileLine(string line)
    {
        using var document = JsonDocument.Parse(line);
        var (key, html) = (Text(document.RootElement, "key"), Text(document.RootElement, "html"));
        if (key.Length == 0 || key != CanonicalKey(key) || Text(document.RootElement, "fp") != Hash(key + "\n" + html))
            throw new InvalidDataException("Louisiana profile line is incomplete or its fingerprint differs.");
        return (key, html);
    }

    public static async Task<LouisianaLrecArchive> ValidateAsync(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length is <= 0 or > ArchiveLimit)
            throw new InvalidDataException("Louisiana capture ZIP exceeds its size limit.");
        using var zip = ZipFile.OpenRead(path);
        var entries = Entries(zip);
        var manifest = await ReadManifestAsync(entries, ct);

        var expected = ExpectedQueries(manifest.Zips, manifest.NumberRanges).ToHashSet(StringComparer.Ordinal);
        var listings = new Dictionary<string, List<LouisianaLrecListing>>(StringComparer.Ordinal);
        void Listed(LouisianaLrecListing listing)
        {
            if (!listings.TryGetValue(listing.Key, out var known)) listings[listing.Key] = known = [];
            known.Add(listing);
        }
        var queries = 0;
        var capped = 0;
        await foreach (var line in ReadPartsAsync(entries, manifest.Queries, QueryPartFile, ct))
        {
            var (query, html) = ReadQueryLine(line);
            if (!expected.Remove(query))
                throw new InvalidDataException($"Louisiana capture has an undeclared or repeated query '{query}'.");
            var rows = ParseListing(html, NearAccountType(query));
            if (rows.Length > NearMeCap) throw new InvalidDataException("Louisiana result page exceeds the published cap.");
            if (rows.Length == NearMeCap && query.StartsWith("near:", StringComparison.Ordinal)) capped++;
            foreach (var row in rows) Listed(row);
            queries++;
        }
        if (expected.Count > 0)
            throw new InvalidDataException($"Louisiana capture is missing {expected.Count:N0} declared queries.");

        var deferred = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in manifest.Deferred)
            if (item?.Key is not { Length: > 0 } || item.Reason is not { Length: > 0 }
                || item.Key != CanonicalKey(item.Key) || !deferred.TryAdd(item.Key, item.Reason))
                throw new InvalidDataException("Louisiana capture has an invalid deferred profile.");

        var records = new List<LouisianaLrecRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var supervisorNames = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var line in ReadPartsAsync(entries, manifest.Profiles, ProfilePartFile, ct))
        {
            var (key, html) = ReadProfileLine(line);
            if (!seen.Add(key) || deferred.ContainsKey(key))
                throw new InvalidDataException("Louisiana capture has a repeated or deferred profile.");
            var record = ParseProfile(key, html);
            foreach (var row in record.Supervision) Listed(new(row.Key, row.Account, row.Name, null, false));
            if (record.SupervisorKey is { } supervisor) supervisorNames.TryAdd(supervisor, record.SupervisorName ?? "");
            records.Add(record);
        }
        var education = await ReadExtrasAsync(entries, manifest.Education, EducationPartFile, seen, ParseEducation, ct);
        var history = await ReadExtrasAsync(entries, manifest.History, HistoryPartFile, seen, ParseHistory, ct);
        for (var index = 0; index < records.Count; index++)
            records[index] = records[index] with
            {
                Education = education.GetValueOrDefault(records[index].Key),
                History = history.GetValueOrDefault(records[index].Key)
            };
        var referenced = listings.Keys.Concat(supervisorNames.Keys).ToHashSet(StringComparer.Ordinal);
        foreach (var key in referenced)
            if (!seen.Contains(key) && !deferred.ContainsKey(key))
                throw new InvalidDataException("Louisiana capture is missing a referenced profile.");
        if (seen.Concat(deferred.Keys).Any(key => !referenced.Contains(key)))
            throw new InvalidDataException("Louisiana capture has a profile or deferral that no listing references.");

        foreach (var (key, reason) in deferred)
        {
            var evidence = listings.GetValueOrDefault(key);
            var account = evidence?.Select(row => row.Account).FirstOrDefault() ?? "";
            var accountType = evidence?.Select(row => row.AccountType).FirstOrDefault(type => type is not null) ?? "";
            var name = evidence?.Select(row => row.Name).FirstOrDefault() ?? supervisorNames.GetValueOrDefault(key) ?? "";
            records.Add(new(key, account, accountType, Unknown, name, null, "", false, null, null, null, null, null, null,
                null, null, null, [], reason, "Profile deferred for review: " + reason));
        }

        var accountsByKey = records.ToDictionary(record => record.Key, record => record.Account, StringComparer.Ordinal);
        var sharedAccounts = records.Where(record => record.Account.Length > 0)
            .GroupBy(record => record.Account, StringComparer.Ordinal)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            string? reason = null;
            if (sharedAccounts.Contains(record.Account)) reason = "Multiple profiles share this license number.";
            else if (listings.TryGetValue(record.Key, out var evidence)
                && evidence.Any(row => row.Account != accountsByKey[record.Key]))
                reason = "A listing shows another license number for this profile.";
            if (reason is not null) records[index] = record with { HoldReason = Join(record.HoldReason, reason) };
        }
        await using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        return new(hash, manifest.CapturedAtUtc, records, queries, capped);
    }

    /// <summary>Education and history pages belong to captured profiles; each license appears at most once.</summary>
    private static async Task<Dictionary<string, T[]>> ReadExtrasAsync<T>(Dictionary<string, ZipArchiveEntry> entries,
        LouisianaLrecPart[]? parts, Func<int, string> fileName, HashSet<string> profiles, Func<string, T[]> parse,
        CancellationToken ct)
    {
        var pages = new Dictionary<string, T[]>(StringComparer.Ordinal);
        await foreach (var line in ReadPartsAsync(entries, parts ?? [], fileName, ct))
        {
            var (key, html) = ReadProfileLine(line);
            if (!profiles.Contains(key) || !pages.TryAdd(key, parse(html)))
                throw new InvalidDataException("Louisiana capture has a repeated or unreferenced education/history page.");
        }
        return pages;
    }

    private static async Task<LouisianaLrecManifest> ReadManifestAsync(Dictionary<string, ZipArchiveEntry> entries,
        CancellationToken ct)
    {
        if (!entries.TryGetValue("manifest.json", out var entry))
            throw new InvalidDataException("Louisiana capture manifest is missing.");
        var manifest = JsonSerializer.Deserialize<LouisianaLrecManifest>(
                await ReadEntryAsync(entry, 64 * 1024 * 1024, ct), JsonOptions)
            ?? throw new InvalidDataException("Louisiana capture manifest is empty.");
        if (manifest.CapturedAtUtc == default || manifest.CapturedAtUtc > DateTime.UtcNow.AddMinutes(5)
            || manifest.Zips is not { Length: > 0 } || manifest.NumberRanges is null || manifest.Queries is null
            || manifest.Profiles is null || manifest.Deferred is null
            || manifest.Zips.Any(zip => zip is null || !Regex.IsMatch(zip, @"^7[01]\d{3}$", RegexOptions.None, RegexTimeout))
            || manifest.Zips.Distinct(StringComparer.Ordinal).Count() != manifest.Zips.Length
            || manifest.NumberRanges.Any(range => range is not { Length: 2 } || range[0] < 1 || range[1] < range[0])
            || manifest.NumberRanges.OrderBy(range => range[0]).Zip(manifest.NumberRanges.OrderBy(range => range[0]).Skip(1))
                .Any(pair => pair.Second[0] <= pair.First[1]))
            throw new InvalidDataException("Invalid Louisiana capture manifest.");
        var files = manifest.Queries.Select(part => part?.File).Concat(manifest.Profiles.Select(part => part?.File))
            .Concat((manifest.Education ?? []).Select(part => part?.File))
            .Concat((manifest.History ?? []).Select(part => part?.File))
            .Append("manifest.json").ToList();
        if (files.Any(name => name is null) || files.Distinct(StringComparer.Ordinal).Count() != entries.Count
            || !files.All(name => entries.ContainsKey(name!)))
            throw new InvalidDataException("Louisiana capture manifest does not match its files.");
        return manifest;
    }

    private static Dictionary<string, ZipArchiveEntry> Entries(ZipArchive zip)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entries.TryAdd(entry.FullName, entry) || entry.Length is <= 0 or > EntryLimit)
                throw new InvalidDataException("Louisiana capture contains duplicate, empty or oversized entries.");
            expanded += entry.Length;
            if (expanded > ExpandedLimit) throw new InvalidDataException("Louisiana capture exceeds its expanded size limit.");
        }
        return entries;
    }

    private static async IAsyncEnumerable<string> ReadPartsAsync(Dictionary<string, ZipArchiveEntry> entries,
        LouisianaLrecPart[] parts, Func<int, string> fileName,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part.File != fileName(index + 1) || part.Records <= 0)
                throw new InvalidDataException("Louisiana capture parts are not numbered consecutively.");
            var bytes = await ReadEntryAsync(entries[part.File], EntryLimit, ct);
            if (bytes.LongLength != part.Bytes || Convert.ToHexString(SHA256.HashData(bytes)) != part.Sha256)
                throw new InvalidDataException("Louisiana capture part hash or size mismatch.");
            using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true));
            var count = 0;
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0) continue;
                count++;
                yield return line;
            }
            if (count != part.Records) throw new InvalidDataException("Louisiana capture part count differs from its manifest.");
        }
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateBulkArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var file = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(file, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Louisiana acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != CaptureFileName || entries[0].SourceUrl != SourcePage
            || entries[0].Rows <= 0 || entries[0].Bytes <= 0 || entries[0].VerifiedAtUtc == default
            || entries[0].Columns.Count != 1 || !entries[0].Columns.TryGetValue("1", out var count)
            || count != entries[0].Rows)
            throw new InvalidDataException("Invalid Louisiana acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        var archive = await ValidateAsync(path, ct);
        if (new FileInfo(path).Length != entries[0].Bytes
            || !archive.Hash.Equals(entries[0].Sha256, StringComparison.OrdinalIgnoreCase)
            || archive.Records.Count != entries[0].Rows)
            throw new InvalidDataException("Louisiana capture differs from its acquisition manifest.");
        progress?.Invoke(CaptureFileName, archive.Records.Count, entries[0].Bytes);
        return entries;
    }

    public async Task<Guid> ImportAsync(string path, CancellationToken ct = default, Action<long>? staged = null,
        IReadOnlySet<string>? types = null)
    {
        var archive = await ValidateAsync(path, ct);
        var records = types is null ? archive.Records
            : archive.Records.Where(record => types.Contains(record.AccountType)).ToList();
        var selectionKey = types is null ? "" : "|" + string.Join(",", types.Order(StringComparer.Ordinal));
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + archive.Hash + selectionKey)).AsSpan(0, 16));
        var accepted = records.Where(record => record.HoldReason is null).ToList();
        var individuals = accepted.Where(record => record.Kind == Individual).ToList();
        var firms = accepted.Where(record => record.Kind == Firm).ToList();
        var branches = accepted.Where(record => record.Kind == Branch).ToList();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != individuals.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firms.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct)                 != records.Count)
                throw new InvalidDataException("Existing Louisiana snapshot conflicts with the validated capture.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
                            staged?.Invoke(records.Count);
            return id;
        }

        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
        var deferredCount = records.Count(record => record.Deferred is not null);
        await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Louisiana LREC live statewide license search; salespersons, brokers, associate brokers, companies, "
                + $"branches and time-share developers with supervision; {deferredCount} profile(s) deferred for review",
                SourcePage, ParserVersion, archive.CapturedAtUtc, DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);

        var byKey = records.ToDictionary(record => record.Key, StringComparer.Ordinal);
        long rowNumber = 0;
        object?[] SourceRow(LouisianaLrecRecord record, string? html)
        {
            var json = Line(writer =>
            {
                writer.WriteString("key", record.Key);
                writer.WriteString("account_type", record.AccountType);
                writer.WriteString("hold_reason", record.HoldReason);
                writer.WriteString("detail_deferred", record.Deferred);
                writer.WriteString("profile_url", ProfileUrl(record.Key));
                writer.WriteString("profile_html", html);
                if (record.Education is { } courses)
                {
                    writer.WriteString("education_url", EducationUrl(record.Key));
                    writer.WritePropertyName("education");
                    JsonSerializer.Serialize(writer, courses);
                }
                if (record.History is { } history)
                {
                    writer.WriteString("brokerage_history_url", HistoryUrl(record.Key));
                    writer.WritePropertyName("brokerage_history");
                    JsonSerializer.Serialize(writer, history);
                }
            });
            return
            [
                Guid.NewGuid(), id, ++rowNumber, record.Account is { Length: > 0 and <= 40 } account ? account : null,
                Truncate(record.AccountType, 120), record.Status.Length is > 0 and <= 40 ? record.Status : null, json
            ];
        }
        string[] sourceColumns = ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus",
            "SourceRecordJson"];
        using (var zip = ZipFile.OpenRead(path))
        {
            var entries = Entries(zip);
            var manifest = await ReadManifestAsync(entries, ct);
            var batch = new List<object?[]>(200);
            await foreach (var line in ReadPartsAsync(entries, manifest.Profiles, ProfilePartFile, ct))
            {
                var (key, html) = ReadProfileLine(line);
                if (!byKey.TryGetValue(key, out var profiled)) continue;
                batch.Add(SourceRow(profiled, html));
                if (batch.Count < 200) continue;
                await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords", sourceColumns, batch, ct);
                batch.Clear();
                staged?.Invoke(rowNumber);
            }
            batch.AddRange(records.Where(record => record.Deferred is not null).Select(record => SourceRow(record, null)));
            foreach (var chunk in batch.Chunk(200))
                await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords", sourceColumns, chunk.ToList(), ct);
            staged?.Invoke(rowNumber);
        }

        var licenseeIds = individuals.ToDictionary(record => record.Key, _ => Guid.NewGuid(), StringComparer.Ordinal);
        var written = rowNumber;
        foreach (var batch in individuals.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "OriginalLicenseDate", "LicenseRenewalDate",
                    "RelatedLicenseNumber", "RelatedLicenseType", "RelatedLicenseName", "IsRestricted",
                    "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(record =>
                {
                    var supervisor = record.SupervisorKey is { } key ? byKey.GetValueOrDefault(key) : null;
                    var baseType = BaseType(record.AccountType);
                    return new object?[]
                    {
                        licenseeIds[record.Key], id, State, record.Account, record.Name, baseType, record.AccountType,
                        baseType, record.Status, record.Issued, record.Expires,
                        supervisor?.Account is { Length: > 0 and <= 40 } related ? related : null,
                        supervisor?.AccountType is { Length: > 0 and <= 40 } relatedType ? relatedType : null,
                        record.SupervisorName is { Length: > 0 and <= 160 } relatedName ? relatedName : null,
                        Restricted(record.Status), false, baseType is "Broker" or "Associate Broker"
                    };
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        var firmIds = firms.ToDictionary(record => record.Key, _ => Guid.NewGuid(), StringComparer.Ordinal);
        var links = new Dictionary<(Guid Firm, Guid Licensee), (bool Bic, string Name, DateOnly? Effective)>();
        void AddLink(string firmKey, string licenseeKey, bool bic, DateOnly? effective)
        {
            if (!firmIds.TryGetValue(firmKey, out var firm) || !licenseeIds.TryGetValue(licenseeKey, out var licensee)) return;
            links[(firm, licensee)] = links.TryGetValue((firm, licensee), out var known)
                ? (known.Bic || bic, known.Name, known.Effective ?? effective)
                : (bic, byKey[licenseeKey].Name, effective);
        }
        foreach (var firm in firms)
        {
            if (firm.SupervisorRole == Sponsor && firm.SupervisorKey is { } sponsor) AddLink(firm.Key, sponsor, true, null);
            foreach (var row in firm.Supervision) AddLink(firm.Key, row.Key, false, row.Effective);
        }
        foreach (var licensee in individuals)
            foreach (var row in licensee.Supervision)
                AddLink(row.Key, licensee.Key, true, row.Effective);
        var designated = links.Where(link => link.Value.Bic)
            .GroupBy(link => link.Key.Firm).ToDictionary(group => group.Key,
                group => group.Select(link => link.Value.Name).Order(StringComparer.Ordinal).First());

        foreach (var batch in firms.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "Address", "QualifyingBrokerName", "Industry"],
                batch.Select(record => new object?[]
                {
                    firmIds[record.Key], id, State, record.Account, record.Name,
                    record.Aka is { Length: <= 200 } aka && !aka.Equals(record.Name, StringComparison.OrdinalIgnoreCase) ? aka : null,
                    record.Status, record.Issued, record.Expires, record.Address,
                    designated.GetValueOrDefault(firmIds[record.Key]) is { Length: <= 160 } broker ? broker : null,
                    RegulatoryIndustries.RealEstate
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        var firmByAccount = firms.GroupBy(record => record.Account, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal);
        var matcher = new RegulatoryLocationMatcher(firms.Where(record => record.AccountType == "Broker Company")
            .Select(record => new RegulatoryLocationFirm(record.Key, record.Name, record.City,
                record.Status.Equals("Active", StringComparison.OrdinalIgnoreCase))));
        var locations = branches.Select(branch =>
        {
            if (ParentAccount(branch.Account) is { } parent && firmByAccount.TryGetValue(parent, out var owner))
                return (Branch: branch, Firm: (string?)owner, Method: RegulatoryLocationMatchMethods.SourceLink);
            var match = matcher.Match(branch.Name, branch.City);
            return (Branch: branch, Firm: match.FirmLicenseNumber, Method: match.MatchMethod!);
        }).ToList();
        foreach (var batch in locations.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirmLocations",
                ["Id", "SnapshotId", "FirmId", "State", "RegistrationNumber", "Name", "Address", "Kind", "MatchMethod"],
                batch.Select(item => new object?[]
                {
                    Guid.NewGuid(), id, item.Firm is null ? null : firmIds[item.Firm], State, item.Branch.Account,
                    Truncate(item.Branch.Name, 200), item.Branch.Address, BranchOfficeKind, item.Method
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        foreach (var batch in links.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirmLicenseeAffiliations",
                ["Id", "SnapshotId", "FirmId", "LicenseeId", "RelationshipEffectiveDate", "IsBrokerInCharge",
                    "BrokerInChargeName"],
                batch.Select(link => new object?[]
                {
                    Guid.NewGuid(), id, link.Key.Firm, link.Key.Licensee, link.Value.Effective, link.Value.Bic,
                    link.Value.Bic && link.Value.Name.Length <= 160 ? link.Value.Name : null
                }).ToList(), ct);
            staged?.Invoke(written += batch.Length);
        }

        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    /// <summary>Old-style branch accounts carry their company's number: BROK.08097.A01-BRNC belongs to BROK.08097.A-CORP.</summary>
    public static string? ParentAccount(string branchAccount) =>
        OldBranch.Match(branchAccount) is { Success: true } match ? match.Groups[1].Value + "-CORP" : null;

    public static string BaseType(string accountType) =>
        accountType.EndsWith(" - INA", StringComparison.Ordinal) ? accountType[..^6] : accountType;

    private static bool Restricted(string status) =>
        status.Contains("Suspend", StringComparison.OrdinalIgnoreCase)
        || status.Contains("Revok", StringComparison.OrdinalIgnoreCase);

    private static DateOnly? Date(string text, string label, List<string> reasons)
    {
        if (text.Length == 0) return null;
        if (DateOnly.TryParseExact(text, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        reasons.Add($"Invalid {label}.");
        return null;
    }

    private static string Line(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, int limit, CancellationToken ct)
    {
        if (entry.Length is <= 0 || entry.Length > limit)
            throw new InvalidDataException("Louisiana evidence exceeds its size limit.");
        await using var source = entry.Open();
        using var result = new MemoryStream((int)entry.Length);
        await source.CopyToAsync(result, ct);
        if (result.Length != entry.Length) throw new InvalidDataException("Louisiana evidence is truncated.");
        return result.ToArray();
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
    private static string Join(string? first, string second) => first is null ? second : first + " " + second;
    private static string Text(JsonElement row, string field) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}
