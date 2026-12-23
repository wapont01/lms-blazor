using System.Globalization;
using System.Text.Json;
using Lms.Application.Services;
using Microsoft.Playwright;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class OklahomaOrecBulkRosterProvider(string? checkpointRoot = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromHours(24), false,
        "Completed registrant details and category progress are reused while unresolved details are retried independently.");
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => Timeout.InfiniteTimeSpan;
    public string State => OklahomaOrecBulkImportService.State;
    public string ArchiveFolder => "oklahoma-orec-bulk";
    public string ParserVersion => OklahomaOrecBulkImportService.ParserVersion;
    public string Layout => "OREC Thentia JSON: registrants/details first, then facilities; browser may require normal AWS WAF CAPTCHA verification at session start or after clearance expiry, then resumes from checkpoints";
    public BulkRosterHumanVerificationPolicy HumanVerification => new(
        "AWS WAF CAPTCHA can appear at session startup or whenever clearance expires.",
        BulkRosterHumanVerification.StandardWaitPolicy,
        BulkRosterHumanVerification.StandardResumePolicy);
    public IReadOnlyList<FloridaBulkFileDefinition> Files => OklahomaOrecBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Oklahoma capture file.");
        var rows = OklahomaOrecBulkImportService.CheckFile(path, ct);
        progress?.Invoke(rows);
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        OklahomaOrecBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<OklahomaOrecBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);

    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    private const string StateName = OklahomaOrecBulkImportService.State;
    private const string RegistrantCategory = "registrant";
    private const string FacilityCategory = "facility";
    private const int PageSize = 1000;
    private const int MaximumSessionRecoveries = 12;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0]) throw new InvalidDataException("Unknown Oklahoma capture file.");
        if (File.Exists(path)) throw new IOException("Oklahoma capture output already exists.");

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
            : Path.Combine(Path.GetTempPath(), "lms-oklahoma-collector-profile");
        var recordRoot = checkpointRoot
            ?? Path.Combine(Path.GetTempPath(), "lms-oklahoma-records-" + Guid.NewGuid().ToString("N"));
        using var checkpointIndex = checkpointRoot is null ? null : new CollectorCheckpointIndex(recordRoot,
            message => recordProgress($"{StateName}: {message}", -1, null));
        var restoredRegistrants = await CountSavedFilesAsync(RegistrantCategory);
        var restoredFacilities = await CountSavedFilesAsync(FacilityCategory);
        recordProgress(
            $"{StateName}: checkpoint inventory complete; {restoredRegistrants:N0} registrant files and "
            + $"{restoredFacilities:N0} facility files found; details will be checked against live listings",
            restoredRegistrants, null);
        CollectorBrowser? collectorBrowser = null;
        IPage? activePage = null;
        try
        {
            var verifiedCount = restoredRegistrants;
            await OpenPageAsync((message, rows, expected) =>
                recordProgress(message, rows < 0 ? verifiedCount : rows, expected));

            // Individuals first, then firms.
            var registrants = await CollectCategoryAsync<OklahomaRegistrant>(OpenPageAsync, RegistrantCategory,
                "/rest/public/registrant/search/", "/rest/public/registrant/get/", recordRoot, restoredRegistrants, ct,
                (message, rows, expected) =>
                {
                    verifiedCount = Math.Max(verifiedCount, rows);
                    recordProgress(message, verifiedCount, expected);
                }, checkpointIndex);
            var completedRegistrants = registrants.Count;
            var facilities = await CollectCategoryAsync<OklahomaFacility>(OpenPageAsync, FacilityCategory,
                "/rest/public/facility/search/", "/rest/public/facility/get/", recordRoot, restoredFacilities,
                ct,
                (message, rows, expected) =>
                {
                    var cumulative = CumulativeProgress(completedRegistrants, rows, expected);
                    verifiedCount = Math.Max(verifiedCount, cumulative.Rows);
                    recordProgress(message, verifiedCount, cumulative.ExpectedRows);
                }, checkpointIndex);

            recordProgress($"{StateName}: writing capture from saved records", registrants.Count + facilities.Count, null);
            var warnings = await WriteCaptureAsync(path, registrants, facilities, ct);
            var bytes = new FileInfo(path).Length;
            progress(bytes, bytes);
            recordProgress(warnings.Count == 0
                    ? $"{StateName} complete: {registrants.Count:N0} registrants and {facilities.Count:N0} facilities with details"
                    : $"{StateName} capture incomplete: {warnings.Count:N0} unresolved details out of {registrants.Count + facilities.Count:N0} records",
                registrants.Count + facilities.Count, registrants.Count + facilities.Count);
            return new BulkRosterDownloadResult(bytes, null, null);
        }
        finally
        {
            if (collectorBrowser is not null)
                await collectorBrowser.DisposeAsync();
            if (checkpointRoot is null)
            {
                try { Directory.Delete(recordRoot, recursive: true); }
                catch (DirectoryNotFoundException) { }
                catch (IOException) { }
            }
        }

        Task<long> CountSavedFilesAsync(string category)
        {
            recordProgress($"{StateName}: starting {category} checkpoint file inventory", 0, null);
            return ScrapingCollectorKit.CountDetailCheckpointFilesAsync(recordRoot, category, ct,
                count => recordProgress($"{StateName}: counting {category} checkpoints; {count:N0} files found",
                    0, null));
        }

        async Task<IPage> OpenPageAsync(Action<string, long, long?> report)
        {
            for (var attempt = 1; ; attempt++)
            {
                if (activePage is { IsClosed: false }
                    && collectorBrowser?.Context.Browser is { IsConnected: true })
                    return activePage;
                try
                {
                    if (collectorBrowser is not null)
                        await collectorBrowser.DisposeAsync();
                    collectorBrowser = await CollectorBrowser.OpenAsync(playwright, profileRoot, ct);
                    activePage = collectorBrowser.Context.Pages.FirstOrDefault(page => !page.IsClosed)
                        ?? await collectorBrowser.Context.NewPageAsync();
                    await OpenVerifiedRegistryAsync(activePage, ct, report);
                    return activePage;
                }
                catch (Exception error) when (!ct.IsCancellationRequested
                    && (error is PlaywrightException or TimeoutException or IOException))
                {
                    report($"{StateName} collector browser closed; reopening in place after "
                        + $"{Math.Min(15, 3 * attempt)}s ({attempt})", -1, null);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(15, 3 * attempt)), ct);
                }
            }
        }
    }

    /// <summary>
    /// Lists every search row for a category (reconciling the unique ids against the live total),
    /// then fetches and checkpoints the full detail for every record that lacks a usable checkpoint.
    /// Returns the ordered ids included in the capture.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, TRecord>> CollectCategoryAsync<TRecord>(
        Func<Action<string, long, long?>, Task<IPage>> openPage, string category,
        string searchPath, string getPath, string recordRoot, long restoredDetails, CancellationToken ct,
        Action<string, long, long?> recordProgress, CollectorCheckpointIndex? checkpointIndex) where TRecord : class
    {
        if (restoredDetails > 0)
            recordProgress(
                $"{StateName}: found {restoredDetails:N0} saved {category} checkpoint files; reconciling live listing identities",
                restoredDetails, null);
        Dictionary<string, JsonElement> rows = [];
        var total = 0;
        var matched = false;
        for (var pass = 1; pass <= 3 && !matched; pass++)
        {
            rows.Clear();
            var skip = 0;
            var useSavedListingPages = pass == 1;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                JsonElement[] resultRows;
                var savedPage = useSavedListingPages && skip > 0 && total > 0
                    ? await ScrapingCollectorKit.LoadListingPageAsync<JsonElement>(
                        recordRoot, category, skip, total, TimeSpan.FromHours(24), ct, JsonOptions, checkpointIndex)
                    : null;
                if (savedPage is not null)
                {
                    resultRows = savedPage.Rows;
                    recordProgress(
                        $"{StateName}: restored {category} listing page {skip / PageSize + 1:N0} "
                        + $"from checkpoint; saved {resultRows.Length:N0} rows",
                        restoredDetails, total);
                }
                else
                {
                    var live = await FetchJsonAsync(openPage,
                        $"{searchPath}?keyword=&skip={skip}&take={PageSize}&statusQuery=(*)",
                        ct, recordProgress);
                    var liveTotal = live.GetProperty("resultCount").GetInt32();
                    if (total > 0 && liveTotal != total)
                        throw new InvalidDataException(
                            $"{StateName} {category} reported total changed from {total:N0} to {liveTotal:N0} during listing resume.");
                    total = liveTotal;
                    resultRows = live.GetProperty("result").EnumerateArray()
                        .Select(value => value.Clone()).ToArray();
                    await ScrapingCollectorKit.SaveListingPageAsync(
                        recordRoot, category, skip, total, resultRows, ct, JsonOptions);
                }
                if (resultRows.Length == 0) break;
                skip += resultRows.Length;
                foreach (var row in resultRows)
                    rows[row.GetProperty("id").GetString()!] = row.Clone();
                recordProgress($"{StateName}: listing {category} rows {rows.Count:N0}/{total:N0}",
                    restoredDetails, total);
                if (skip >= total) break;
                await Task.Delay(ScrapingCollectorKit.DetailPacing / 2, ct);
            }

            matched = rows.Count == total;
            if (!matched)
                recordProgress(
                    $"{StateName}: {category} listing reconciliation pass {Math.Min(pass + 1, 3)}/3",
                    restoredDetails, total);
        }
        if (!matched)
            throw new InvalidDataException(
                $"{StateName} {category} unique rows differ from the reported source total after 3 passes.");

        var previousIndex = await ScrapingCollectorKit.LoadListingIndexAsync(recordRoot, category, ct);
        var currentIndex = new Dictionary<string, string>(StringComparer.Ordinal);
        var done = restoredDetails;
        var reused = 0L;
        var added = 0;
        var changed = 0;
        var records = new Dictionary<string, TRecord>(rows.Count, StringComparer.Ordinal);
        recordProgress(
            $"{category}: reconciling {restoredDetails:N0} saved checkpoint files against current listings",
            done, total > 0 ? total : restoredDetails);
        var detailIndex = ScrapingCollectorKit.TrackDetailIndex($"{StateName} {category}", rows.Count);
        recordProgress(detailIndex.StartingMessage(), done, total);
        for (var pass = 1; ; pass++)
        {
        foreach (var (id, row) in rows)
        {
            ct.ThrowIfCancellationRequested();
            var licenseNumber = row.GetProperty("licenseNumber").GetString() ?? id;
            var checkpoint = ScrapingCollectorKit.CheckpointPath(recordRoot, category, id);
            var listingFingerprint = ScrapingCollectorKit.ListingFingerprint(row, JsonOptions);
            currentIndex[id] = listingFingerprint;
            var existing = await ScrapingCollectorKit.LoadDetailCheckpointAsync<TRecord>(checkpoint, ct, JsonOptions);
            var existingCombinedFingerprint = existing is null ? null
                : ScrapingCollectorKit.CombinedFingerprint(
                    listingFingerprint, existing.Detail, JsonOptions);
            var unchanged = existing is not null && IsUsableDetail(existing.Detail)
                && string.Equals(existing.CombinedFingerprint, existingCombinedFingerprint,
                    StringComparison.OrdinalIgnoreCase);
            var delta = unchanged ? ListingDeltaDisposition.Unchanged
                : existing is null && !previousIndex.ContainsKey(id)
                    ? ListingDeltaDisposition.New
                    : ListingDeltaDisposition.Changed;
            if (delta == ListingDeltaDisposition.Unchanged)
            {
                if (pass == 1) reused++;
                records[id] = existing!.Detail;
                currentIndex[id] = existing!.CombinedFingerprint
                    ?? ScrapingCollectorKit.CombinedFingerprint(
                        listingFingerprint, existing.Detail, JsonOptions);
                if (detailIndex.MarkReused())
                    recordProgress(detailIndex.Message(done, 0), done, total);
                continue;
            }
            if (pass == 1)
            {
                if (delta == ListingDeltaDisposition.New) added++;
                else changed++;
            }
            var record = await ScrapingCollectorKit.RetryOrDeferAsync(StateName, $"{category} {licenseNumber}",
                async () =>
                {
                    var detail = await FetchJsonAsync(openPage, $"{getPath}?id={Uri.EscapeDataString(id)}", ct, recordProgress);
                    var payload = category == FacilityCategory ? detail.GetProperty("result").GetProperty("facility") : detail;
                    var decoded = payload.Deserialize<TRecord>(JsonOptions)
                        ?? throw new InvalidDataException($"{StateName} {category} detail {licenseNumber} is empty.");
                    if (!IsUsableDetail(decoded))
                        throw new InvalidDataException(
                            $"{StateName} {category} detail {licenseNumber} is missing required identity fields.");
                    return decoded;
                },
                error => DeferredRecord<TRecord>(row, error),
                message => recordProgress(message, done, total), ct);
            await ScrapingCollectorKit.SaveDetailCheckpointAsync(checkpoint, record, listingFingerprint, ct, JsonOptions);
            records[id] = record;
            currentIndex[id] = ScrapingCollectorKit.CombinedFingerprint(
                listingFingerprint, record, JsonOptions);
            if (existing is null || !IsUsableDetail(existing.Detail))
                done++;
            if (existing is not null && IsUsableDetail(existing.Detail) && !IsUsableDetail(record))
                done--;
            detailIndex.MarkFetched();
            recordProgress($"{detailIndex.Message(done, 0)}; {(IsUsableDetail(record) ? "detail" : "unresolved detail")} {licenseNumber}",
                done, total);
            await Task.Delay(ScrapingCollectorKit.DetailPacing / 2, ct);
        }
        if (pass == 2 || records.Values.All(IsUsableDetail)) break;
        recordProgress($"{StateName}: {category} end-of-run retry for "
            + $"{records.Values.Count(value => !IsUsableDetail(value)):N0} deferred details", done, total);
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        detailIndex = ScrapingCollectorKit.TrackDetailIndex($"{StateName} {category} retry", rows.Count);
        }
        await ScrapingCollectorKit.SaveListingIndexAsync(recordRoot, category, currentIndex, ct);
        var removed = previousIndex.Keys.Count(key => !currentIndex.ContainsKey(key));
        done = records.Values.LongCount(IsUsableDetail);
        recordProgress($"{StateName}: {category} update complete; {added:N0} new, {changed:N0} changed, "
            + $"{reused:N0} unchanged details reused, {removed:N0} removed",
            done, total);
        return records;
    }


    private static TRecord DeferredRecord<TRecord>(JsonElement searchRow, string error) where TRecord : class
    {
        var record = searchRow.Deserialize<TRecord>(JsonOptions)
            ?? throw new InvalidDataException($"{StateName} search row could not seed a deferred record.");
        return record switch
        {
            OklahomaRegistrant registrant => (TRecord)(object)(registrant with
            {
                PlacesOfPractice = registrant.PlacesOfPractice ?? [],
                RegistrationRecords = registrant.RegistrationRecords ?? [],
                RegistrationHistory = registrant.RegistrationHistory ?? [],
                DetailError = error
            }),
            OklahomaFacility facility => (TRecord)(object)(facility with { DetailError = error }),
            _ => throw new InvalidDataException($"Unknown {StateName} record type.")
        };
    }

    internal static bool IsUsableDetail(object record) => record switch
    {
        OklahomaRegistrant registrant => registrant.DetailError is null
            && !string.IsNullOrWhiteSpace(EffectiveLicenseNumber(registrant))
            && (!string.IsNullOrWhiteSpace(registrant.FirstName)
                || !string.IsNullOrWhiteSpace(registrant.MiddleName)
                || !string.IsNullOrWhiteSpace(registrant.LastName)
                || !string.IsNullOrWhiteSpace(registrant.OtherName))
            && registrant.PlacesOfPractice is not null && registrant.RegistrationRecords is not null
            && registrant.RegistrationHistory is not null,
        OklahomaFacility facility => facility.DetailError is null
            && !string.IsNullOrWhiteSpace(facility.Name),
        _ => false
    };

    internal static async Task<List<string>> WriteCaptureAsync(
        string path, IReadOnlyDictionary<string, OklahomaRegistrant> registrants,
        IReadOnlyDictionary<string, OklahomaFacility> facilities, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var partial = path + ".partial";
        var warnings = new List<string>();
        await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        await using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteString(nameof(OklahomaOrecCapture.State), OklahomaOrecBulkImportService.State);
            writer.WriteString(nameof(OklahomaOrecCapture.ParserVersion), OklahomaOrecBulkImportService.ParserVersion);
            writer.WriteString(nameof(OklahomaOrecCapture.SourceUrl), OklahomaOrecBulkImportService.SourceUrl);
            writer.WriteString(nameof(OklahomaOrecCapture.CheckedAtUtc), DateTime.UtcNow.ToString("o"));
            writer.WriteStartArray(nameof(OklahomaOrecCapture.Registrants));
            foreach (var registrant in registrants.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                         .Select(pair => pair.Value))
            {
                ct.ThrowIfCancellationRequested();
                var normalized = registrant with
                {
                    LicenseNumber = EffectiveLicenseNumber(registrant) ?? registrant.LicenseNumber,
                    PlacesOfPractice = registrant.PlacesOfPractice ?? [],
                    RegistrationRecords = registrant.RegistrationRecords ?? [],
                    RegistrationHistory = registrant.RegistrationHistory ?? []
                };
                if (!IsUsableDetail(normalized))
                    normalized = normalized with
                    {
                        DetailError = normalized.DetailError ?? "Registrant detail is missing required identity fields."
                    };
                if (normalized.DetailError is not null)
                    warnings.Add($"{OklahomaOrecBulkImportService.DeferredDetailPrefix}registrant {normalized.LicenseNumber}: {normalized.DetailError}");
                JsonSerializer.Serialize(writer, normalized);
                if (writer.BytesPending > 64 * 1024) await writer.FlushAsync(ct);
            }
            writer.WriteEndArray();
            writer.WriteStartArray(nameof(OklahomaOrecCapture.Facilities));
            foreach (var facility in facilities.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                         .Select(pair => pair.Value))
            {
                ct.ThrowIfCancellationRequested();
                var normalized = IsUsableDetail(facility) ? facility : facility with
                {
                    DetailError = facility.DetailError ?? "Facility detail is missing its name."
                };
                if (normalized.DetailError is not null)
                    warnings.Add($"{OklahomaOrecBulkImportService.DeferredDetailPrefix}facility {normalized.LicenseNumber}: {normalized.DetailError}");
                JsonSerializer.Serialize(writer, normalized);
                if (writer.BytesPending > 64 * 1024) await writer.FlushAsync(ct);
            }
            writer.WriteEndArray();
            writer.WritePropertyName(nameof(OklahomaOrecCapture.ReportedTotals));
            JsonSerializer.Serialize(writer, new Dictionary<string, int>
            {
                [OklahomaOrecBulkImportService.RegistrantsTotalKey] = registrants.Count,
                [OklahomaOrecBulkImportService.FacilitiesTotalKey] = facilities.Count
            });
            writer.WritePropertyName(nameof(OklahomaOrecCapture.Warnings));
            JsonSerializer.Serialize(writer, warnings);
            writer.WriteEndObject();
        }
        File.Move(partial, path, overwrite: false);
        return warnings;
    }

    private static string? EffectiveLicenseNumber(OklahomaRegistrant registrant)
    {
        if (!string.IsNullOrWhiteSpace(registrant.LicenseNumber))
            return registrant.LicenseNumber;
        foreach (var record in registrant.RegistrationRecords ?? [])
        {
            if (!record.TryGetProperty("licenseNumber", out var value))
                continue;
            var number = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.TryGetInt64(out var numeric)
                    ? numeric.ToString(CultureInfo.InvariantCulture)
                    : value.GetRawText(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(number))
                return number;
        }
        return null;
    }

    private static async Task OpenVerifiedRegistryAsync(IPage page, CancellationToken ct,
        Action<string, long, long?> report)
    {
        report($"Opening the {StateName} registry browser; complete the site's normal verification if shown", -1, null);
        try
        {
            await page.GotoAsync(OklahomaOrecBulkImportService.SourceUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30_000
            });
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            report($"{StateName} verification is still loading; keep the collector browser open", -1, null);
        }
        await WaitForVerifiedRegistryAsync(page, ct, report);
    }

    private static async Task WaitForVerifiedRegistryAsync(IPage page, CancellationToken ct,
        Action<string, long, long?> report)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string text;
            try
            {
                text = await page.Locator("body").InnerTextAsync();
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException) { throw; }
            var readinessMessage = RegistryReadinessMessage(text);
            if (readinessMessage is null)
                return;
            if (ScrapingCollectorKit.IsVerificationChallenge(text))
                await page.BringToFrontAsync();
            report(readinessMessage, -1, null);
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
        }
    }

    internal static string? RegistryReadinessMessage(string bodyText)
    {
        if (bodyText.Contains("Public Registry", StringComparison.OrdinalIgnoreCase))
            return null;
        return ScrapingCollectorKit.IsVerificationChallenge(bodyText)
            ? $"{StateName} security verification is visible; complete it in the collector browser"
            : $"{StateName} collector browser is loading the registry; no human verification is visible";
    }

    internal static (long Rows, long? ExpectedRows) CumulativeProgress(
        long completedRows, long currentRows, long? currentExpectedRows) =>
        (completedRows + currentRows,
            currentExpectedRows is null ? null : completedRows + currentExpectedRows);

    /// <summary>
    /// Fetches registry JSON from inside the verified page so requests carry the session's clearance.
    /// A challenge or transport failure reloads the page and waits for verification before retrying.
    /// </summary>
    private static async Task<JsonElement> FetchJsonAsync(
        Func<Action<string, long, long?>, Task<IPage>> openPage, string relativeUrl, CancellationToken ct,
        Action<string, long, long?> report)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var page = await openPage(report);
                var raw = await page.EvaluateAsync<string>(
                    @"async url => { const r = await fetch(url, { headers: { accept: 'application/json' } });
                       return JSON.stringify({ status: r.status, body: await r.text() }); }", relativeUrl);
                var envelope = JsonDocument.Parse(raw).RootElement;
                if (envelope.GetProperty("status").GetInt32() == 200)
                {
                    return ParseRegistryBody(envelope.GetProperty("body").GetString()!);
                }
                throw new InvalidDataException($"{StateName} registry returned HTTP {envelope.GetProperty("status").GetInt32()}.");
            }
            catch (Exception error) when (!ct.IsCancellationRequested
                && (ScrapingCollectorKit.IsTransientScrapeError(error)
                    || ScrapingCollectorKit.IsConnectionRefusal(error.Message)))
            {
                if (attempt >= MaximumSessionRecoveries)
                {
                    report($"{StateName} session recovery exhausted after {MaximumSessionRecoveries} attempts "
                        + $"for {relativeUrl}: {error.Message}", -1, null);
                    throw;
                }
                report($"{StateName} session recovery {attempt}/{MaximumSessionRecoveries} for "
                    + $"{relativeUrl}: {error.Message}", -1, null);
                try
                {
                    var page = await openPage(report);
                    await page.ReloadAsync(new PageReloadOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = 45_000
                    });
                    await WaitForVerifiedRegistryAsync(page, ct, report);
                }
                catch (Exception reload) when (reload is PlaywrightException or TimeoutException) { }
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(15, 3 * attempt)), ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested && attempt < 4
                && error is JsonException)
            {
                report($"{StateName} fetch retry {attempt}/3 for {relativeUrl}: {error.Message}", -1, null);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(15, 3 * attempt)), ct);
            }
        }
    }

    internal static JsonElement ParseRegistryBody(string raw)
    {
            using var document = JsonDocument.Parse(raw);
            var body = document.RootElement;
            if (body.ValueKind == JsonValueKind.String)
            {
                var nested = body.GetString();
                if (string.IsNullOrWhiteSpace(nested))
                    throw new InvalidDataException($"{StateName} registry returned an empty text response.");
                try
                {
                    using var nestedDocument = JsonDocument.Parse(nested);
                    body = nestedDocument.RootElement;
                    if (body.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException(
                            $"{StateName} registry text response did not contain a JSON object.");
                    return ValidateRegistryBody(body).Clone();
                }
                catch (JsonException error)
                {
                    throw new InvalidDataException(
                        $"{StateName} registry returned an unexpected text response: {nested[..Math.Min(160, nested.Length)]}",
                        error);
                }
            }
            if (body.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{StateName} registry response is not a JSON object.");
            return ValidateRegistryBody(body).Clone();
    }

    private static JsonElement ValidateRegistryBody(JsonElement body)
    {
            if (!body.TryGetProperty("errorCode", out var code))
                return body;
            if (code.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"{StateName} registry error code has an unexpected type.");
            if (code.GetString() == "0")
                return body;
            throw new InvalidDataException($"{StateName} registry API error {code.GetString()}.");
    }
}

public sealed class OklahomaBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class OklahomaBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment,
    IOptions<OklahomaBulkCollectionOptions> options, ILogger<OklahomaBulkCollectionService> logger,
    BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new OklahomaOrecBulkRosterProvider(Path.Combine(environment.ContentRootPath,
            string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                ? Path.Combine("App_Data", "oklahoma-orec-bulk")
                : options.Value.ArchiveDirectory, "checkpoints")), schedules);
