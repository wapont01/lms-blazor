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

/// <summary>One results-grid row. The grid prints the office name in the Last column for office licenses.</summary>
public sealed record SouthCarolinaLlrRow(string LicenseNumber, string Cdi, string Last, string First, string Middle,
    string City, string Type)
{
    public string Key => LicenseNumber + "|" + Cdi + "|" + Type;
}
public sealed record SouthCarolinaLlrResults(int Advertised, int Page, IReadOnlyList<SouthCarolinaLlrRow> Rows);
/// <summary>A Rec2 link on a details page; <paramref name="Note"/> is the text printed after it (e.g. an expiration).</summary>
public sealed record SouthCarolinaLlrLink(string LicenseNumber, string Cdi, string Name, string? Note);
public sealed record SouthCarolinaLlrDetail(string Name, string? Address, IReadOnlyDictionary<string, string> Fields,
    SouthCarolinaLlrLink? Office, IReadOnlyList<SouthCarolinaLlrLink> Related, string? CredentialId)
{
    public string? Field(string label) => Fields.TryGetValue(label, out var value) && value.Length > 0 ? value : null;
}
/// <summary>Board public action history rows (empty when the board prints "No Orders Found").</summary>
public sealed record SouthCarolinaLlrOrders(IReadOnlyList<string[]> Rows);
/// <summary>What the admin's browser fetched for one grid row; <paramref name="Error"/> explains a failed fetch.</summary>
public sealed record SouthCarolinaLlrDetailCapture(string LicenseNumber, string Cdi, string? DetailHtml,
    string? OrdersHtml, string? Error);
/// <summary>One results page of a last-name prefix search plus every row's details, as saved at a checkpoint.</summary>
public sealed record SouthCarolinaLlrPageCapture(string Prefix, int Page, int Advertised, DateTime CapturedAtUtc,
    string ResultsHtml, SouthCarolinaLlrDetailCapture[] Details);
public sealed record SouthCarolinaLlrPrefixPage(int Number, string File, long Bytes, string Sha256);
public sealed record SouthCarolinaLlrPrefix(string Prefix, int Advertised, SouthCarolinaLlrPrefixPage[] Pages);
/// <summary><paramref name="Links"/> is the gap pass: linked records that no prefix search returned.</summary>
public sealed record SouthCarolinaLlrManifest(DateTime CapturedAtUtc, SouthCarolinaLlrPrefix[] Prefixes,
    SouthCarolinaLlrPrefixPage? Links = null);
/// <summary>A details page opened from another record's link because no prefix search returned that license.</summary>
public sealed record SouthCarolinaLlrLinkCapture(string LicenseNumber, string Cdi, string Name, DateTime CapturedAtUtc,
    string? DetailHtml, string? OrdersHtml, string? Error);
/// <summary>
/// <paramref name="DetailIssue"/> notes a details page or action history that could not be captured; the grid row is
/// still imported. <paramref name="HoldReason"/> keeps a row out of the roster for review.
/// </summary>
public sealed record SouthCarolinaLlrRecord(SouthCarolinaLlrRow Row, string Prefix, int Page,
    SouthCarolinaLlrDetail? Detail, SouthCarolinaLlrOrders? Orders, string? DetailIssue, string? HoldReason);
public sealed record SouthCarolinaLlrCheckedPage(SouthCarolinaLlrResults Results,
    IReadOnlyList<SouthCarolinaLlrRecord> Records);
public sealed record SouthCarolinaLlrArchive(string Hash, DateTime CapturedAtUtc,
    IReadOnlyList<SouthCarolinaLlrRecord> Records, int CollapsedRepeats);

