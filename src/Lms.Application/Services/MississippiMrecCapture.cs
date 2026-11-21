using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lms.Application.Services;

public sealed record MississippiRow(string[] Fields, string Target);
public sealed record MississippiForm(Dictionary<string, string> Hidden, Dictionary<string, string> Selected,
    string[] Headers, MississippiRow[] Rows, int? Total, int? Page, int? PageCount,
    Dictionary<string, string> Values);
public sealed record MississippiEvidence(string File, long Bytes, string Sha256, DateTime RetrievedAtUtc,
    string EvidenceFormat, long CompactBytes, string CompactSha256);
public sealed record MississippiPage(MississippiEvidence Evidence, int Page, int Total, int PageCount, int Rows);
public sealed record MississippiDetail(MississippiEvidence Evidence, MississippiEvidence? Lookup,
    string? QueryNumber, int Page, int Row, string License, string Type, string Status,
    string Effective, string Expiration, string OriginalIssue);
public sealed record MississippiScope(string LicenseType, string Status, string ResidentType,
    string State, string City, string County);
public sealed record MississippiManifest(string Source, MississippiScope Scope, bool Complete,
    MississippiPage[] Pages, MississippiDetail[] Details, MississippiExcluded[]? Excluded = null,
    MississippiStatusObservation[]? StatusObservations = null);
public sealed record MississippiExcluded(int Page, int Row, string[] Fields, string Reason);
public sealed record MississippiStatusObservation(string Kind, string Number, string? Status, MississippiEvidence Evidence);
public sealed record MississippiVerifiedRow(string Kind, string Number, string Name, string Type,
    DateOnly? Expiration, DateOnly? Effective, DateOnly? OriginalIssue, string[] Fields,
    Dictionary<string, string> DetailValues);
public sealed record MississippiArchive(string Hash, DateTime RetrievedAtUtc, IReadOnlyList<MississippiVerifiedRow> Rows,
    IReadOnlyList<MississippiExcluded>? Excluded = null, IReadOnlyList<MississippiStatusObservation>? StatusObservations = null);

public static class MississippiMrecCapture
{
    public const string State = "Mississippi";
    public const string ParserVersion = "mississippi-mrec-active-exact-license-v1";
    public const string SourcePage = "https://www.mrec2.webapps.ms.gov/publicview/mrecPublicBrokerSearch.aspx?Div=MREC";
    public const string FileName = "mississippi-mrec-capture.zip";
    public const string Format = "html-without-hidden-inputs-v1";
    public const int MaxResponse = 15 * 1024 * 1024;
    public static readonly string[] Kinds = ["S", "B", "C", "BR"];
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
    public static IReadOnlyList<FloridaBulkFileDefinition> Definitions { get; } =
        [new(FileName, FileName, 1) { SourceUrl = SourcePage }];

    public static string Url(string kind) => kind switch
    {
        "S" or "B" => SourcePage,
        "C" => "https://www.mrec2.webapps.ms.gov/publicview/mrecPublicCompanySearch.aspx",
        "BR" => "https://www.mrec2.webapps.ms.gov/publicview/mrecPublicBranchSearch.aspx",
        _ => throw new InvalidDataException("Unsupported Mississippi license scope.")
    };

    public static string[] Headers(string kind) => kind is "S" or "B"
        ? ["View Details", "Name", "License Number", "Type", "Status", "Resident Type", "City", "State", "County"]
        : ["View Details", "Name", "License Number", "Status", "Address"];

