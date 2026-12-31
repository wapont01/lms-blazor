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

/// <summary>One saved results page of a personal-name search, exactly as the public query rendered it.</summary>
public sealed record MarylandDllrPage(int Number, int ResultsIndex, int Rows, bool HasNext, string File, long Bytes,
    string Sha256);
/// <summary>A complete last-name search: the advertised result count and every page the site's "Next 50" walked.</summary>
public sealed record MarylandDllrSearch(string LastName, int Advertised, MarylandDllrPage[] Pages);
public sealed record MarylandDllrManifest(DateTime CapturedAtUtc, MarylandDllrSearch[] Searches);
/// <summary>One results row. Restriction text is the bold notice the site prints in place of a broker affiliation.</summary>
public sealed record MarylandDllrListing(string Name, string? TradeName, string[] AddressLines, string City,
    string StateCode, string Zip, DateOnly? Expiration, string Category, string RegistrationNumber,
    bool BranchOfficeManager, bool TeamLeader, string? Restriction, string[] Cells)
{
    /// <summary>
    /// One registration number can carry several licenses (e.g. 5020432 is both a reciprocal broker and a reciprocal
    /// branch office), so a license is the registration number plus its category. A broker's branch offices all share
    /// its registration (5020432 has offices in York and Shrewsbury PA), so branch offices also key on their location.
    /// </summary>
    public string LicenseKey => MarylandDllrLiveCapture.IsBranchOffice(Category)
        ? string.Join("|", [RegistrationNumber, Category, .. AddressLines, City, StateCode, Zip])
        : RegistrationNumber + "|" + Category;
}
public sealed record MarylandDllrParsedPage(string LastName, int Advertised, int ResultsIndex, bool HasNext,
    IReadOnlyList<MarylandDllrListing> Rows);
public sealed record MarylandDllrRecord(MarylandDllrListing Listing, string LastName, int Page, string? HoldReason);
/// <summary>A brokerage named on licensee rows, numbered by its broker's registration.</summary>
public sealed record MarylandDllrFirm(string LicenseNumber, string Name, List<string> OtherNames, string BrokerName,
    string Address);
public sealed record MarylandDllrFirmLink(int Firm, int Listing, bool IsBroker);
/// <summary>
/// Firms derived from licensee rows. Licensees whose trade name has no broker row, or that sit under a trade name with
/// several brokers and match none of their offices, stay unlinked and are counted here.
/// </summary>
public sealed record MarylandDllrFirms(IReadOnlyList<MarylandDllrFirm> Firms, IReadOnlyList<MarylandDllrFirmLink> Links,
    int UnbrokeredTradeNames, int UnbrokeredLicensees, int AmbiguousLicensees);
/// <summary>
/// <paramref name="CrossCheckAdded"/> counts licenses only the trade-name cross-check found;
/// <paramref name="CrossCheckDiffering"/> counts cross-check rows whose license was already listed with other details.
/// </summary>
public sealed record MarylandDllrArchive(string Hash, DateTime CapturedAtUtc, IReadOnlyList<MarylandDllrRecord> Records,
    int CollapsedRepeats, int CrossCheckAdded = 0, int CrossCheckDiffering = 0);