/// <summary>
/// Assisted South Carolina LLR Real Estate Commission capture. The administrator presses Find in their own browser
/// for each last-name prefix (0-9 and AA-ZZ, all license types including offices and inactive licenses); a browser
/// extension then walks every results page and saves each row's details page and board public action history.
/// </summary>
public sealed class SouthCarolinaLlrLiveCapture(ApplicationDbContext db)
{
    public const string State = SouthCarolinaLlrBulkImportService.State;
    public const string SourcePage = SouthCarolinaLlrBulkImportService.SourcePage;
    public const string ParserVersion = "sc-llr-assist-v1";
    public const string CaptureFileName = "south-carolina-llr-capture.zip";
    public const string LinksFile = "links.json";
    public const string LinkedPrefix = "links";
    public const int PageSize = 25;
    private const long ArchiveLimit = 2L * 1024 * 1024 * 1024;
    private const long EntryLimit = 16L * 1024 * 1024;
    private const long ExpandedLimit = 8L * 1024 * 1024 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private const RegexOptions Html = RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Summary = new(@"lbl_results""[^>]*>\s*Your search returned:\s*([0-9,]+)\s*record",
        Html, RegexTimeout);
    private static readonly Regex Row = new(@"<tr\b[^>]*>(.*?)</tr>", Html, RegexTimeout);
    private static readonly Regex Cell = new(@"<t([dh])\b[^>]*>(.*?)</t\1>", Html, RegexTimeout);
    private static readonly Regex Rec2 = new(
        @"Rec2\.aspx\?cdi=([0-9]*)&(?:amp;)?LicNum=([^&'""]+)&(?:amp;)?Name=([^'""]*)", Html, RegexTimeout);
    private static readonly Regex CurrentPage = new(@"<span>\s*([0-9]+)\s*</span>", Html, RegexTimeout);
    private static readonly Regex Field = new(@"<b>\s*([^<:]+?)\s*:\s*</b>(.*?)(?=<br\s*/?>\s*<b>|<br\s*/?>\s*<br|$)",
        Html, RegexTimeout);
    private static readonly Regex Anchor = new(
        @"<a\b[^>]*href=""[^""]*Rec2\.aspx\?cdi=([0-9]*)&(?:amp;)?LicNum=([^&""]+)[^""]*""[^>]*>(.*?)</a>([^<]*)",
        Html, RegexTimeout);
    private static readonly Regex Credential = new(@"CredentialIdnt=([0-9]+)", Html, RegexTimeout);
    private static readonly Regex Tag = new(@"<[^>]*>", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Space = new(@"\s+", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly string[] Header = ["Lic #", "Last", "First", "Middle", "City", "Type"];
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // Declared before Prefixes: static fields initialize in source order.
    private static readonly HashSet<char> SingleLetterSearches = ['E', 'I', 'N', 'O', 'Q', 'U', 'V', 'X', 'Y', 'Z'];

    /// <summary>
    /// Every campaign search: each uncommon first letter as one search, every two-letter last-name prefix of the other
    /// letters, then office and last names starting with a digit. Two-letter prefixes return complete, uncapped
    /// results (WI = 3,047 records). A single common letter ("A") stalled the site, so only letters well under half
    /// of A's share of surnames are searched whole; each Find then covers 26 prefixes, cutting reCAPTCHA checks.
    /// </summary>
    public static IReadOnlyList<string> Prefixes { get; } =
    [
        .. from first in Enumerable.Range('A', 26).Select(letter => (char)letter)
           from search in SingleLetterSearches.Contains(first)
               ? [first.ToString()]
               : Enumerable.Range('A', 26).Select(second => $"{first}{(char)second}")
           select search,
        .. Enumerable.Range(0, 10).Select(digit => digit.ToString(CultureInfo.InvariantCulture))
    ];


    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourcePage }];

    public static bool IsPrefix(string? prefix) => prefix is not null && Prefixes.Contains(prefix, StringComparer.Ordinal);
    public static string PageFile(string prefix, int number) =>
        $"pages/{prefix}/{number.ToString("D4", CultureInfo.InvariantCulture)}.json";
    public static int ExpectedPages(int advertised) => Math.Max(1, (advertised + PageSize - 1) / PageSize);
    public static int ExpectedRows(int advertised, int page) =>
        advertised == 0 ? 0 : page < ExpectedPages(advertised) ? PageSize : advertised - PageSize * (page - 1);
    public static bool IsOffice(string type) => type.Contains("Office", StringComparison.OrdinalIgnoreCase);
    public static bool IsInCharge(string type) => type.Contains("in Charge", StringComparison.OrdinalIgnoreCase);
    public static string BaseType(string type) =>
        type.StartsWith("Inactive ", StringComparison.OrdinalIgnoreCase) ? type["Inactive ".Length..].Trim() : type;

