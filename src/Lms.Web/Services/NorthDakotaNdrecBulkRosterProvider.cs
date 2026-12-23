using Lms.Application.Services;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lms.Web.Services;

public sealed class NorthDakotaNdrecBulkRosterProvider(string checkpointPath, string? detailGapDirectory = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), true,
        "Saved directory/detail evidence is reused for 24 hours only after the current listing is revalidated.");
    public TimeSpan DownloadTimeout => TimeSpan.FromHours(1);
    public string State => NorthDakotaNdrecBulkImportService.State;
    public string ArchiveFolder => "north-dakota-ndrec-bulk";
    public string ParserVersion => NorthDakotaNdrecBulkImportService.ParserVersion;
    public string Layout => "NDREC statewide directory JSON with every result and license detail; office rows preserved; license/firm relationships deduplicated";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => NorthDakotaNdrecBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var count = NorthDakotaNdrecBulkImportService.CheckFile(path);
        progress?.Invoke(count);
        return Task.FromResult(count);
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => NorthDakotaNdrecBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<NorthDakotaNdrecBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown North Dakota roster file.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("North Dakota collection requires a fresh anonymous client.");
        var cookies = new CookieContainer();
        long received = 0;
        var phase = "Opening NDREC directory";
        long completed = 0;
        long? expected = null;
        void Report(string message, long rows, long? total)
        {
            phase = message; completed = rows; expected = total;
            recordProgress(message, rows, total);
        }

        await ReadAsync("/directory/", null);
        await ReadAsync("/directory/index.asp", new()
        {
            ["do"] = "submit", ["action"] = "submit", ["inputLastName"] = "%%",
            ["inputFirstName"] = "", ["inputCompany"] = "", ["inputCity"] = "",
            ["inputState"] = "", ["inputZip"] = "", ["inputMiles"] = "", ["search"] = "Search"
        }, search: true);
        var (rows, pages) = await ResultsAsync("Reading directory results");
        var indexRoot = Path.GetDirectoryName(Path.GetFullPath(checkpointPath))!;
        var campaignStartedAtUtc = await ScrapingCollectorKit.BeginCombinedCampaignAsync(
            indexRoot, State, ct);
        var gaps = new CampaignDetailGaps(detailGapDirectory ?? checkpointPath + ".unresolved");
        var details = new List<NorthDakotaNdrecRecord>();
        var fingerprints = new Dictionary<int, string>();
        var acquired = DateTimeOffset.UtcNow;
        if (File.Exists(checkpointPath))
        {
            if (new FileInfo(checkpointPath).Length > 16 * 1024 * 1024)
                throw new InvalidDataException("North Dakota checkpoint exceeds its safety limit.");
            var checkpoint = JsonSerializer.Deserialize<Checkpoint>(
                await File.ReadAllBytesAsync(checkpointPath, ct))
                ?? throw new InvalidDataException("Empty North Dakota checkpoint.");
            if (checkpoint.Rows is null || checkpoint.Details is null
                || checkpoint.Details.Count > checkpoint.Rows.Count)
                throw new InvalidDataException("Invalid North Dakota checkpoint.");
            if (checkpoint.AcquiredAtUtc >= DateTimeOffset.UtcNow.AddHours(-24)
                && checkpoint.AcquiredAtUtc <= DateTimeOffset.UtcNow.AddMinutes(5)
                && checkpoint.Rows.SequenceEqual(rows)
                && checkpoint.Details.All(r => r is not null && r.Index >= 0 && r.Index < rows.Count && rows[r.Index].Matches(r))
                && checkpoint.Details.Select(r => r.Index).Distinct().Count() == checkpoint.Details.Count)
            {
                acquired = checkpoint.AcquiredAtUtc;
                var validDetails = new List<NorthDakotaNdrecRecord>();
                foreach (var detail in checkpoint.Details.ToArray())
                {
                    try { NorthDakotaNdrecBulkImportService.ValidateDetail(detail); }
                    catch (InvalidDataException) { continue; }
                    fingerprints[detail.Index] = ScrapingCollectorKit.CombinedFingerprint(
                        ScrapingCollectorKit.ListingFingerprint(rows[detail.Index]), detail);
                    validDetails.Add(detail);
                }
                details = validDetails;
                await SaveCheckpointAsync();
                Report($"Resuming {details.Count:N0} verified license details", details.Count, rows.Count);
            }
            else
                Report("Checkpoint expired or directory changed; collecting fresh details", 0, rows.Count);
        }
        try
        {
            await SaveCheckpointAsync();
            async Task RetrievePendingAsync()
            {
            var savedIndices = details.Select(detail => detail.Index).ToHashSet();
            var pending = rows.Where(row => !savedIndices.Contains(row.Index)).ToArray();
            for (var index = 0; index < pending.Length; index += 2)
            {
                ct.ThrowIfCancellationRequested();
                var batch = pending.Skip(index).Take(2).Select(row =>
                    gaps.TryDetailAsync(row.LicenseNumber, async () =>
                {
                    var html = await ReadAsync("/directory/details/", new() { ["t"] = row.Index.ToString(CultureInfo.InvariantCulture) },
                        detailRequest: true);
                    CampaignDetailGaps.RejectAccessChallenge(html);
                    try
                    {
                        var detail = ParseDetail(html, row);
                        NorthDakotaNdrecBulkImportService.ValidateDetail(detail);
                        return detail;
                    }
                    catch (InvalidDataException ex) { throw new RejectedCampaignDetail(ex.Message); }
                }, message => recordProgress(message, details.Count, rows.Count), ct, row.Name));
                var captured = (await Task.WhenAll(batch)).OfType<NorthDakotaNdrecRecord>().ToArray();
                details.AddRange(captured);
                foreach (var detail in captured)
                    fingerprints[detail.Index] = ScrapingCollectorKit.CombinedFingerprint(
                        ScrapingCollectorKit.ListingFingerprint(rows[detail.Index]), detail);
                Report("Retrieving license details", details.Count, rows.Count);
                if (index % 20 == 18) await SaveCheckpointAsync();
            }
            }
            await RetrievePendingAsync();
            if (details.Count != rows.Count)
            {
                Report($"North Dakota end-of-run retry for {rows.Count - details.Count:N0} deferred details",
                    details.Count, rows.Count);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                await RetrievePendingAsync();
            }
            // Session-indexed detail links are only safe while the complete result sequence stays stable.
            var (verified, verifiedPages) = await ResultsAsync("Rechecking directory results");
            if (pages != verifiedPages || !rows.SequenceEqual(verified))
            {
                details.Clear();
                throw new InvalidDataException("North Dakota directory changed during collection; retry with fresh details.");
            }
            await SaveCheckpointAsync();
            var capturedIndices = details.Select(detail => detail.Index).ToHashSet();
            var missingLicenses = rows.Where(row => !capturedIndices.Contains(row.Index))
                .Select(row => row.LicenseNumber).ToHashSet(StringComparer.Ordinal);
            foreach (var detail in details)
                if (!missingLicenses.Contains(detail.LicenseNumber)) gaps.Resolve(detail.LicenseNumber);
            if (details.Count != rows.Count) throw CampaignDetailGaps.Incomplete(rows.Count - details.Count);
            var capture = new NorthDakotaNdrecCapture(NorthDakotaNdrecBulkImportService.SourcePage, acquired,
                "%%", "", 20, pages, rows.Count, details.OrderBy(detail => detail.Index).ToList());
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(output, capture, cancellationToken: ct);
            if (NorthDakotaNdrecBulkImportService.CheckFile(path) != rows.Count)
                throw new InvalidDataException("North Dakota capture is incomplete.");
            File.Delete(checkpointPath);
            ScrapingCollectorKit.CompleteCombinedCampaign(indexRoot, State);
            var bytes = new FileInfo(path).Length;
            Report("North Dakota update complete; every listing has a detail from this campaign",
                rows.Count, rows.Count);
            Report("Complete directory and license details validated", rows.Count, rows.Count);
            progress(bytes, bytes);
            return new(bytes, null, null);
        }
        catch
        {
            // Persist even on cancellation so a later run can resume after revalidating result identities.
            await SaveCheckpointAsync(CancellationToken.None);
            if (File.Exists(path)) File.Delete(path);
            throw;
        }

        async Task SaveCheckpointAsync(CancellationToken? saveCancellation = null)
        {
            var saveCt = saveCancellation ?? ct;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(checkpointPath))!);
            await ScrapingCollectorKit.SaveJsonAsync(checkpointPath,
                new Checkpoint(acquired, rows, details,
                    campaignStartedAtUtc, fingerprints), saveCt);
        }

        async Task<(List<DirectoryRow> Rows, int Pages)> ResultsAsync(string message)
        {
            var result = new List<DirectoryRow>();
            int? totalPages = null;
            for (var number = 1; number <= (totalPages ?? 500); number++)
            {
                var html = await ReadAsync("/directory/results/", new() { ["start"] = number.ToString(CultureInfo.InvariantCulture) });
                var paging = Match(html, @"Page\s+(\d+)\s+of\s+(\d+)");
                if (!paging.Success || int.Parse(paging.Groups[1].Value, CultureInfo.InvariantCulture) != number)
                    throw new InvalidDataException("North Dakota results page number is missing or changed.");
                var count = int.Parse(paging.Groups[2].Value, CultureInfo.InvariantCulture);
                totalPages ??= count;
                if (count != totalPages || count is < 1 or > 500)
                    throw new InvalidDataException("North Dakota page count changed or exceeds its safety limit.");
                var table = FindTable(html, ["Name", "License Type", "License #", "Company", "Firm #", "City", "State"]);
                var records = TableRows(table).Skip(1).ToArray();
                var links = Matches(table, @"javascript:details\('(\d+)'\)").Select(m =>
                    int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
                if (records.Length != links.Length || records.Length is < 1 or > 20
                    || number < count && records.Length != 20)
                    throw new InvalidDataException("North Dakota result page is incomplete.");
                for (var index = 0; index < records.Length; index++)
                {
                    var cells = records[index];
                    if (cells.Length != 7 || links[index] != result.Count)
                        throw new InvalidDataException("North Dakota result row schema or sequence changed.");
                    result.Add(new(result.Count, cells[0], cells[1], cells[2], cells[3], cells[4], cells[5], cells[6]));
                }
                Report(message, result.Count, count * 20L);
            }
            return (result, totalPages!.Value);
        }

        async Task<string> ReadAsync(string relative, Dictionary<string, string>? fields, bool search = false,
            bool detailRequest = false)
        {
            var url = new Uri(new Uri(NorthDakotaNdrecBulkImportService.SourcePage), relative);
            var recovery = new CollectionRequestRecovery(message => recordProgress($"{phase}: {message}", completed, expected));
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    using var request = new HttpRequestMessage(fields is null ? HttpMethod.Get : HttpMethod.Post, url);
                    if (fields is not null) request.Content = new FormUrlEncodedContent(fields);
                    var header = cookies.GetCookieHeader(url);
                    if (header.Length > 0) request.Headers.Add("Cookie", header);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.RequestMessage?.RequestUri != url)
                        throw new InvalidDataException("North Dakota request redirected outside its expected endpoint.");
                    if (response.Headers.TryGetValues("Set-Cookie", out var values))
                        foreach (var value in values) cookies.SetCookies(url, value);
                    if (search && response.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther)
                    {
                        var location = response.Headers.Location;
                        if (location is null || new Uri(url, location) != new Uri(url, "/directory/results/"))
                            throw new InvalidDataException("North Dakota search redirected to an unexpected endpoint.");
                        return await ReadAsync("/directory/results/", null);
                    }
                    if (response.StatusCode == HttpStatusCode.MovedPermanently)
                    {
                        var location = response.Headers.Location is { } redirect
                            ? new Uri(url, redirect)
                            : null;
                        var destination = location is null
                            ? "no Location header"
                            : $"Location: {location.Scheme}://{location.Authority}{location.AbsolutePath}";
                        throw new HttpRequestException(
                            $"North Dakota request for {url.AbsolutePath} returned HTTP 301 (Moved Permanently); "
                            + $"{destination}. Redirect was not followed.",
                            null, response.StatusCode);
                    }
                    CollectionRequestRecovery.EnsureSuccess(response, "North Dakota");
                    if (response.Content.Headers.ContentType?.MediaType != "text/html")
                        throw new InvalidDataException("North Dakota did not return an HTML directory page.");
                    if (response.Content.Headers.ContentLength is > 2 * 1024 * 1024)
                        throw new InvalidDataException("North Dakota page exceeds the 2 MiB limit.");
                    await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var body = new MemoryStream();
                    var buffer = new byte[16384];
                    int read;
                    while ((read = await source.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        var totalReceived = Interlocked.Add(ref received, read);
                        if (body.Length + read > 2 * 1024 * 1024 || totalReceived > 128L * 1024 * 1024)
                            throw new InvalidDataException("North Dakota response or acquisition exceeds its safety limit.");
                        body.Write(buffer, 0, read);
                    }
                    if (body.Length == 0 || response.Content.Headers.ContentLength is { } length && length != body.Length)
                    {
                        if (detailRequest) throw new RejectedCampaignDetail("North Dakota detail response was empty or incomplete.");
                        throw new InvalidDataException("North Dakota directory response is empty or incomplete.");
                    }
                    progress(received, null);
                    return new UTF8Encoding(false, true).GetString(body.ToArray()).TrimStart('\uFEFF');
                }
                catch (Exception ex) when (CollectionRequestRecovery.IsRecoverable(ex, ct))
                {
                    if (!await recovery.WaitToRetryAsync(ex, ct)) throw;
                }
            }
        }
    }

    private static NorthDakotaNdrecRecord ParseDetail(string html, DirectoryRow row)
    {
        var licenses = TableRows(FindTable(html, ["License #", "Status", "Date Issued", "Expiration Date"]));
        if (licenses.Count != 2 || licenses[1].Length != 4 || licenses[1][0] != row.LicenseNumber)
            throw new InvalidDataException($"North Dakota license detail does not match result {row.Index + 1}.");
        var firstTable = Matches(html, @"<table\b[^>]*>.*?</table>").FirstOrDefault()
            ?? throw new InvalidDataException("North Dakota license detail omitted its address table.");
        var address = TableRows(firstTable.Value).FirstOrDefault()?.FirstOrDefault()
            ?? throw new InvalidDataException("North Dakota license detail omitted its address cell.");
        return new(row.Index, row.Name, row.LicenseType, row.LicenseNumber, row.Company, row.FirmNumber,
            row.City, row.AddressState, licenses[1][1], licenses[1][2], licenses[1][3], address,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))));
    }

    private static string FindTable(string html, string[] headers)
    {
        var matches = Matches(html, @"<table\b[^>]*>.*?</table>").Select(m => m.Value)
            .Where(table => TableRows(table).FirstOrDefault()?.SequenceEqual(headers) == true).Take(2).ToArray();
        return matches.Length == 1 ? matches[0]
            : throw new InvalidDataException("North Dakota directory table headers are missing or ambiguous.");
    }
    private static List<string[]> TableRows(string table) =>
        Matches(table, @"<tr\b[^>]*>(.*?)</tr>").Select(row =>
            Matches(row.Groups[1].Value, @"<t[dh]\b[^>]*>(.*?)</t[dh]>")
                .Select(cell => Text(cell.Groups[1].Value)).ToArray()).Where(cells => cells.Length > 0).ToList();
    private static string Text(string html) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]*>", " ",
            RegexOptions.Singleline, TimeSpan.FromSeconds(2))), @"\s+", " ",
            RegexOptions.None, TimeSpan.FromSeconds(2)).Trim();
    private static Match Match(string html, string pattern) =>
        Regex.Match(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(2));
    private static IEnumerable<Match> Matches(string html, string pattern) =>
        Regex.Matches(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(2)).Cast<Match>();

    public sealed record DirectoryRow(int Index, string Name, string LicenseType, string LicenseNumber,
        string Company, string FirmNumber, string City, string AddressState)
    {
        public bool Matches(NorthDakotaNdrecRecord record) => Index == record.Index && Name == record.Name
            && LicenseType == record.LicenseType && LicenseNumber == record.LicenseNumber
            && Company == record.Company && FirmNumber == record.FirmNumber
            && City == record.City && AddressState == record.AddressState;
    }
    public sealed record Checkpoint(DateTimeOffset AcquiredAtUtc, List<DirectoryRow> Rows,
        List<NorthDakotaNdrecRecord> Details, DateTimeOffset CampaignStartedAtUtc = default,
        Dictionary<int, string>? CombinedFingerprints = null);
}