    public static string? VerifyStatusLookup(string kind, string number, MississippiForm result)
    {
        if (!result.Headers.SequenceEqual(Headers(kind)) || result.Rows.Length > 50
            || result.Rows.Length == 0 && result.Total != 0
            || result.Total is not null && (result.Page != 1 || result.PageCount != 1 || result.Total != result.Rows.Length)
            || result.Rows.Any(r => r.Fields.Length != Headers(kind).Length))
            throw new InvalidDataException("Missing-license status lookup is incomplete or challenged.");
        var matches = result.Rows.Where(r => !string.IsNullOrWhiteSpace(r.Fields[2])
            && kind + "-" + Numeric(r.Fields[2], kind) == number).ToArray();
        if (matches.Length > 1) throw new InvalidDataException("Ambiguous missing-license status lookup.");
        var status = matches.Length == 0 ? null : matches[0].Fields[kind is "S" or "B" ? 4 : 3];
        if (status is not null && (string.IsNullOrWhiteSpace(status) || status.Equals("Active", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Missing-license status conflicts with the complete Active traversal.");
        return status;
    }

    private static MatchCollection Matches(string text, string pattern) =>
        Regex.Matches(text, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(5));

    private static string Text(string html) => Regex.Replace(WebUtility.HtmlDecode(
        Regex.Replace(html, "<[^>]*>", " ", RegexOptions.Singleline, TimeSpan.FromSeconds(5))),
        @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(5)).Trim();

    private static Dictionary<string, string> Attributes(string tag)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Matches(tag, @"([:\w$-]+)\s*=\s*(?:""([^""]*)""|'([^']*)')"))
            result[match.Groups[1].Value] = WebUtility.HtmlDecode(
                match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value);
        return result;
    }

    public static MississippiForm Parse(string html)
    {
        var hidden = new Dictionary<string, string>(StringComparer.Ordinal);
        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match input in Matches(html, "<input\\b[^>]*>"))
        {
            var attrs = Attributes(input.Value);
            if (attrs.GetValueOrDefault("type")?.Equals("hidden", StringComparison.OrdinalIgnoreCase) == true
                && attrs.TryGetValue("name", out var name))
                hidden.Add(name, attrs.GetValueOrDefault("value") ?? "");
        }
        foreach (Match select in Matches(html, @"(<select\b[^>]*>)(.*?)</select>"))
        {
            var name = Attributes(select.Groups[1].Value).GetValueOrDefault("name");
            if (name is null) continue;
            foreach (Match option in Matches(select.Groups[2].Value, "<option\\b[^>]*>"))
                if (Regex.IsMatch(option.Value, @"\bselected\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
                    selected[name] = Attributes(option.Value).GetValueOrDefault("value") ?? "";
        }
        foreach (Match span in Matches(html, @"(<span\b[^>]*>)(.*?)</span>"))
        {
            var id = Attributes(span.Groups[1].Value).GetValueOrDefault("id");
            if (id?.StartsWith("ctl00_Main_lbl", StringComparison.Ordinal) == true)
                values.Add(id, Text(span.Groups[2].Value));
        }
        var headers = new List<string>();
        var rows = new List<MississippiRow>();
        foreach (Match table in Matches(html, @"(<table\b[^>]*>)(.*?)</table>"))
        {
            if (Attributes(table.Groups[1].Value).GetValueOrDefault("id")?.Contains("gvLicensees", StringComparison.Ordinal) != true)
                continue;
            foreach (Match row in Matches(table.Groups[2].Value, @"<tr\b[^>]*>(.*?)</tr>"))
            {
                headers.AddRange(Matches(row.Groups[1].Value, @"<th\b[^>]*>(.*?)</th>")
                    .Select(m => Text(m.Groups[1].Value)));
                var fields = Matches(row.Groups[1].Value, @"<td\b[^>]*>(.*?)</td>")
                    .Select(m => Text(m.Groups[1].Value)).ToArray();
                if (fields.Length == 0) continue;
                var target = "";
                foreach (Match link in Matches(row.Groups[1].Value, "<a\\b[^>]*>"))
                {
                    var href = Attributes(link.Value).GetValueOrDefault("href") ?? "";
                    var post = Regex.Match(href, @"^javascript:__doPostBack\('([^']+\$lnkBtnDetails)',''\)$",
                        RegexOptions.None, TimeSpan.FromSeconds(5));
                    if (post.Success) target = post.Groups[1].Value;
                }
                rows.Add(new(fields, target));
            }
        }
        var notice = Regex.Match(Text(html), @"(\d+) records found\s*-\s*Page\s+(\d+)\s+of\s+(\d+)",
            RegexOptions.None, TimeSpan.FromSeconds(5));
        int? Number(int group) => notice.Success ? int.Parse(notice.Groups[group].Value, CultureInfo.InvariantCulture) : null;
        return new(hidden, selected, headers.ToArray(), rows.ToArray(), Number(1), Number(2), Number(3), values);
    }

    public static Dictionary<string, string> SearchForm(MississippiForm initial, string kind, string number = "")
    {
        var form = new Dictionary<string, string>(initial.Hidden);
        foreach (var pair in initial.Selected) form[pair.Key] = pair.Value;
        foreach (var field in new[] { "ddlState", "ddlCity", "ddlCounty", "txtName" })
            form["ctl00$Main$" + field] = "";
        form["ctl00$Main$ddlLicenseStatus"] = "ACTIVE";
        form["ctl00$Main$txtLicenseNumber"] = number;
        form["ctl00$Main$btnSearch"] = "Search";
        if (kind is "S" or "B")
        {
            form["ctl00$Main$ddlLicenseType"] = kind;
            form["ctl00$Main$ddlResidentType"] = "";
        }
        return form;
    }

    public static string Numeric(string number, string kind)
    {
        var value = number.Trim().ToUpperInvariant();
        if (value.StartsWith(kind + "-", StringComparison.Ordinal)) value = value[(kind.Length + 1)..];
        if (value.Length == 0 || !value.All(char.IsAsciiDigit))
            throw new InvalidDataException("Mississippi license number is not an exact numeric query identity.");
        return value;
    }

    public static MississippiRow ValidateLookup(string kind, MississippiRow row, MississippiForm lookup)
    {
        if (!lookup.Headers.SequenceEqual(Headers(kind)) || lookup.Rows.Length is < 1 or > 50
            || lookup.Rows.Any(r => r.Fields.Length != Headers(kind).Length)
            || lookup.Total is not null && (lookup.Total != lookup.Rows.Length || lookup.Page != 1 || lookup.PageCount != 1))
            throw new InvalidDataException("Mississippi license-number result is incomplete or has an invalid schema.");
        var matches = lookup.Rows.Where(r => r.Fields[2].Trim().Equals(row.Fields[2].Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || !matches[0].Fields.Skip(1).SequenceEqual(row.Fields.Skip(1))
            || matches[0].Target.Length == 0)
            throw new InvalidDataException("Mississippi exact-license lookup disagrees with statewide evidence.");
        return matches[0];
    }

    public static MississippiVerifiedRow VerifyDetail(string kind, MississippiRow row, MississippiForm detail)
    {
        if (row.Fields.Length != Headers(kind).Length || row.Target.Length == 0)
            throw new InvalidDataException("Mississippi source row has an invalid schema.");
        var fields = row.Fields;
        var number = kind + "-" + Numeric(fields[2], kind);
        var prefix = kind switch
        {
            "S" or "B" => "ctl00_Main_lblIndvLicense",
            "C" => "ctl00_Main_lblRealEstateCompanyLicense",
            "BR" => "ctl00_Main_lblRealEstateBranchLicense",
            _ => throw new InvalidDataException("Unknown Mississippi detail scope.")
        };
        string Required(string suffix) => detail.Values.TryGetValue(prefix + suffix, out var value)
            ? value : throw new InvalidDataException("Mississippi detail schema changed.");
        var type = kind switch { "S" => "Real Estate Salesperson", "B" => "Real Estate Broker", "C" => "Company", _ => "Branch" };
        if ((kind is "S" or "B") && (Required("Type") != type || fields[3] != type)
            || kind + "-" + Numeric(Required("Number"), kind) != number
            || !Required("Status").Equals("Active", StringComparison.OrdinalIgnoreCase)
            || !fields[kind is "S" or "B" ? 4 : 3].Equals("Active", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(fields[1]))
            throw new InvalidDataException("Mississippi detail identity, type, name or status disagrees with search.");
        return new(kind, number, fields[1], type, Date(Required("ExpDate")), Date(Required("EffDate")),
            Date(Required("OrgIssueDate")), fields, detail.Values);
    }

    public static DateOnly? Date(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!DateOnly.TryParseExact(value, ["MM/dd/yyyy", "M/d/yyyy"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
            throw new InvalidDataException("Mississippi published date is invalid.");
        return date;
    }

    public static byte[] Compact(byte[] bytes)
    {
        var html = new UTF8Encoding(false, true).GetString(bytes);
        var original = Parse(html);
        var compact = Regex.Replace(html, "<input\\b[^>]*>", match =>
        {
            var attributes = Attributes(match.Value);
            return attributes.GetValueOrDefault("type")?.Equals("hidden", StringComparison.OrdinalIgnoreCase) == true
                ? "" : match.Value;
        }, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
        var parsed = Parse(compact);
        if (parsed.Hidden.Count != 0 || !parsed.Headers.SequenceEqual(original.Headers)
            || !RowsEqual(parsed.Rows, original.Rows)
            || parsed.Total != original.Total || parsed.Page != original.Page || parsed.PageCount != original.PageCount
            || !parsed.Values.OrderBy(p => p.Key).SequenceEqual(original.Values.OrderBy(p => p.Key))
            || !parsed.Selected.OrderBy(p => p.Key).SequenceEqual(original.Selected.OrderBy(p => p.Key)))
            throw new InvalidDataException("Mississippi compact conversion changed source fields.");
        return JsonSerializer.SerializeToUtf8Bytes(new { format = Format, html = compact }, JsonOptions);
    }

    public static bool RowsEqual(MississippiRow[] left, MississippiRow[] right) => left.Length == right.Length
        && left.Zip(right).All(pair => pair.First.Target == pair.Second.Target
            && pair.First.Fields.SequenceEqual(pair.Second.Fields));

    public static MississippiForm ReadEvidence(byte[] bytes, MississippiEvidence evidence)
    {
        if (evidence.EvidenceFormat != Format || bytes.Length != evidence.CompactBytes
            || evidence.Bytes is <= 0 or > MaxResponse || bytes.Length > MaxResponse
            || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(evidence.CompactSha256, StringComparison.OrdinalIgnoreCase)
            || evidence.Sha256 is not { Length: 64 } || !evidence.Sha256.All(char.IsAsciiHexDigit)
            || evidence.RetrievedAtUtc == default || evidence.RetrievedAtUtc > DateTime.UtcNow.AddMinutes(5))
            throw new InvalidDataException("Mississippi compact evidence integrity is invalid.");
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.GetProperty("format").GetString() != Format)
            throw new InvalidDataException("Mississippi evidence format changed.");
        var result = Parse(document.RootElement.GetProperty("html").GetString()
            ?? throw new InvalidDataException("Missing Mississippi retained HTML."));
        if (result.Hidden.Count != 0) throw new InvalidDataException("Hidden session state remains in Mississippi evidence.");
        return result;
    }
}