    public static SouthCarolinaLlrResults ParseResults(string html)
    {
        var summary = Summary.Match(html);
        if (!summary.Success) throw new InvalidDataException("South Carolina results summary is missing.");
        var advertised = int.Parse(summary.Groups[1].Value.Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture);
        var start = html.IndexOf("gv_results", StringComparison.Ordinal);
        if (start < 0)
            return advertised == 0 ? new(0, 1, [])
                : throw new InvalidDataException("South Carolina results grid is missing.");
        var end = html.IndexOf("</div>", start, StringComparison.OrdinalIgnoreCase);
        var grid = end < 0 ? html[start..] : html[start..end];
        var rows = new List<SouthCarolinaLlrRow>();
        var page = 1;
        var header = false;
        foreach (Match match in Row.Matches(grid))
        {
            var body = match.Groups[1].Value;
            if (body.Contains("colspan", StringComparison.OrdinalIgnoreCase))
            {
                var current = CurrentPage.Match(body);
                if (current.Success) page = int.Parse(current.Groups[1].Value, CultureInfo.InvariantCulture);
                break;
            }
            var cells = Cell.Matches(body).Select(cell => (Kind: cell.Groups[1].Value, Html: cell.Groups[2].Value)).ToList();
            if (cells.Count > 0 && cells[0].Kind.Equals("h", StringComparison.OrdinalIgnoreCase))
            {
                if (!cells.Select(cell => Text(cell.Html)).SequenceEqual(Header, StringComparer.Ordinal))
                    throw new InvalidDataException("South Carolina results grid has unexpected columns.");
                header = true;
                continue;
            }
            if (cells.Count != Header.Length) throw new InvalidDataException("South Carolina results row is malformed.");
            var link = Rec2.Match(cells[0].Html);
            var number = Text(cells[0].Html);
            if (!link.Success || WebUtility.UrlDecode(link.Groups[2].Value).Trim() != number || number.Length is 0 or > 40)
                throw new InvalidDataException("South Carolina results row has no details link for its license.");
            rows.Add(new(number, link.Groups[1].Value, Text(cells[1].Html), Text(cells[2].Html), Text(cells[3].Html),
                Text(cells[4].Html), Text(cells[5].Html)));
        }
        if (!header) throw new InvalidDataException("South Carolina results grid header is missing.");
        return new(advertised, page, rows);
    }

    public static SouthCarolinaLlrDetail ParseDetail(string html)
    {
        var name = Span(html, "lbl_name") is { Length: > 0 } value ? Text(value)
            : throw new InvalidDataException("South Carolina details page has no name.");
        var info = Span(html, "lbl_info") ?? throw new InvalidDataException("South Carolina details page has no license data.");
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        SouthCarolinaLlrLink? office = null;
        foreach (Match match in Field.Matches(info))
        {
            var label = Text(match.Groups[1].Value);
            if (label.Equals("Board Public Action History", StringComparison.OrdinalIgnoreCase)) continue;
            fields.TryAdd(label, Text(match.Groups[2].Value));
            if (label.Equals("Office", StringComparison.OrdinalIgnoreCase)) office = Links(match.Groups[2].Value).FirstOrDefault();
        }
        if (!fields.ContainsKey("License number"))
            throw new InvalidDataException("South Carolina details page has no license number.");
        var links = html.IndexOf("id=\"lbl_links\"", StringComparison.OrdinalIgnoreCase);
        var related = links < 0 ? [] : Links(html[links..]);
        var address = Span(html, "lbl_add") is { } add ? Text(add) : null;
        return new(name, address is { Length: > 0 } ? address : null, fields, office, related,
            Credential.Match(info) is { Success: true } credential ? credential.Groups[1].Value : null);
    }

    public static SouthCarolinaLlrOrders ParseOrders(string html)
    {
        var start = html.IndexOf("gv_POCred", StringComparison.Ordinal);
        if (start < 0) throw new InvalidDataException("South Carolina public action history table is missing.");
        var end = html.IndexOf("</table>", start, StringComparison.OrdinalIgnoreCase);
        var table = end < 0 ? html[start..] : html[start..end];
        var rows = new List<string[]>();
        foreach (Match match in Row.Matches(table))
        {
            var cells = Cell.Matches(match.Groups[1].Value).ToList();
            if (cells.Count == 0 || cells[0].Groups[1].Value.Equals("h", StringComparison.OrdinalIgnoreCase)) continue;
            var values = cells.Select(cell => Text(cell.Groups[2].Value)).ToArray();
            if (values is ["No Orders Found"]) continue;
            rows.Add(values);
        }
        return new(rows);
    }

