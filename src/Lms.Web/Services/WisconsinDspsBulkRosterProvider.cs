using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;
using Microsoft.Playwright;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class WisconsinDspsBulkRosterProvider(string? checkpointRoot = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader
{
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => WisconsinDspsBulkImportService.State;
    public string ArchiveFolder => "wisconsin-dsps-bulk";
    public string ParserVersion => WisconsinDspsBulkImportService.ParserVersion;
    public string Layout => "Wisconsin LicensE linked grid and detail/relationship evidence; Real Estate individuals before entities";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => WisconsinDspsBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Wisconsin capture file.");
        var rows = WisconsinDspsBulkImportService.CheckFile(path, ct);
        progress?.Invoke(rows);
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        WisconsinDspsBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<WisconsinDspsBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Wisconsin capture file.");
        if (File.Exists(path)) throw new IOException("Wisconsin capture output already exists.");

        FileStream? lease = null;
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            lease = new FileStream(Path.Combine(checkpointRoot, "collection.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        await using var checkpointLease = lease;

        using var playwright = await Playwright.CreateAsync();
        var profileRoot = checkpointRoot is not null
            ? Path.Combine(checkpointRoot, "browser-profile")
            : Path.Combine(Path.GetTempPath(), "lms-wisconsin-collector-profile");
        await using var collectorBrowser = await CollectorBrowser.OpenAsync(playwright, profileRoot, ct);
        var context = collectorBrowser.Context;
        // Full records live only in per-credential files on disk; memory holds a small index of what is collected.
        var recordRoot = checkpointRoot
            ?? Path.Combine(Path.GetTempPath(), "lms-wisconsin-records-" + Guid.NewGuid().ToString("N"));
        try
        {
            var page = context.Pages.FirstOrDefault(page => !page.IsClosed) ?? await context.NewPageAsync();
            await OpenVerifiedLookupAsync(page, ct, recordProgress);

            var rows = new Dictionary<string, WisconsinRowState>(StringComparer.OrdinalIgnoreCase);
            var reported = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var licenseName in WisconsinDspsBulkImportService.LicenseNames)
            {
                // Long captures can see licenses added or removed mid-run, so later passes reconcile against the live total.
                var matched = false;
                for (var pass = 1; pass <= 3 && !matched; pass++)
                {
                    ct.ThrowIfCancellationRequested();
                    recordProgress(pass == 1
                        ? $"{State}: opening {licenseName} statewide query"
                        : $"{State}: {licenseName} reconciliation pass {pass}/3", rows.Count, null);
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    (var total, page) = await ScanCategoryAsync(context, page, licenseName, rows, reported, seen,
                        recordRoot, ct, recordProgress);
                    foreach (var stale in rows.Where(pair => pair.Value.Profession == licenseName
                        && !seen.Contains(pair.Key)).Select(pair => pair.Key).ToList())
                        rows.Remove(stale);
                    matched = seen.Count == total;
                }
                if (!matched)
                    throw new InvalidDataException(
                        $"{State} {licenseName} count differs from the reported source total after 3 passes.");
                await RetryUnresolvedDetailsAsync(context, licenseName, rows, reported, recordRoot, ct, recordProgress);
            }

            recordProgress($"{State}: writing capture from saved records", rows.Count, rows.Count);
            var warnings = await WriteCaptureAsync(path, rows, reported, recordRoot, ct);
            // Scan progress only accelerates resuming an interrupted run; a fresh capture always
            // re-verifies page membership, so drop it once the capture is safely written.
            foreach (var licenseName in WisconsinDspsBulkImportService.LicenseNames)
                File.Delete(ScrapingCollectorKit.ScanProgressPath(recordRoot, licenseName));
            var bytes = new FileInfo(path).Length;
            progress(bytes, bytes);
            recordProgress(warnings.Count == 0
                    ? $"{State} complete: {rows.Count:N0} credentials with details"
                    : $"{State} capture incomplete: {warnings.Count:N0} unresolved details out of {rows.Count:N0} credentials",
                rows.Count, rows.Count);
            return new BulkRosterDownloadResult(bytes, null, null);
        }
        finally
        {
            if (checkpointRoot is null)
            {
                try { Directory.Delete(recordRoot, recursive: true); }
                catch (DirectoryNotFoundException) { }
                catch (IOException) { }
            }
        }
    }

    internal static async Task<List<string>> WriteCaptureAsync(string path, IReadOnlyDictionary<string, WisconsinRowState> rows,
        IReadOnlyDictionary<string, int> reported, string recordRoot, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var partial = path + ".partial";
        var warnings = new List<string>();
        await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        await using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString(nameof(WisconsinDspsCapture.State), WisconsinDspsBulkImportService.State);
            writer.WriteString(nameof(WisconsinDspsCapture.ParserVersion), WisconsinDspsBulkImportService.ParserVersion);
            writer.WriteString(nameof(WisconsinDspsCapture.SourceUrl), WisconsinDspsBulkImportService.SourceUrl);
            writer.WriteString(nameof(WisconsinDspsCapture.CheckedAtUtc), DateTime.UtcNow.ToString("o"));
            writer.WriteStartArray(nameof(WisconsinDspsCapture.Credentials));
            foreach (var (number, row) in rows.OrderBy(pair => pair.Value.Profession, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var credential = await LoadCheckpointAsync(CheckpointPath(recordRoot, row.Profession, number), number, ct);
                if (credential.DetailError is not null)
                    warnings.Add($"{WisconsinDspsBulkImportService.DeferredDetailPrefix}{number}: {credential.DetailError}");
                JsonSerializer.Serialize(writer, credential);
                if (writer.BytesPending > 64 * 1024) await writer.FlushAsync(ct);
            }
            writer.WriteEndArray();
            writer.WritePropertyName(nameof(WisconsinDspsCapture.ReportedTotals));
            JsonSerializer.Serialize(writer, reported);
            writer.WritePropertyName(nameof(WisconsinDspsCapture.Warnings));
            JsonSerializer.Serialize(writer, warnings);
            writer.WriteEndObject();
        }
        File.Move(partial, path, overwrite: false);
        return warnings;
    }

    private const string SourceBase = "https://license.wi.gov";
    private const string StateName = WisconsinDspsBulkImportService.State;

    private async Task<(int Total, IPage Page)> ScanCategoryAsync(IBrowserContext context, IPage page,
        string licenseName, Dictionary<string, WisconsinRowState> rows, Dictionary<string, int> reported,
        HashSet<string> seen, string recordRoot, CancellationToken ct, Action<string, long, long?> recordProgress)
    {
        var search = (Total: 0, Pages: 0, PageSize: 0);
        var pageNumber = 1;
        var positioned = false;
        var recovery = new PageRecoveryPolicy(StateName);
        var progressPath = ScrapingCollectorKit.ScanProgressPath(recordRoot, licenseName);
        CategoryScanProgress? progress = null;
        HashSet<int> pagesToProcess = [];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!positioned)
                {
                    if (recovery.Recoveries > 0)
                    {
                        if (page.IsClosed) page = await context.NewPageAsync();
                        await OpenVerifiedLookupAsync(page, ct, recordProgress);
                    }
                    search = await SearchByLicenseTypeAsync(page, licenseName, ct, recordProgress);
                    reported[licenseName] = search.Total;
                    if (progress is null || progress.Total != search.Total || progress.PageSize != search.PageSize)
                    {
                        // Saved scan progress lets a resumed or reconciliation pass revisit only gap pages.
                        progress = await ScrapingCollectorKit.LoadScanProgressAsync(progressPath, search.Total,
                            search.PageSize, ct);
                        pagesToProcess = await SeedFromScanProgressAsync(progress, licenseName, rows, seen,
                            recordRoot, ct);
                        if (pagesToProcess.Count < search.Pages)
                            recordProgress($"{StateName}: {licenseName} resume covers {search.Pages - pagesToProcess.Count:N0} " +
                                $"of {search.Pages:N0} saved pages; revisiting {pagesToProcess.Count:N0}",
                                rows.Count, reported.Values.Sum());
                        pageNumber = 1;
                    }
                    pageNumber = Math.Min(pageNumber, search.Pages);
                    for (var target = 2; target <= pageNumber; target++)
                    {
                        ct.ThrowIfCancellationRequested();
                        recordProgress($"{StateName}: returning to {licenseName} page {target:N0}/{pageNumber:N0}",
                            rows.Count, reported.Values.Sum());
                        await GoToNextPageAsync(page, licenseName, target, search.PageSize, ct);
                    }
                    positioned = true;
                }
                if (pagesToProcess.Contains(pageNumber))
                {
                    recordProgress($"{licenseName}: page {pageNumber:N0}/{search.Pages:N0}", rows.Count, reported.Values.Sum());
                    progress!.Pages[pageNumber] = await ProcessGridPageAsync(context, page, licenseName, rows,
                        reported, seen, recordRoot, ct, recordProgress);
                    await ScrapingCollectorKit.SaveJsonAsync(progressPath, progress, ct);
                }
                // Stop paging once every remaining page is already covered by the saved scan.
                if (pageNumber >= search.Pages || pagesToProcess.All(target => target <= pageNumber))
                    return (search.Total, page);
                await GoToNextPageAsync(page, licenseName, pageNumber + 1, search.PageSize, ct);
                pageNumber++;
                recovery.Reset();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ScrapingCollectorKit.IsTransientScrapeError(ex))
            {
                // Stale sessions (sleep/hibernation), dropped grids, and paging glitches resume at the same page.
                positioned = false;
                await recovery.PauseBeforeRetryAsync(licenseName, pageNumber, ex,
                    message => recordProgress(message, rows.Count, reported.Values.Sum()), ct);
            }
        }
    }

    /// <summary>
    /// Seeds the in-memory index from pages recorded by an earlier pass whose every record still has
    /// a loadable checkpoint, and returns the page numbers that still need to be visited.
    /// </summary>
    internal static async Task<HashSet<int>> SeedFromScanProgressAsync(CategoryScanProgress progress,
        string licenseName, Dictionary<string, WisconsinRowState> rows, HashSet<string> seen, string recordRoot,
        CancellationToken ct)
    {
        var gaps = new HashSet<int>(Enumerable.Range(1, progress.PageCount));
        foreach (var (pageNumber, numbers) in progress.Pages)
        {
            ct.ThrowIfCancellationRequested();
            if (pageNumber < 1 || pageNumber > progress.PageCount || numbers is null
                || numbers.Length != progress.ExpectedRows(pageNumber))
                continue;
            var loaded = new List<WisconsinCredential>(numbers.Length);
            foreach (var number in numbers)
            {
                var credential = await ScrapingCollectorKit.LoadJsonAsync<WisconsinCredential>(
                    CheckpointPath(recordRoot, licenseName, number), ct);
                if (credential is null || credential.CredentialNumber != number
                    || credential.Profession != licenseName || string.IsNullOrWhiteSpace(credential.DetailUrl))
                    break;
                loaded.Add(credential);
            }
            if (loaded.Count != numbers.Length) continue;
            foreach (var credential in loaded)
            {
                seen.Add(credential.CredentialNumber);
                rows[credential.CredentialNumber] = new(credential.Profession,
                    !IsUsableDetail(credential));
            }
            gaps.Remove(pageNumber);
        }
        return gaps;
    }

    private static async Task<string[]> ProcessGridPageAsync(IBrowserContext context, IPage page, string licenseName,
        Dictionary<string, WisconsinRowState> rows, Dictionary<string, int> reported, HashSet<string> seen,
        string recordRoot, CancellationToken ct, Action<string, long, long?> recordProgress)
    {
        var links = await page.Locator("[role='rowheader'] a[href*='/s/licenseView?id=']").AllAsync();
        var gridRows = await CurrentGridRowsAsync(page);
        if (links.Count != gridRows.Count || gridRows.Count == 0)
            throw new InvalidDataException($"{StateName} {licenseName} grid page did not expose matching detail links.");
        if (gridRows.Any(row => row.Profession != licenseName))
            throw new InvalidDataException($"{StateName} {licenseName} grid page shows another license type.");
        for (var index = 0; index < gridRows.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var grid = gridRows[index];
            seen.Add(grid.CredentialNumber);
            var known = rows.TryGetValue(grid.CredentialNumber, out var state);
            if (known && !state.Unresolved)
                continue;
            var href = await links[index].GetAttributeAsync("href");
            if (string.IsNullOrWhiteSpace(href))
                throw new InvalidDataException($"{StateName} credential detail URL is missing.");
            var detailUrl = new Uri(new Uri(SourceBase), href).AbsoluteUri;
            var checkpoint = CheckpointPath(recordRoot, licenseName, grid.CredentialNumber);
            WisconsinCredential? credential = null;
            if (!known && File.Exists(checkpoint))
            {
                credential = await ReadCheckpointAsync(checkpoint, grid.CredentialNumber, ct);
                if (credential is null)
                    recordProgress($"{StateName}: retrying unresolved detail {grid.CredentialNumber}",
                        rows.Count, reported.Values.Sum());
            }
            credential ??= await ReadDetailWithRetriesAsync(context, grid, detailUrl, rows, reported, ct, recordProgress);
            await SaveCheckpointAsync(checkpoint, credential, ct);
            rows[credential.CredentialNumber] = new(credential.Profession, credential.DetailError is not null);
            recordProgress($"{licenseName}: {(credential.DetailError is null ? "detail" : "unresolved detail")} {rows.Count:N0}/{reported.Values.Sum():N0}; {credential.CredentialNumber}",
                rows.Count, reported.Values.Sum());
            await Task.Delay(ScrapingCollectorKit.DetailPacing, ct);
        }
        return gridRows.Select(row => row.CredentialNumber).ToArray();
    }

    private static Task<WisconsinCredential> ReadDetailWithRetriesAsync(IBrowserContext context,
        WisconsinGridRow grid, string detailUrl, Dictionary<string, WisconsinRowState> rows,
        Dictionary<string, int> reported, CancellationToken ct, Action<string, long, long?> recordProgress) =>
        ScrapingCollectorKit.RetryOrDeferAsync(StateName, grid.CredentialNumber,
            () => ReadDetailAsync(context, grid, detailUrl, ct, recordProgress),
            error => GridOnlyCredential(grid, detailUrl, error),
            message => recordProgress(message, rows.Count, reported.Values.Sum()), ct);

    private static async Task RetryUnresolvedDetailsAsync(IBrowserContext context, string licenseName,
        Dictionary<string, WisconsinRowState> rows, Dictionary<string, int> reported, string recordRoot,
        CancellationToken ct, Action<string, long, long?> recordProgress)
    {
        var unresolved = rows.Where(pair => pair.Value.Profession == licenseName && pair.Value.Unresolved)
            .Select(pair => pair.Key).ToList();
        foreach (var number in unresolved)
        {
            ct.ThrowIfCancellationRequested();
            recordProgress($"{StateName}: end-of-{licenseName} retry for deferred detail {number}",
                rows.Count, reported.Values.Sum());
            var checkpoint = CheckpointPath(recordRoot, licenseName, number);
            var row = await LoadCheckpointAsync(checkpoint, number, ct);
            var grid = new WisconsinGridRow(row.CredentialNumber, row.Profession, row.CredentialType, row.Name,
                row.Dba, row.City, row.State, row.ZipCode, row.Granted ?? "", row.Status);
            var credential = await ReadDetailWithRetriesAsync(context, grid, row.DetailUrl, rows, reported, ct, recordProgress);
            await SaveCheckpointAsync(checkpoint, credential, ct);
            rows[credential.CredentialNumber] = new(credential.Profession, credential.DetailError is not null);
        }
    }

    private static async Task GoToNextPageAsync(IPage page, string licenseName, int targetPage, int pageSize,
        CancellationToken ct)
    {
        var expectedStart = (targetPage - 1) * pageSize + 1;
        var icon = page.Locator("lightning-icon[title='Next page']");
        if (await icon.CountAsync() > 0)
            await icon.Last.ClickAsync(new LocatorClickOptions { Force = true, Timeout = 15_000 });
        else
            await page.GetByText("Next", new PageGetByTextOptions { Exact = true }).Last
                .ClickAsync(new LocatorClickOptions { Timeout = 15_000 });
        for (var attempt = 0; attempt < 60; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var text = await page.Locator("body").InnerTextAsync(new() { Timeout = 5_000 });
            if (ParseResultRange(text) is { } range && range.Start == expectedStart)
            {
                var gridRows = await CurrentGridRowsAsync(page);
                if (gridRows.Count == range.End - range.Start + 1
                    && gridRows.All(row => row.Profession == licenseName))
                    return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
        throw new InvalidDataException($"{StateName} {licenseName} did not advance to result {expectedStart:N0}.");
    }

    internal static string CheckpointPath(string recordRoot, string licenseName, string credentialNumber) =>
        ScrapingCollectorKit.CheckpointPath(recordRoot, licenseName, credentialNumber);

    internal static Task SaveCheckpointAsync(string checkpoint, WisconsinCredential credential, CancellationToken ct) =>
        ScrapingCollectorKit.SaveJsonAsync(checkpoint, credential, ct);

    private static async Task<WisconsinCredential> LoadCheckpointAsync(
        string path, string credentialNumber, CancellationToken ct)
    {
        var credential = await ScrapingCollectorKit.LoadJsonAsync<WisconsinCredential>(path, ct);
        if (credential is null || credential.CredentialNumber != credentialNumber)
            throw new InvalidDataException($"{StateName} detail checkpoint is invalid.");
        return credential;
    }

    internal static async Task<WisconsinCredential?> ReadCheckpointAsync(
        string path, string credentialNumber, CancellationToken ct)
    {
        var credential = await LoadCheckpointAsync(path, credentialNumber, ct);
        return IsUsableDetail(credential) ? credential : null;
    }

    private static bool IsUsableDetail(WisconsinCredential credential) =>
        credential.DetailError is null
        && !string.IsNullOrWhiteSpace(credential.EligibleToPractice)
        && credential.Orders is >= 0
        && credential.Relationships is not null
        && !new[] { credential.EligibleToPractice, credential.ExpirationDate, credential.MultiState,
            credential.OtherNames, credential.Specialities, credential.SubSpecialities }
            .Any(value => value?.TrimStart().StartsWith(':') == true);

    private static async Task OpenVerifiedLookupAsync(IPage page, CancellationToken ct,
        Action<string, long, long?> report)
    {
        report($"Opening the {StateName} lookup browser; complete the site's normal verification if shown", 0, null);
        try
        {
            await page.GotoAsync(WisconsinDspsBulkImportService.SourceUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30_000
            });
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            report($"{StateName} verification is still loading; keep the collector browser open", 0, null);
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string text;
            try
            {
                text = await page.Locator("body").InnerTextAsync();
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException)
            {
                throw new BulkRosterSourceException(
                    $"{StateName} collector browser closed before verification; retrying after a 3-minute cooldown.",
                    System.Net.HttpStatusCode.TooManyRequests, DateTimeOffset.UtcNow.AddMinutes(3));
            }
            if (text.Contains("Wisconsin Credential/License Search", StringComparison.Ordinal)
                && await page.Locator("lightning-combobox").CountAsync() > 0)
                return;
            report(ScrapingCollectorKit.IsVerificationChallenge(text)
                    ? $"{StateName} security verification is visible; complete it in the collector browser"
                    : $"{StateName} collector browser remains open while verification or the lookup loads",
                0, null);
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
        }
    }

    private static async Task<(int Total, int Pages, int PageSize)> SearchByLicenseTypeAsync(
        IPage page, string licenseName, CancellationToken ct, Action<string, long, long?> report)
    {
        await page.Locator("lightning-combobox").Nth(0).ClickAsync(new LocatorClickOptions { Force = true });
        await page.GetByRole(AriaRole.Option, new PageGetByRoleOptions { Name = "License Type", Exact = true }).ClickAsync();
        await page.Locator("lightning-combobox").Nth(1).ClickAsync(new LocatorClickOptions { Force = true });
        await page.GetByRole(AriaRole.Option, new PageGetByRoleOptions { Name = "Business", Exact = true }).ClickAsync();
        await page.Locator("lightning-combobox").Nth(2).ClickAsync(new LocatorClickOptions { Force = true });
        await page.GetByRole(AriaRole.Option, new PageGetByRoleOptions { Name = licenseName, Exact = true }).ClickAsync();
        if (!await SearchSelectionMatchesAsync(page, licenseName))
            throw new InvalidDataException($"{StateName} did not select the requested {licenseName} license type.");
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Search", Exact = true }).ClickAsync();
        report($"{StateName}: waiting for {licenseName} results and page count", 0, null);
        for (var attempt = 0; attempt < 30; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var text = await page.Locator("body").InnerTextAsync(new() { Timeout = 2_000 });
            var resultRows = await CurrentGridRowsAsync(page);
            if (ParseFirstResultPage(text) is { } result
                && resultRows.Count == result.PageSize
                && SearchRowsMatchLicense(licenseName,
                    await page.Locator("lightning-combobox").Nth(2).InnerTextAsync(),
                    resultRows.Select(row => row.Profession).ToArray()))
            {
                var pageSizeControl = page.Locator("button[role='combobox'][data-value='10']").Last;
                if (await pageSizeControl.CountAsync() > 0)
                {
                    await pageSizeControl.ClickAsync(new LocatorClickOptions { Force = true });
                    await page.GetByRole(AriaRole.Option, new PageGetByRoleOptions
                    {
                        Name = "100",
                        Exact = true
                    }).Last.ClickAsync(new LocatorClickOptions { Force = true });
                    report($"{StateName}: using 100 rows per page for {licenseName}", 0, result.Total);
                    for (var sizeAttempt = 0; sizeAttempt < 30; sizeAttempt++)
                    {
                        ct.ThrowIfCancellationRequested();
                        text = await page.Locator("body").InnerTextAsync(new() { Timeout = 2_000 });
                        resultRows = await CurrentGridRowsAsync(page);
                        if (ParseFirstResultPage(text) is { } resized
                            && resized.PageSize == Math.Min(100, resized.Total)
                            && resultRows.Count == resized.PageSize
                            && SearchRowsMatchLicense(licenseName,
                                await page.Locator("lightning-combobox").Nth(2).InnerTextAsync(),
                                resultRows.Select(row => row.Profession).ToArray()))
                            return (resized.Total, (resized.Total - 1) / resized.PageSize + 1, resized.PageSize);
                        await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    }
                    throw new InvalidDataException(
                        $"{StateName} {licenseName} did not switch to 100 rows per page.");
                }
                return (result.Total, (result.Total - 1) / result.PageSize + 1, result.PageSize);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        throw new InvalidDataException(
            $"{StateName} {licenseName} did not show a first-page result count matching its credential links.");
    }

    private static async Task<bool> SearchSelectionMatchesAsync(IPage page, string licenseName)
    {
        var selectors = page.Locator("lightning-combobox");
        if (await selectors.CountAsync() < 3) return false;
        var searchBy = await selectors.Nth(0).InnerTextAsync();
        var category = await selectors.Nth(1).InnerTextAsync();
        var selectedLicense = await selectors.Nth(2).InnerTextAsync();
        return searchBy.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() == "License Type"
            && category.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() == "Business"
            && selectedLicense.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() == licenseName;
    }

    internal static bool SearchRowsMatchLicense(string licenseName, string selectedLicense,
        IReadOnlyList<string> rowProfessions) =>
        selectedLicense.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() == licenseName
        && rowProfessions.Count > 0
        && rowProfessions.All(profession => profession == licenseName);

    internal static (int Total, int PageSize)? ParseFirstResultPage(string text) =>
        ScrapingCollectorKit.ParseFirstResultPage(text);

    internal static (int Start, int End, int Total)? ParseResultRange(string text) =>
        ScrapingCollectorKit.ParseResultRange(text);

    internal static bool DetailMatchesCredential(string detailNumber, string credentialNumber) =>
        Regex.Replace(detailNumber, @"\s+", "") == Regex.Replace(credentialNumber, @"\s+", "");

    private static async Task<IReadOnlyList<WisconsinGridRow>> CurrentGridRowsAsync(IPage page)
    {
        var rows = new List<WisconsinGridRow>();
        var locators = page.Locator("[role='row']");
        for (var index = 0; index < await locators.CountAsync(); index++)
        {
            var text = (await locators.Nth(index).InnerTextAsync()).Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(text, @"^\d+\s*-\s*\d+\s"))
                continue;
            var cells = locators.Nth(index).Locator("[role='gridcell'],[role='rowheader']");
            var values = new List<string>();
            for (var cell = 0; cell < await cells.CountAsync(); cell++)
                values.Add((await cells.Nth(cell).InnerTextAsync()).Trim());
            if (values.Count >= 10)
                rows.Add(new(values[0], values[1], values[2], values[3], values[4],
                    values[5], values[6], values[7], values[8], values[9]));
        }
        return rows;
    }

    private static async Task<WisconsinCredential> ReadDetailAsync(IBrowserContext context,
        WisconsinGridRow grid, string detailUrl, CancellationToken ct, Action<string, long, long?> report)
    {
        var page = await context.NewPageAsync();
        try
        {
            await page.GotoAsync(detailUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30_000
            });
            var verificationVisible = false;
            for (var attempt = 0; attempt < 40;)
            {
                ct.ThrowIfCancellationRequested();
                var text = await page.Locator("body").InnerTextAsync();
                if (ScrapingCollectorKit.IsVerificationChallenge(text))
                {
                    if (!verificationVisible)
                    {
                        verificationVisible = true;
                        await page.BringToFrontAsync();
                        report($"{StateName} verification is visible for detail {grid.CredentialNumber}; " +
                            "waiting for the site's check or administrator verification",
                            0, null);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                    continue;
                }
                verificationVisible = false;
                if (DetailFieldsReady(text, grid.CredentialNumber, grid.Profession))
                {
                    var (relationships, relationshipGrids) = await ReadRelationshipsAsync(page);
                    var confirmed = await page.Locator("body").InnerTextAsync();
                    if (relationshipGrids >= 2 && DetailFieldsReady(confirmed, grid.CredentialNumber, grid.Profession))
                        return new WisconsinCredential(grid.CredentialNumber, grid.Profession, grid.CredentialType,
                            grid.Name, grid.Dba, grid.City, grid.State, grid.ZipCode, grid.Granted, grid.Status, detailUrl,
                            ReadLabel(confirmed, "Eligible To Practice"), ReadLabel(confirmed, "Credential Expiration Date"),
                            ReadLabel(confirmed, "Multi-State"), ParseCount(ReadLabel(confirmed, "Orders")),
                            ReadLabel(confirmed, "Other Names"), ReadLabel(confirmed, "Specialities"),
                            ReadLabel(confirmed, "Sub Specialities"), relationships.ToArray(), null);
                }
                attempt++;
                await Task.Delay(TimeSpan.FromMilliseconds(750), ct);
            }
            throw new InvalidDataException(
                $"{StateName} detail fields or relationship grids did not finish loading for {grid.CredentialNumber}.");
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    private static async Task<(IReadOnlyList<WisconsinRelationship> Relationships, int GridCount)>
        ReadRelationshipsAsync(IPage page)
    {
        var relationships = new List<WisconsinRelationship>();
        var relationshipGrid = 0;
        var grids = page.Locator("[role='grid']");
        for (var gridIndex = 0; gridIndex < await grids.CountAsync(); gridIndex++)
        {
            var grid = grids.Nth(gridIndex);
            var header = (await grid.Locator("[role='columnheader']").AllInnerTextsAsync())
                .Aggregate(new StringBuilder(), (builder, text) => builder.Append(text).Append(' ')).ToString();
            if (!header.Contains("License No", StringComparison.Ordinal)
                || !header.Contains("Start Date", StringComparison.Ordinal))
                continue;
            var kind = relationshipGrid++ == 0 ? "Individual" : "Organization";
            var rows = grid.Locator("[role='row']");
            for (var index = 0; index < await rows.CountAsync(); index++)
            {
                var cells = rows.Nth(index).Locator("[role='gridcell'],[role='rowheader']");
                if (await cells.CountAsync() < 5) continue;
                var values = new List<string>();
                for (var cell = 0; cell < await cells.CountAsync(); cell++)
                    values.Add((await cells.Nth(cell).InnerTextAsync()).Trim());
                if (values[1] == "License No" || !values[1].Contains('-', StringComparison.Ordinal)) continue;
                relationships.Add(new(kind, values[0], values[1], values[2], values[3], values[4]));
            }
        }
        return (relationships, relationshipGrid);
    }

    private static WisconsinCredential GridOnlyCredential(WisconsinGridRow row, string detailUrl,
        string error) =>
        new(row.CredentialNumber, row.Profession, row.CredentialType, row.Name, row.Dba,
            row.City, row.State, row.ZipCode, row.Granted, row.Status, detailUrl,
            null, null, null, null, null, null, null, [], error);

    internal static string? ReadLabel(string body, string label)
    {
        var match = Regex.Match(body,
            $@"(?mi)^[^\S\r\n]*{Regex.Escape(label)}[^\S\r\n]*:[^\S\r\n]*([^\r\n]*)\r?$");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    internal static bool DetailFieldsReady(string body, string credentialNumber, string profession)
    {
        var detailNumber = ReadLabel(body, "Credential/License Number");
        return !Regex.IsMatch(body, @"\bLoading\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            && !string.IsNullOrWhiteSpace(detailNumber)
            && DetailMatchesCredential(detailNumber, credentialNumber)
            && ReadLabel(body, "Professions") == profession
            && !string.IsNullOrWhiteSpace(ReadLabel(body, "Status"))
            && !string.IsNullOrWhiteSpace(ReadLabel(body, "Eligible To Practice"))
            && ParseCount(ReadLabel(body, "Orders")) is >= 0;
    }

    private static int? ParseCount(string? value) =>
        int.TryParse(value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var count) ? count : null;

    private sealed record WisconsinGridRow(
        string CredentialNumber, string Profession, string CredentialType, string Name, string? Dba,
        string City, string State, string ZipCode, string Granted, string Status);

    internal readonly record struct WisconsinRowState(string Profession, bool Unresolved);
}

public sealed class WisconsinBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class WisconsinBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment,
    IOptions<WisconsinBulkCollectionOptions> options, ILogger<WisconsinBulkCollectionService> logger,
    BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new WisconsinDspsBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "wisconsin-dsps-bulk")
                : options.Value.ArchiveDirectory, "checkpoints")), schedules);