/// <summary>
/// Live Maryland Real Estate Commission public query capture: one human-verified personal-name search per initial
/// letter (A-Z, prefix match) covering every active licensee, walked to the end with the site's own "Next 50" paging.
/// The public query excludes inactive licensees and publishes no per-person detail pages.
/// </summary>
public sealed class MarylandDllrLiveCapture(ApplicationDbContext db)
{
    public const string State = MarylandDllrBulkImportService.State;
    public const string SourcePage =
        "https://www.dllr.state.md.us/cgi-bin/ElectronicLicensing/OP_Search/OP_search.cgi?calling_app=RE::RE_personal_name";
    public const string ParserVersion = "maryland-dllr-live-v2";
    public const string CaptureFileName = "maryland-dllr-live.zip";
    public const int PageSize = 50;
    public const string ActiveStatus = "Active";
    private const long ArchiveLimit = 512L * 1024 * 1024;
    private const long EntryLimit = 8L * 1024 * 1024;
    private const long ExpandedLimit = 2L * 1024 * 1024 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex Title = new(@"Results for Active Licensed Real Estate:\s*([0-9]+)\s*</h3>",
        RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Row = new(@"<tr\b[^>]*>(.*?)</tr>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Cell = new(@"<t([dh])\b[^>]*>(.*?)</t\1>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Bold = new(@"<b>(.*?)</b>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex LineBreak = new(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);
    private static readonly Regex Tag = new(@"<[^>]*>", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Space = new(@"\s+", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Secret = new(
        @"(<input\b[^>]*\bname=""(?:g-recaptcha-response|CGISESSID)""[^>]*\bvalue="")[^""]*("")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly string[] Header =
    [
        "Name", "Trade Name", "Address", "City", "State", "Zip", "Expiration", "Category", "Reg. #",
        "Branch Officer Manager", "Team Leader"
    ];
    // The trade-name search lists brokers only and prints no branch-manager/team-leader columns. Its first page links
    // each trade name to the broker's agents; later "Next 50" pages print the plain "Trade Name" header.
    private static readonly string[] TradeHeader =
    [
        "Name", "Trade Name", "Address", "City", "State", "Zip", "Expiration", "Category", "Reg. #"
    ];
    private static readonly string[] LinkedTradeHeader =
        [.. TradeHeader.Select(cell => cell == "Trade Name" ? "Trade Name (Click on Name to see Agents)" : cell)];
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly string[] ExpirationFormats = ["yyyy-MM-dd", "M/d/yyyy"];

    public const string BusinessPage =
        "https://www.dllr.state.md.us/cgi-bin/ElectronicLicensing/OP_Search/OP_search.cgi?calling_app=RE::RE_business_name";
    /// <summary>Marks a business trade-name search; the site matches the term anywhere in the name (3+ characters).</summary>
    public const string TradePrefix = "trade:";

    public static IReadOnlyList<string> Letters { get; } =
        Enumerable.Range('A', 26).Select(letter => ((char)letter).ToString()).ToArray();
    /// <summary>
    /// Every campaign search: last names starting with A-Z, then a trade-name cross-check over broad terms that only
    /// adds licenses the last-name searches did not list. Trade names match anywhere, so firms starting with a digit
    /// (e.g. "4J REAL ESTATE LLC") are covered; personal last names never start with a digit.
    /// </summary>
    public static IReadOnlyList<string> Searches { get; } =
    [
        .. Letters,
        .. new[] { "REA", "LLC", "INC", "HOM", "PRO" }.Select(term => TradePrefix + term)
    ];

    public static bool IsTrade(string search) => search.StartsWith(TradePrefix, StringComparison.Ordinal);
    public static string SearchTerm(string search) => IsTrade(search) ? search[TradePrefix.Length..] : search;
    public static string SearchUrl(string search) => IsTrade(search) ? BusinessPage : SourcePage;
    public static string SearchField(string search) => IsTrade(search) ? "businessname" : "lastname";
    public static string Describe(string search) =>
        IsTrade(search) ? $"trade name \"{SearchTerm(search)}\"" : $"letter {search}";
    /// <summary>
    /// Identity of a row within one search, used to detect results shifting while paging. The trade-name search may
    /// list one broker once per trade name, so its rows also key on the trade name.
    /// </summary>
    public static string PagingKey(string search, MarylandDllrListing row) =>
        IsTrade(search) ? row.LicenseKey + "|" + row.TradeName : row.LicenseKey;
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(CaptureFileName, CaptureFileName, 1) { SourceUrl = SourcePage }];

    public static string PageFile(string lastName, int number) =>
        $"pages/{FolderName(lastName)}/{number.ToString("D4", CultureInfo.InvariantCulture)}.html";

    public static string FolderName(string search) =>
        IsTrade(search) ? "TRADE-" + SearchTerm(search).ToUpperInvariant().Replace(' ', '_') : search.ToUpperInvariant();

    public static int ExpectedPages(int advertised) => (advertised + PageSize - 1) / PageSize;

    /// <summary>Removes the one-time verification token and the server session id before a page is stored.</summary>
    public static string Scrub(string html) => Secret.Replace(html, "$1REDACTED$2");

    public static MarylandDllrParsedPage ParsePage(string html)
    {
        var title = Title.Match(html);
        if (!title.Success) throw new InvalidDataException("Maryland page is not a results page.");
        var advertised = int.Parse(title.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        var lastName = Hidden(html, "lastname");
        if (lastName.Length == 0 && Hidden(html, "businessname") is { Length: > 0 } business)
            lastName = TradePrefix + business;
        if (lastName.Length == 0) throw new InvalidDataException("Maryland results page does not name its search.");
        if (!int.TryParse(Hidden(html, "results_index"), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            throw new InvalidDataException("Maryland results page has no results index.");
        var hasNext = html.Contains("value=\" Next 50 \"", StringComparison.Ordinal);
        var start = html.IndexOf("<b>Name</b>", title.Index, StringComparison.Ordinal);
        if (start < 0 && advertised == 0 && !hasNext
            && html.Contains("No names were found matching your entry.", StringComparison.Ordinal))
            return new(lastName, 0, index, false, []);
        var tableStart = start < 0 ? -1 : html.LastIndexOf("<table", start, StringComparison.OrdinalIgnoreCase);
        var tableEnd = start < 0 ? -1 : html.IndexOf("</table>", start, StringComparison.OrdinalIgnoreCase);
        if (tableStart < 0 || tableEnd < 0) throw new InvalidDataException("Maryland results table is missing.");
        var rows = new List<MarylandDllrListing>();
        var expected = IsTrade(lastName) ? TradeHeader : Header;
        var header = false;
        foreach (Match row in Row.Matches(html[tableStart..tableEnd]))
        {
            var cells = Cell.Matches(row.Groups[1].Value).Select(cell => cell.Groups[2].Value).ToArray();
            if (!header)
            {
                var text = cells.Select(Text).ToArray();
                if (!(IsTrade(lastName) ? text.SequenceEqual(TradeHeader) || text.SequenceEqual(LinkedTradeHeader)
                        : text.SequenceEqual(Header)))
                    throw new InvalidDataException("Maryland results table header changed.");
                header = true;
                continue;
            }
            if (cells.Length != expected.Length) throw new InvalidDataException("Maryland results row has unexpected columns.");
            rows.Add(Listing(cells));
        }
        if (!header) throw new InvalidDataException("Maryland results table is missing.");
        return new(lastName, advertised, index, hasNext, rows);
    }

    private static MarylandDllrListing Listing(string[] cells)
    {
        // The site prints "CURRENTLY NOT AFFILIATED / WITH A BROKER / ** CANNOT PRACTICE **" in bold across the trade
        // name and address cells; anything bold there is a notice, not an affiliation or address.
        var notices = Bold.Matches(cells[1] + "<br>" + cells[2]).Select(match => Text(match.Groups[1].Value))
            .Where(text => text.Length > 0).ToList();
        var trade = Text(Bold.Replace(cells[1], ""));
        var address = LineBreak.Split(Bold.Replace(cells[2], "")).Select(Text).Where(line => line.Length > 0).ToArray();
        var category = Text(cells[7]);
        if (category.Length is 0 or > 80) throw new InvalidDataException("Invalid Maryland license category.");
        var number = Text(cells[8]);
        if (number.Length is 0 or > 40 || !number.All(char.IsAsciiDigit))
            throw new InvalidDataException("Invalid Maryland registration number.");
        var name = Text(cells[0]);
        if (name.Length is 0 or > 160) throw new InvalidDataException("Invalid Maryland licensee name.");
        // An unreadable expiration is one record's problem, not the page's: it is kept raw in Cells and held for review.
        // The site prints "--" for licensees with no expiration on file (e.g. registration 79443); that is not held.
        DateOnly? expiration = DateOnly.TryParseExact(Text(cells[6]), ExpirationFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed) ? parsed : null;
        return new(name, trade.Length == 0 ? null : trade, address, Text(cells[3]), Text(cells[4]), Text(cells[5]),
            expiration, category, number, cells.Length > 9 && Flag(cells[9]), cells.Length > 10 && Flag(cells[10]),
            notices.Count == 0 ? null : string.Join(" ", notices), cells.Select(Text).ToArray());
    }

    private static bool Flag(string html) => Text(Regex.Replace(html, @"<span class=""element-hidden"">Blank</span>", "",
        RegexOptions.CultureInvariant, RegexTimeout)) switch
    {
        "" => false,
        "Y" => true,
        var other => throw new InvalidDataException($"Unexpected Maryland flag '{other}'.")
    };

    private static string Text(string html) =>
        Space.Replace(WebUtility.HtmlDecode(Tag.Replace(LineBreak.Replace(html, " "), " ")), " ").Trim();

    private static string Hidden(string html, string name)
    {
        var match = Regex.Match(html, $@"<input\b[^>]*\bname=""{Regex.Escape(name)}""[^>]*\bvalue=""([^""]*)""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : "";
    }

    /// <summary>
    /// Checks one page against its position in the search: the site pages by 50 and stops offering "Next 50" on
    /// the last page, so every page's index, row count and paging control are determined by the advertised total.
    /// </summary>
    public static void CheckPage(MarylandDllrParsedPage page, string lastName, int number, int? advertised = null)
    {
        if (!page.LastName.Equals(lastName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Maryland page searched '{page.LastName}', expected '{lastName}'.");
        if (advertised is { } total && page.Advertised != total)
            throw new InvalidDataException(
                $"Maryland '{lastName}' total changed from {total:N0} to {page.Advertised:N0} while paging.");
        var index = (number - 1) * PageSize;
        if (page.ResultsIndex != index)
            throw new InvalidDataException($"Maryland '{lastName}' page {number} starts at {page.ResultsIndex}, expected {index}.");
        var rows = Math.Min(PageSize, page.Advertised - index);
        if (rows <= 0 && !(number == 1 && page.Advertised == 0) || page.Rows.Count != Math.Max(rows, 0))
            throw new InvalidDataException(
                $"Maryland '{lastName}' page {number} has {page.Rows.Count} rows, expected {Math.Max(rows, 0)}.");
        if (page.HasNext != (index + PageSize < page.Advertised))
            throw new InvalidDataException($"Maryland '{lastName}' page {number} paging control is inconsistent.");
    }

    public static async Task<MarylandDllrArchive> ValidateAsync(string path, CancellationToken ct = default,
        IReadOnlyList<string>? searches = null)
    {
        searches ??= Searches;
        if (new FileInfo(path).Length is <= 0 or > ArchiveLimit)
            throw new InvalidDataException("Maryland capture ZIP exceeds its size limit.");
        using var zip = ZipFile.OpenRead(path);
        var entries = Entries(zip);
        if (!entries.TryGetValue("manifest.json", out var manifestEntry))
            throw new InvalidDataException("Maryland capture manifest is missing.");
        var manifest = JsonSerializer.Deserialize<MarylandDllrManifest>(
                await ReadEntryAsync(manifestEntry, ct), JsonOptions)
            ?? throw new InvalidDataException("Maryland capture manifest is empty.");
        if (manifest.CapturedAtUtc == default || manifest.CapturedAtUtc > DateTime.UtcNow.AddMinutes(5)
            || manifest.Searches is null
            || !manifest.Searches.Select(search => search?.LastName).SequenceEqual(searches, StringComparer.Ordinal))
            throw new InvalidDataException("Maryland capture must hold exactly one search per required last-name prefix.");
        var referenced = manifest.Searches.SelectMany(search => search.Pages ?? []).Select(page => page?.File)
            .Append("manifest.json").ToList();
        if (referenced.Any(file => file is null) || referenced.Distinct(StringComparer.Ordinal).Count() != entries.Count
            || !referenced.All(file => entries.ContainsKey(file!)))
            throw new InvalidDataException("Maryland capture manifest does not match its files.");

        var records = new List<MarylandDllrRecord>();
        var byNumber = new Dictionary<string, int>(StringComparer.Ordinal);
        var conflicted = new HashSet<string>(StringComparer.Ordinal);
        var collapsed = 0;
        var crossCheckAdded = 0;
        var crossCheckDiffering = 0;
        foreach (var search in manifest.Searches)
        {
            if (search.Advertised < 0 || search.Pages.Length != Math.Max(1, ExpectedPages(search.Advertised)))
                throw new InvalidDataException($"Maryland '{search.LastName}' does not hold every results page.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < search.Pages.Length; index++)
            {
                var page = search.Pages[index];
                if (page.Number != index + 1 || page.File != PageFile(search.LastName, page.Number))
                    throw new InvalidDataException($"Maryland '{search.LastName}' pages are not numbered consecutively.");
                var bytes = await ReadEntryAsync(entries[page.File], ct);
                if (bytes.LongLength != page.Bytes || Convert.ToHexString(SHA256.HashData(bytes)) != page.Sha256)
                    throw new InvalidDataException("Maryland results page hash or size mismatch.");
                var parsed = ParsePage(new UTF8Encoding(false, true).GetString(bytes));
                CheckPage(parsed, search.LastName, page.Number, search.Advertised);
                if (parsed.Rows.Count != page.Rows || parsed.HasNext != page.HasNext || parsed.ResultsIndex != page.ResultsIndex)
                    throw new InvalidDataException("Maryland results page differs from its manifest.");
                foreach (var row in parsed.Rows)
                {
                    // A repeat inside one search means the ordering shifted while paging, so a row may also be missing.
                    if (!seen.Add(PagingKey(search.LastName, row)))
                        throw new InvalidDataException(
                            $"Maryland '{search.LastName}' lists registration {row.RegistrationNumber} ({row.Category}) twice; results shifted while paging.");
                    if (byNumber.TryGetValue(row.LicenseKey, out var first))
                    {
                        if (records[first].Listing.Cells.Take(TradeHeader.Length)
                                .SequenceEqual(row.Cells.Take(TradeHeader.Length), StringComparer.Ordinal)
                            && (IsTrade(search.LastName) || records[first].Listing.Cells.SequenceEqual(row.Cells, StringComparer.Ordinal)))
                        {
                            collapsed++;
                            continue;
                        }
                        // The cross-check only fills gaps: a license the name searches already listed keeps that row.
                        if (IsTrade(search.LastName))
                        {
                            crossCheckDiffering++;
                            continue;
                        }
                        conflicted.Add(row.LicenseKey);
                    }
                    else
                    {
                        byNumber[row.LicenseKey] = records.Count;
                        if (IsTrade(search.LastName)) crossCheckAdded++;
                    }
                    records.Add(new(row, search.LastName, page.Number, HoldReason(row)));
                }
            }
        }
        for (var index = 0; index < records.Count; index++)
            if (conflicted.Contains(records[index].Listing.LicenseKey))
                records[index] = records[index] with
                {
                    HoldReason = "Listed under more than one search with different details."
                };
        await using var file = File.OpenRead(path);
        return new(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)), manifest.CapturedAtUtc, records, collapsed,
            crossCheckAdded, crossCheckDiffering);
    }

    private static Dictionary<string, ZipArchiveEntry> Entries(ZipArchive zip)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entries.TryAdd(entry.FullName, entry) || entry.Length is <= 0 or > EntryLimit)
                throw new InvalidDataException("Maryland capture contains duplicate, empty or oversized entries.");
            expanded += entry.Length;
            if (expanded > ExpandedLimit) throw new InvalidDataException("Maryland capture exceeds its expanded size limit.");
        }
        return entries;
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        await using var stream = entry.Open();
        using var buffer = new MemoryStream((int)entry.Length);
        await stream.CopyToAsync(buffer, ct);
        if (buffer.Length != entry.Length) throw new InvalidDataException("Maryland capture entry is truncated.");
        return buffer.ToArray();
    }

    public static async Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateBulkArchiveAsync(string root,
        CancellationToken ct = default, Action<string, long, long>? progress = null)
    {
        await using var file = File.OpenRead(FloridaBulkImportService.ArchiveFile(root, "manifest.json"));
        var entries = await JsonSerializer.DeserializeAsync<List<FloridaBulkManifestEntry>>(file, cancellationToken: ct)
            ?? throw new InvalidDataException("Missing Maryland acquisition manifest.");
        if (entries.Count != 1 || entries[0].File != CaptureFileName || entries[0].SourceUrl != SourcePage
            || entries[0].Rows <= 0 || entries[0].Bytes <= 0 || entries[0].VerifiedAtUtc == default
            || entries[0].Columns.Count != 1 || !entries[0].Columns.TryGetValue("1", out var count)
            || count != entries[0].Rows)
            throw new InvalidDataException("Invalid Maryland acquisition manifest.");
        var path = FloridaBulkImportService.ArchiveFile(root, CaptureFileName);
        var archive = await ValidateAsync(path, ct);
        if (new FileInfo(path).Length != entries[0].Bytes
            || !archive.Hash.Equals(entries[0].Sha256, StringComparison.OrdinalIgnoreCase)
            || archive.Records.Count != entries[0].Rows)
            throw new InvalidDataException("Maryland capture differs from its acquisition manifest.");
        progress?.Invoke(CaptureFileName, archive.Records.Count, entries[0].Bytes);
        return entries;
    }

    public async Task<Guid> ImportAsync(string path, CancellationToken ct = default, Action<long>? staged = null,
        IReadOnlyList<string>? searches = null, IReadOnlySet<string>? types = null)
    {
        var archive = await ValidateAsync(path, ct, searches);
        var records = types is null ? archive.Records
            : archive.Records.Where(record => NormalizeType(record.Listing.Category) is { } type && types.Contains(type)).ToList();
        var selectionKey = types is null ? "" : "|" + string.Join(",", types.Order(StringComparer.Ordinal));
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(ParserVersion + archive.Hash + selectionKey)).AsSpan(0, 16));
        var accepted = records
            .Where(record => record.HoldReason is null && !IsBranchOffice(record.Listing.Category)).ToList();
        var firms = BuildFirms(accepted.Select(record => record.Listing).ToList());
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.RegulatoryDataSnapshots.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);
        if (existing is not null)
        {
            if (existing.State != State || existing.ParserVersion != ParserVersion
                || existing.Status is not (RegulatorySnapshotStatuses.PendingReview or RegulatorySnapshotStatuses.Approved)
                || await db.RegulatoryLicensees.CountAsync(row => row.SnapshotId == id, ct) != accepted.Count
                || await db.RegulatoryFirms.CountAsync(row => row.SnapshotId == id, ct) != firms.Firms.Count
                || await db.RegulatorySourceRecords.CountAsync(row => row.SnapshotId == id, ct) != records.Count)
                throw new InvalidDataException("Existing Maryland snapshot conflicts with the validated capture.");
            await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct,
                alreadyCurrent: existing.Status == RegulatorySnapshotStatuses.Approved);
            staged?.Invoke(records.Count);
            return id;
        }

        var connection = db.Database.GetDbConnection();
        var sql = transaction.GetDbTransaction();
        var held = records.Count(record => record.HoldReason is not null);
        await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryDataSnapshots",
            ["Id", "State", "SourceName", "SourceUrl", "ParserVersion", "RetrievedAtUtc", "ImportedAtUtc", "Status"],
            [[id, State, "Maryland Real Estate Commission public query; active licensees from A-Z last-name "
                + $"searches plus a trade-name cross-check ({archive.CrossCheckAdded} license(s) found only by the cross-check) "
                + $"(inactive licensees are not published); {firms.Firms.Count} firm(s) built from broker rows' trade names, "
                + $"{firms.UnbrokeredTradeNames} trade name(s) with no broker row; {held} row(s) held for review",
                SourcePage, ParserVersion, archive.CapturedAtUtc, DateTime.UtcNow, RegulatorySnapshotStatuses.PendingReview]], ct);
        long written = 0;
        foreach (var batch in records.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatorySourceRecords",
                ["Id", "SnapshotId", "SourceRowNumber", "LicenseNumber", "LicenseType", "LicenseStatus", "SourceRecordJson"],
                batch.Select(record => new object?[]
                {
                    Guid.NewGuid(), id, ++written, record.Listing.RegistrationNumber, record.Listing.Category, ActiveStatus,
                    JsonSerializer.Serialize(new
                    {
                        search_last_name = record.LastName, page = record.Page, hold_reason = record.HoldReason,
                        name = record.Listing.Name, trade_name = record.Listing.TradeName,
                        address_lines = record.Listing.AddressLines, city = record.Listing.City,
                        state = record.Listing.StateCode, zip = record.Listing.Zip,
                        expiration = record.Listing.Expiration, category = record.Listing.Category,
                        registration_number = record.Listing.RegistrationNumber,
                        branch_office_manager = record.Listing.BranchOfficeManager,
                        team_leader = record.Listing.TeamLeader, restriction = record.Listing.Restriction,
                        cells = record.Listing.Cells
                    })
                }).ToList(), ct);
            staged?.Invoke(written);
        }
        var licenseeIds = accepted.Select(_ => Guid.NewGuid()).ToArray();
        var at = 0;
        foreach (var batch in accepted.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryLicensees",
                ["Id", "SnapshotId", "State", "LicenseNumber", "Name", "LicenseType", "SourceLicenseType",
                    "LicenseLevel", "LicenseStatus", "LicenseRenewalDate", "RelatedLicenseName", "IsRestricted",
                    "EthicsAndAgencyOnly", "IsBicEligible"],
                batch.Select(record => new object?[]
                {
                    licenseeIds[at++], id, State, record.Listing.RegistrationNumber, record.Listing.Name,
                    NormalizeType(record.Listing.Category), record.Listing.Category, NormalizeType(record.Listing.Category),
                    ActiveStatus, record.Listing.Expiration,
                    record.Listing.TradeName is { Length: <= 160 } trade ? trade : null,
                    record.Listing.Restriction is not null, false, false
                }).ToList(), ct);
        }

        var firmIds = firms.Firms.Select(_ => Guid.NewGuid()).ToArray();
        foreach (var batch in firms.Firms.Select((firm, index) => (firm, index)).Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirms",
                ["Id", "SnapshotId", "State", "LicenseNumber", "LegalName", "TradeName", "LicenseStatus",
                    "LicenseIssuedDate", "LicenseRenewalDate", "Address", "QualifyingBrokerName", "Industry"],
                batch.Select(item => new object?[]
                {
                    firmIds[item.index], id, State, item.firm.LicenseNumber, Truncate(item.firm.Name, 200),
                    item.firm.OtherNames.Count == 0 ? null : Truncate(string.Join("; ", item.firm.OtherNames), 1000),
                    ActiveStatus, null, null, Truncate(item.firm.Address, 500), Truncate(item.firm.BrokerName, 160),
                    RegulatoryIndustries.RealEstate
                }).ToList(), ct);
        }
        foreach (var batch in firms.Links.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            await FloridaBulkImportService.InsertBatch(connection, sql, "RegulatoryFirmLicenseeAffiliations",
                ["Id", "SnapshotId", "FirmId", "LicenseeId", "RelationshipEffectiveDate", "IsBrokerInCharge",
                    "BrokerInChargeName"],
                batch.Select(link => new object?[]
                {
                    Guid.NewGuid(), id, firmIds[link.Firm], licenseeIds[link.Listing], null, link.IsBroker,
                    link.IsBroker ? Truncate(firms.Firms[link.Firm].BrokerName, 160) : null
                }).ToList(), ct);
        }
        ct.ThrowIfCancellationRequested();
        await BulkRosterPublicationGuard.CommitAsync(db, transaction, id, ct);
        return id;
    }

    private static string? Truncate(string? value, int length) =>
        value is null ? null : value.Length <= length ? value : value[..length];

    /// <summary>
    /// MREC licenses people, not firms: a brokerage exists only as the trade name printed on its licensees' rows. Each
    /// broker licensed under a trade name becomes that firm (its registration is the firm number), and every licensee
    /// printing that trade name is linked to it. When a trade name has several brokers, a licensee is linked to the
    /// broker sharing its office address; trade names with no broker row stay unlinked rather than guessed.
    /// </summary>
    public static MarylandDllrFirms BuildFirms(IReadOnlyList<MarylandDllrListing> listings)
    {
        static string? Trade(MarylandDllrListing row) => row.TradeName?.Trim().ToUpperInvariant() is { Length: > 0 } t ? t : null;
        static string Office(MarylandDllrListing row) =>
            string.Join("|", row.AddressLines.Append(row.City).Append(row.Zip)).ToUpperInvariant();
        var firms = new List<MarylandDllrFirm>();
        var firmByNumber = new Dictionary<string, int>(StringComparer.Ordinal);
        var brokersByTrade = new Dictionary<string, List<(int Firm, string Office)>>(StringComparer.Ordinal);
        foreach (var row in listings.Where(row => Trade(row) is not null && NormalizeType(row.Category) == "Broker")
                     .OrderBy(row => row.RegistrationNumber, StringComparer.Ordinal)
                     .ThenBy(Trade, StringComparer.Ordinal))
        {
            var trade = Trade(row)!;
            if (!firmByNumber.TryGetValue(row.RegistrationNumber, out var firm))
            {
                firm = firmByNumber[row.RegistrationNumber] = firms.Count;
                firms.Add(new(row.RegistrationNumber, row.TradeName!.Trim(), [], row.Name,
                    string.Join(", ", row.AddressLines.Append(row.City).Append($"{row.StateCode} {row.Zip}".Trim())
                        .Where(part => part.Length > 0))));
            }
            else if (!firms[firm].Name.Equals(trade, StringComparison.OrdinalIgnoreCase)
                && !firms[firm].OtherNames.Contains(row.TradeName!.Trim(), StringComparer.OrdinalIgnoreCase))
                firms[firm].OtherNames.Add(row.TradeName!.Trim());
            var list = brokersByTrade.TryGetValue(trade, out var known) ? known : brokersByTrade[trade] = [];
            if (!list.Any(item => item.Firm == firm)) list.Add((firm, Office(row)));
        }

        var links = new List<MarylandDllrFirmLink>();
        var unbrokered = new HashSet<string>(StringComparer.Ordinal);
        var unbrokeredLicensees = 0;
        var ambiguous = 0;
        for (var index = 0; index < listings.Count; index++)
        {
            var row = listings[index];
            if (Trade(row) is not { } trade) continue;
            if (!brokersByTrade.TryGetValue(trade, out var candidates))
            {
                unbrokered.Add(trade);
                unbrokeredLicensees++;
                continue;
            }
            var matches = candidates.Count == 1 ? candidates
                : candidates.Where(candidate => candidate.Office == Office(row)).ToList();
            if (matches.Count != 1)
            {
                ambiguous++;
                continue;
            }
            var target = matches[0].Firm;
            links.Add(new(target, index, NormalizeType(row.Category) == "Broker"
                && row.RegistrationNumber == firms[target].LicenseNumber));
        }
        return new(firms, links, unbrokered.Count, unbrokeredLicensees, ambiguous);
    }

    private static string? HoldReason(MarylandDllrListing row) =>
        NormalizeType(row.Category) is null && !IsBranchOffice(row.Category)
            ? $"Unrecognized license category '{row.Category}'."
        : row.Expiration is null && row.Cells[6] is not ("" or "--") ? $"Unreadable expiration '{row.Cells[6]}'."
        : null;

    /// <summary>Branch offices are a broker's office locations, not people; they stay source records only.</summary>
    public static bool IsBranchOffice(string category) => category is "BRANCH OFFICE" or "RECIPROCAL BRANCH OFFICE";

    private static string? NormalizeType(string category) => category switch
    {
        "SALESPERSON" or "RECIPROCAL SALESPERSON" => "Salesperson",
        "ASSOCIATE BROKER" or "RECIPROCAL ASSOCIATE BROKER" => "Associate Broker",
        "BROKER" or "RECIPROCAL BROKER" => "Broker",
        _ => null
    };
}