    /// <summary>
    /// Checks one saved page against its search: the summary count, the page number, the row count every full or
    /// last page must hold, and a details capture for each row. Details that failed or belong to another license
    /// become a <see cref="SouthCarolinaLlrRecord.DetailIssue"/> rather than rejecting the page.
    /// </summary>
    public static SouthCarolinaLlrCheckedPage CheckPage(SouthCarolinaLlrPageCapture page, string prefix, int number,
        int? advertised = null)
    {
        if (page.Prefix != prefix || page.Page != number)
            throw new InvalidDataException($"South Carolina page {page.Prefix} {page.Page} is not {prefix} {number}.");
        var results = ParseResults(page.ResultsHtml);
        if (results.Advertised != page.Advertised || (advertised is { } expected && expected != results.Advertised))
            throw new InvalidDataException(
                $"South Carolina \"{prefix}\" now returns {results.Advertised:N0} records instead of {advertised ?? page.Advertised:N0}.");
        if (number > ExpectedPages(results.Advertised) || (results.Advertised > 0 && results.Page != number))
            throw new InvalidDataException($"South Carolina \"{prefix}\" shows page {results.Page} instead of {number}.");
        if (results.Rows.Count != ExpectedRows(results.Advertised, number))
            throw new InvalidDataException(
                $"South Carolina \"{prefix}\" page {number} lists {results.Rows.Count} rows instead of {ExpectedRows(results.Advertised, number)}.");
        if (page.Details is null || page.Details.Length != results.Rows.Count)
            throw new InvalidDataException($"South Carolina \"{prefix}\" page {number} is missing row details.");
        var records = new List<SouthCarolinaLlrRecord>(results.Rows.Count);
        for (var index = 0; index < results.Rows.Count; index++)
        {
            var row = results.Rows[index];
            var capture = page.Details[index];
            if (capture.LicenseNumber != row.LicenseNumber || capture.Cdi != row.Cdi)
                throw new InvalidDataException($"South Carolina \"{prefix}\" page {number} details are out of order.");
            SouthCarolinaLlrDetail? detail = null;
            SouthCarolinaLlrOrders? orders = null;
            var issues = new List<string>();
            if (capture.Error is { Length: > 0 } error) issues.Add(error);
            if (capture.DetailHtml is { Length: > 0 } detailHtml)
                try
                {
                    detail = ParseDetail(detailHtml);
                    if (detail.Field("License number") != row.LicenseNumber)
                    {
                        issues.Add($"details page showed license {detail.Field("License number")}");
                        detail = null;
                    }
                }
                catch (InvalidDataException ex) { issues.Add(ex.Message); }
            else if (issues.Count == 0) issues.Add("details page was not captured");
            if (capture.OrdersHtml is { Length: > 0 } ordersHtml)
                try { orders = ParseOrders(ordersHtml); }
                catch (InvalidDataException ex) { issues.Add(ex.Message); }
            else if (detail?.CredentialId is not null) issues.Add("public action history was not captured");
            records.Add(new(row, prefix, number, detail, orders, issues.Count == 0 ? null : string.Join("; ", issues), null));
        }
        return new(results, records);
    }

    public static SouthCarolinaLlrPageCapture ReadPage(byte[] bytes) =>
        JsonSerializer.Deserialize<SouthCarolinaLlrPageCapture>(bytes, JsonOptions)
        ?? throw new InvalidDataException("South Carolina page checkpoint is empty.");

    public static SouthCarolinaLlrLinkCapture[] ReadLinks(byte[] bytes) =>
        JsonSerializer.Deserialize<SouthCarolinaLlrLinkCapture[]>(bytes, JsonOptions)
        ?? throw new InvalidDataException("South Carolina linked records checkpoint is empty.");

    /// <summary>
    /// Office and licensee links on captured details pages whose license no prefix search returned (for example
    /// names starting with punctuation). Each license is listed once, in the order first seen.
    /// </summary>
    public static IReadOnlyList<SouthCarolinaLlrLink> MissingLinks(IEnumerable<SouthCarolinaLlrRecord> records)
    {
        var list = records as IReadOnlyCollection<SouthCarolinaLlrRecord> ?? records.ToList();
        var found = list.Select(record => record.Row.LicenseNumber).ToHashSet(StringComparer.Ordinal);
        var missing = new List<SouthCarolinaLlrLink>();
        foreach (var record in list)
            foreach (var link in (record.Detail?.Office is { } office ? [office] : Array.Empty<SouthCarolinaLlrLink>())
                .Concat(record.Detail?.Related ?? []))
                if (link.LicenseNumber.Length is > 0 and <= 40 && found.Add(link.LicenseNumber))
                    missing.Add(link);
        return missing;
    }

    /// <summary>
    /// Builds a record from a gap-pass details page. The license type and status come from the details page; a
    /// record whose details could not be read is held for review because its license type is unknown.
    /// </summary>
    public static SouthCarolinaLlrRecord LinkedRecord(SouthCarolinaLlrLinkCapture capture)
    {
        SouthCarolinaLlrDetail? detail = null;
        SouthCarolinaLlrOrders? orders = null;
        var issues = new List<string>();
        if (capture.Error is { Length: > 0 } error) issues.Add(error);
        if (capture.DetailHtml is { Length: > 0 } html)
            try
            {
                detail = ParseDetail(html);
                if (detail.Field("License number") != capture.LicenseNumber)
                {
                    issues.Add($"details page showed license {detail.Field("License number")}");
                    detail = null;
                }
            }
            catch (InvalidDataException ex) { issues.Add(ex.Message); }
        else if (issues.Count == 0) issues.Add("details page was not captured");
        if (capture.OrdersHtml is { Length: > 0 } ordersHtml)
            try { orders = ParseOrders(ordersHtml); }
            catch (InvalidDataException ex) { issues.Add(ex.Message); }
        else if (detail?.CredentialId is not null) issues.Add("public action history was not captured");
        var type = detail?.Field("License type") ?? "";
        var row = new SouthCarolinaLlrRow(capture.LicenseNumber, capture.Cdi, detail?.Name ?? capture.Name, "", "", "",
            type);
        return new(row, LinkedPrefix, 0, detail, orders, issues.Count == 0 ? null : string.Join("; ", issues),
            type.Length == 0 ? "Linked record without a readable license type." : null);
    }

    public static async Task<SouthCarolinaLlrArchive> ValidateAsync(string path, CancellationToken ct = default,
        IReadOnlyList<string>? prefixes = null)
    {
        prefixes ??= Prefixes;
        if (new FileInfo(path).Length is <= 0 or > ArchiveLimit)
            throw new InvalidDataException("South Carolina capture ZIP exceeds its size limit.");
        using var zip = ZipFile.OpenRead(path);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entries.TryAdd(entry.FullName, entry) || entry.Length is <= 0 or > EntryLimit)
                throw new InvalidDataException("South Carolina capture contains duplicate, empty or oversized entries.");
            expanded += entry.Length;
            if (expanded > ExpandedLimit) throw new InvalidDataException("South Carolina capture exceeds its expanded size limit.");
        }
        if (!entries.TryGetValue("manifest.json", out var manifestEntry))
            throw new InvalidDataException("South Carolina capture manifest is missing.");
        var manifest = JsonSerializer.Deserialize<SouthCarolinaLlrManifest>(await ReadEntryAsync(manifestEntry, ct), JsonOptions)
            ?? throw new InvalidDataException("South Carolina capture manifest is empty.");
        if (manifest.CapturedAtUtc == default || manifest.CapturedAtUtc > DateTime.UtcNow.AddMinutes(5)
            || manifest.Prefixes is null
            || !manifest.Prefixes.Select(prefix => prefix?.Prefix).SequenceEqual(prefixes, StringComparer.Ordinal))
            throw new InvalidDataException("South Carolina capture must hold exactly one search per required last-name prefix.");
        var referenced = manifest.Prefixes.SelectMany(prefix => prefix.Pages ?? []).Select(page => page?.File)
            .Append("manifest.json").ToList();
        if (manifest.Links is not null) referenced.Add(manifest.Links.File == LinksFile ? LinksFile : null);
        if (referenced.Any(file => file is null) || referenced.Distinct(StringComparer.Ordinal).Count() != entries.Count
            || !referenced.All(file => entries.ContainsKey(file!)))
            throw new InvalidDataException("South Carolina capture manifest does not match its files.");

        var records = new List<SouthCarolinaLlrRecord>();
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var conflicted = new HashSet<string>(StringComparer.Ordinal);
        var collapsed = 0;
        foreach (var prefix in manifest.Prefixes)
        {
            if (prefix.Advertised < 0 || prefix.Pages.Length != ExpectedPages(prefix.Advertised))
                throw new InvalidDataException($"South Carolina \"{prefix.Prefix}\" does not hold every results page.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < prefix.Pages.Length; index++)
            {
                var page = prefix.Pages[index];
                if (page.Number != index + 1 || page.File != PageFile(prefix.Prefix, page.Number))
                    throw new InvalidDataException($"South Carolina \"{prefix.Prefix}\" pages are not numbered consecutively.");
                var bytes = await ReadEntryAsync(entries[page.File], ct);
                if (bytes.LongLength != page.Bytes || Convert.ToHexString(SHA256.HashData(bytes)) != page.Sha256)
                    throw new InvalidDataException("South Carolina results page hash or size mismatch.");
                var checkedPage = CheckPage(ReadPage(bytes), prefix.Prefix, page.Number, prefix.Advertised);
                foreach (var record in checkedPage.Records)
                {
                    if (!seen.Add(record.Row.Key))
                        throw new InvalidDataException(
                            $"South Carolina \"{prefix.Prefix}\" lists license {record.Row.LicenseNumber} twice; results shifted while paging.");
                    if (byKey.TryGetValue(record.Row.Key, out var first))
                    {
                        if (records[first].Row == record.Row)
                        {
                            collapsed++;
                            continue;
                        }
                        conflicted.Add(record.Row.Key);
                    }
                    else byKey[record.Row.Key] = records.Count;
                    records.Add(record);
                }
            }
        }
        var missing = MissingLinks(records);
        if (manifest.Links is null)
        {
            if (missing.Count > 0)
                throw new InvalidDataException(
                    $"South Carolina capture is missing the gap pass for {missing.Count:N0} linked record(s) no search returned.");
        }
        else
        {
            var bytes = await ReadEntryAsync(entries[LinksFile], ct);
            if (bytes.LongLength != manifest.Links.Bytes || Convert.ToHexString(SHA256.HashData(bytes)) != manifest.Links.Sha256)
                throw new InvalidDataException("South Carolina linked records hash or size mismatch.");
            var captures = ReadLinks(bytes);
            if (!captures.Select(capture => capture.LicenseNumber).Order(StringComparer.Ordinal)
                    .SequenceEqual(missing.Select(link => link.LicenseNumber).Order(StringComparer.Ordinal), StringComparer.Ordinal))
                throw new InvalidDataException("South Carolina gap pass does not match the linked records no search returned.");
            records.AddRange(captures.Select(LinkedRecord));
        }
        for (var index = 0; index < records.Count; index++)
            if (conflicted.Contains(records[index].Row.Key))
                records[index] = records[index] with { HoldReason = "Listed under more than one search with different details." };
        await using var file = File.OpenRead(path);
        return new(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)), manifest.CapturedAtUtc, records, collapsed);
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateBulkArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var file = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(file, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing South Carolina acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != CaptureFileName || entries[0].SourceUrl != SourcePage
            || entries[0].Rows <= 0 || entries[0].Bytes <= 0 || entries[0].VerifiedAtUtc == default
            || entries[0].Columns.Count != 1 || !entries[0].Columns.TryGetValue("1", out var count)
            || count != entries[0].Rows)
            throw new InvalidDataException("Invalid South Carolina acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        var archive = await ValidateAsync(path, ct);
        if (new FileInfo(path).Length != entries[0].Bytes
            || !archive.Hash.Equals(entries[0].Sha256, StringComparison.OrdinalIgnoreCase)
            || archive.Records.Count != entries[0].Rows)
            throw new InvalidDataException("South Carolina capture differs from its acquisition manifest.");
        progress?.Invoke(CaptureFileName, archive.Records.Count, entries[0].Bytes);
        return entries;
    }

    public async Task<Guid> ImportAsync(string path, CancellationToken ct = default, Action<long>? staged = null,
        IReadOnlyList<string>? prefixes = null, IReadOnlySet<string>? types = null)
    {
        var archive = await ValidateAsync(path, ct, prefixes);
        var records = types is null ? archive.Records
            : archive.Records.Where(record => types.Contains(BaseType(record.Row.Type))).ToList();
        var selectionKey = types is null ? "" : "|" + string.Join(",", types.Order(StringComparer.Ordinal));
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + archive.Hash + selectionKey)).AsSpan(0, 16));
        var accepted = records.Where(record => record.HoldReason is null).ToList();
        var offices = accepted.Where(record => IsOffice(record.Row.Type))
            .GroupBy(record => record.Row.LicenseNumber, StringComparer.Ordinal)
            .Select(group => group.OrderBy(record => record.Row.Type.StartsWith("Inactive", StringComparison.OrdinalIgnoreCase)).First())
            .ToList();
        var people = accepted.Where(record => !IsOffice(record.Row.Type)).ToList();
        var links = Affiliations(offices, people);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != people.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != offices.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct)                 != records.Count)
                throw new InvalidDataException("Existing South Carolina snapshot conflicts with the validated capture.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
                            staged?.Invoke(records.Count);
            return id;
        }

        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
                        var held = records.Count(record => record.HoldReason is not null);
                        var issues = records.Count(record => record.DetailIssue is not null);
                        var linked = records.Count(record => record.Prefix == LinkedPrefix);
        await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "South Carolina LLR Real Estate Commission license lookup; every license type and status from "
                + $"{Prefixes.Count} admin-verified last-name prefix searches with each record's details page and board "
                + $"public action history; {linked} record(s) opened from other records' links because no search "
                + $"returned them; {offices.Count} office license(s) as firms; {issues} record(s) with missing "
                + $"details kept from the results grid; {held} row(s) held for review",
                SourcePage, ParserVersion, archive.CapturedAtUtc, DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);
        long written = 0;
        foreach (var batch in records.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(record => new object?[]
                {
                    Guid.NewGuid(), id, ++written, record.Row.LicenseNumber, Truncate(record.Row.Type, 120),
                    Truncate(Status(record), 40), SourceJson(record)
                }).ToList(), ct);
            staged?.Invoke(written);
        }
        var personIds = people.Select(_ => Guid.NewGuid()).ToArray();
        var at = 0;
        foreach (var batch in people.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "LicenseIssuedDate", "OriginalLicenseDate", "LicenseRenewalDate",
                    "RelatedLicenseNumber", "RelatedLicenseType", "RelatedLicenseName", "IsRestricted",
                    "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(record => new object?[]
                {
                    personIds[at++], id, State, record.Row.LicenseNumber, Truncate(PersonName(record), 160),
                    Truncate(BaseType(record.Row.Type), 40), Truncate(record.Row.Type, 120),
                    Truncate(BaseType(record.Row.Type), 20), Truncate(Status(record), 40),
                    Date(record.Detail?.Field("Date of Initial Licensure")),
                    Date(record.Detail?.Field("Date of Initial Licensure")), Date(record.Detail?.Field("Expiration")),
                    Truncate(record.Detail?.Office?.LicenseNumber, 40),
                    record.Detail?.Office is null ? null : "Real Estate Office",
                    Truncate(record.Detail?.Office?.Name, 160), false, false, false
                }).ToList(), ct);
        }

        var firmIds = offices.Select(_ => Guid.NewGuid()).ToArray();
        foreach (var batch in offices.Select((office, index) => (office, index)).Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "Address", "QualifyingBrokerName", "Industry"],
                batch.Select(item => new object?[]
                {
                    firmIds[item.index], id, State, item.office.Row.LicenseNumber,
                    Truncate(item.office.Detail?.Name ?? item.office.Row.Last, 200), null,
                    Truncate(Status(item.office), 40), Date(item.office.Detail?.Field("Date of Initial Licensure")),
                    Date(item.office.Detail?.Field("Expiration")),
                    Truncate(item.office.Detail?.Address ?? item.office.Row.City, 500),
                    Truncate(links.Where(link => link.Office == item.index && link.InCharge)
                        .Select(link => PersonName(people[link.Person])).FirstOrDefault(), 160),
                    RegulatoryIndustries.RealEstate
                }).ToList(), ct);
        }
        foreach (var batch in links.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirmLicenseeAffiliations",
                ["Id", "SnapshotId", "FirmId", "LicenseeId", "RelationshipEffectiveDate", "IsBrokerInCharge",
                    "BrokerInChargeName"],
                batch.Select(link => new object?[]
                {
                    Guid.NewGuid(), id, firmIds[link.Office], personIds[link.Person], null, link.InCharge,
                    link.InCharge ? Truncate(PersonName(people[link.Person]), 160) : null
                }).ToList(), ct);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    /// <summary>
    /// Links each licensee to the office its details page names, then adds any other active license an office's
    /// details page lists. Inactive licenses are only linked when their own page names the office.
    /// </summary>
    public static IReadOnlyList<(int Office, int Person, bool InCharge)> Affiliations(
        IReadOnlyList<SouthCarolinaLlrRecord> offices, IReadOnlyList<SouthCarolinaLlrRecord> people)
    {
        var officeByNumber = offices.Select((office, index) => (office, index))
            .ToDictionary(item => item.office.Row.LicenseNumber, item => item.index, StringComparer.Ordinal);
        var peopleByNumber = people.Select((person, index) => (person, index))
            .ToLookup(item => item.person.Row.LicenseNumber, item => item.index, StringComparer.Ordinal);
        var links = new List<(int Office, int Person, bool InCharge)>();
        var seen = new HashSet<(int, int)>();
        for (var index = 0; index < people.Count; index++)
            if (people[index].Detail?.Office?.LicenseNumber is { } number && officeByNumber.TryGetValue(number, out var office)
                && seen.Add((office, index)))
                links.Add((office, index, IsInCharge(people[index].Row.Type)));
        for (var office = 0; office < offices.Count; office++)
            foreach (var related in offices[office].Detail?.Related ?? [])
                foreach (var person in peopleByNumber[related.LicenseNumber])
                    if (!people[person].Row.Type.StartsWith("Inactive", StringComparison.OrdinalIgnoreCase)
                        && seen.Add((office, person)))
                        links.Add((office, person, IsInCharge(people[person].Row.Type)));
        return links;
    }

    /// <summary>The details status, or a status derived from the license type when the site prints a bare code.</summary>
    public static string Status(SouthCarolinaLlrRecord record)
    {
        var status = record.Detail?.Field("Status");
        if (status is not null && !status.All(char.IsAsciiDigit)) return status;
        if (record.Row.Type.StartsWith("Inactive", StringComparison.OrdinalIgnoreCase)) return "Inactive";
        return status is null ? "Listed" : $"Status code {status}";
    }

    private static string PersonName(SouthCarolinaLlrRecord record) =>
        record.Detail?.Name ?? Space.Replace($"{record.Row.First} {record.Row.Middle} {record.Row.Last}", " ").Trim();

    private static string SourceJson(SouthCarolinaLlrRecord record) => JsonSerializer.Serialize(new
    {
        search_prefix = record.Prefix, page = record.Page, hold_reason = record.HoldReason,
        detail_issue = record.DetailIssue, license_number = record.Row.LicenseNumber, cdi = record.Row.Cdi,
        last = record.Row.Last, first = record.Row.First, middle = record.Row.Middle, city = record.Row.City,
        type = record.Row.Type,
        details = record.Detail is not { } detail ? null : new
        {
            name = detail.Name, address = detail.Address, fields = detail.Fields,
            office = detail.Office, related = detail.Related, credential_id = detail.CredentialId
        },
        public_actions = record.Orders?.Rows
    });

    private static DateOnly? Date(string? value) =>
        value is not null && DateOnly.TryParseExact(value, "MM/dd/yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;

    private static string? Truncate(string? value, int length) =>
        value is null ? null : value.Length <= length ? value : value[..length];

    private static string? Span(string html, string id)
    {
        var match = Regex.Match(html, $@"<span\b[^>]*\bid=""{id}""[^>]*>(.*?)</span>", Html, RegexTimeout);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static List<SouthCarolinaLlrLink> Links(string html) =>
        Anchor.Matches(html).Select(match => new SouthCarolinaLlrLink(
            WebUtility.UrlDecode(match.Groups[2].Value).Trim(), match.Groups[1].Value, Text(match.Groups[3].Value),
            Text(match.Groups[4].Value) is { Length: > 0 } note ? note : null)).ToList();

    private static string Text(string html) =>
        Space.Replace(WebUtility.HtmlDecode(Tag.Replace(html, " ")).Replace('\u00a0', ' '), " ").Trim();

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        await using var stream = entry.Open();
        using var buffer = new MemoryStream((int)entry.Length);
        await stream.CopyToAsync(buffer, ct);
        if (buffer.Length != entry.Length) throw new InvalidDataException("South Carolina capture entry is truncated.");
        return buffer.ToArray();
    }
}
