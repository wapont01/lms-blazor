using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class MississippiMrecBulkRosterProvider(
    string? detailGapDirectory = null, string? checkpointRoot = null)
    : IBulkRosterProvider, IBulkRosterFileDownloader, IBulkRosterCheckpointProvider
{
    public BulkRosterResumePolicy ResumePolicy => new(
        TimeSpan.FromDays(30), true,
        "Validated listing/detail evidence is migrated and reused while its combined identity remains current.");
    public bool SupportsDownload => true;
    public TimeSpan DownloadTimeout => TimeSpan.FromHours(12);
    public string State => MississippiMrecCapture.State;
    public string ArchiveFolder => "mississippi-mrec-bulk";
    public string ParserVersion => MississippiMrecCapture.ParserVersion;
    public string Layout => "Complete MREC statewide Active listings plus exact-license detail queries; compact JSON evidence; all four scopes required";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => MississippiMrecCapture.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        var result = await MississippiMrecImportService.ValidateAsync(path, ct);
        progress?.Invoke(result.Rows.Count);
        return result.Rows.Count;
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => MississippiMrecImportService.ValidateBulkArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<MississippiMrecImportService>().ImportBulkArchiveAsync(root, ct, progress, staged);
    public Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress) =>
        DownloadFileAsync(client, path, file, ct, progress, (_, _, _) => { });

    public async Task<BulkRosterDownloadResult> DownloadFileAsync(HttpClient client, string path,
        FloridaBulkFileDefinition file, CancellationToken ct, Action<long, long?> progress,
        Action<string, long, long?> recordProgress)
    {
        if (file != Files[0] || File.Exists(path))
            throw new InvalidDataException("Unknown or existing Mississippi output file.");
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw new InvalidDataException("Mississippi collection requires anonymous public lookup.");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "mrec-captures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (checkpointRoot is not null)
        {
            Directory.CreateDirectory(checkpointRoot);
            await ScrapingCollectorKit.BeginCombinedCampaignAsync(
                checkpointRoot, State, ct);
        }
        var gaps = new CampaignDetailGaps(detailGapDirectory ?? Path.Combine(Path.GetDirectoryName(path)!, "unresolved-mrec"));
        var archiveRoot = Directory.GetParent(Path.GetDirectoryName(path)!)?.Parent?.FullName;
        var previous = archiveRoot is null || !File.Exists(Path.Combine(archiveRoot, "status.json"))
            ? null : Directory.EnumerateFiles(archiveRoot,
            MississippiMrecCapture.FileName, SearchOption.AllDirectories)
            .Where(file => file != path && File.Exists(Path.Combine(Path.GetDirectoryName(file)!, "completion.json")))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        var baselineRows = new Dictionary<string, MississippiVerifiedRow>(StringComparer.Ordinal);
        var baselineDetails = new Dictionary<string, (MississippiDetail Detail, byte[] Evidence, byte[]? Lookup)>(StringComparer.Ordinal);
        if (previous is not null)
        {
            var baseline = await MississippiMrecImportService.ValidateAsync(previous, ct);
            foreach (var row in baseline.Rows) baselineRows.Add(row.Number, row);
            using var zip = ZipFile.OpenRead(previous);
            async Task<byte[]> Bytes(string entry)
            {
                await using var stream = zip.GetEntry(entry)?.Open()
                    ?? throw new InvalidDataException("Missing validated baseline evidence.");
                using var memory = new MemoryStream();
                await stream.CopyToAsync(memory, ct);
                return memory.ToArray();
            }
            foreach (var kind in MississippiMrecCapture.Kinds)
            {
                var manifest = JsonSerializer.Deserialize<MississippiManifest>(await Bytes(kind + "/manifest.json"),
                    MississippiMrecCapture.JsonOptions)!;
                foreach (var detail in manifest.Details)
                {
                    var number = kind + "-" + MississippiMrecCapture.Numeric(detail.License, kind);
                    baselineDetails.Add(number, (detail, await Bytes(kind + "/" + detail.Evidence.File),
                        detail.Lookup is null ? null : await Bytes(kind + "/" + detail.Lookup.File)));
                }
            }
            recordProgress("Validated previous capture; unchanged detail evidence may be reused for up to 30 days", 0, null);
        }
        long retained = 0;
        long received = 0;
        long records = 0;
        var unresolved = 0;
        var manifests = new Dictionary<string, MississippiManifest>();
        var observed = new HashSet<string>(StringComparer.Ordinal);
        var currentIndex = new Dictionary<string, string>(StringComparer.Ordinal);
        var previousIndex = baselineRows.ToDictionary(pair => pair.Key,
            pair => ScrapingCollectorKit.ListingFingerprint(pair.Value.Fields,
                MississippiMrecCapture.JsonOptions),
            StringComparer.Ordinal);
        async Task<MississippiEvidence> Save(string kind, string name, byte[] bytes)
        {
            var compact = MississippiMrecCapture.Compact(bytes);
            retained += compact.Length;
            if (retained > 512L * 1024 * 1024) throw new InvalidDataException("Mississippi retained evidence exceeds 512 MiB.");
            var directory = Path.Combine(root, kind);
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!);
            if (drive.AvailableFreeSpace < 5L * 1024 * 1024 * 1024)
                throw new IOException("Less than 5 GiB free; Mississippi capture stopped before publication.");
            var evidence = new MississippiEvidence(name + ".json", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
                DateTime.UtcNow, MississippiMrecCapture.Format, compact.Length, Convert.ToHexString(SHA256.HashData(compact)));
            MississippiMrecCapture.ReadEvidence(compact, evidence);
            await File.WriteAllBytesAsync(Path.Combine(directory, evidence.File + ".tmp"), compact, ct);
            File.Move(Path.Combine(directory, evidence.File + ".tmp"), Path.Combine(directory, evidence.File));
            return evidence;
        }
        foreach (var kind in MississippiMrecCapture.Kinds)
        {
            ct.ThrowIfCancellationRequested();
            var url = MississippiMrecCapture.Url(kind);
            var directory = Path.Combine(root, kind);
            Directory.CreateDirectory(directory);
            var initialBytes = await ReadAsync(client, url, null, ct, recordProgress);
            received += initialBytes.Length;
            var initial = MississippiMrecCapture.Parse(Encoding.UTF8.GetString(initialBytes));
            if (!initial.Hidden.ContainsKey("__VIEWSTATE") || !initial.Hidden.ContainsKey("__EVENTVALIDATION"))
                throw new InvalidDataException("MREC anonymous search form changed or requires intervention.");
            var form = MississippiMrecCapture.SearchForm(initial, kind);
            var pages = new List<MississippiPage>();
            var details = new List<MississippiDetail>();
            var excluded = new List<MississippiExcluded>();
            var deferredRows = new List<(MississippiRow Row, int Page, int RowIndex)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var scopeGaps = 0;
            var content = await ReadAsync(client, url, form, ct, recordProgress);
            int? population = null;
            int? pageCount = null;
            async Task Checkpoint(bool complete)
            {
                var manifest = new MississippiManifest(url, new(kind, "ACTIVE", "", "", "", ""), complete,
                    pages.ToArray(), details.ToArray(), excluded.ToArray());
                manifests[kind] = manifest;
                var target = Path.Combine(directory, "manifest.json");
                await File.WriteAllTextAsync(target + ".tmp", JsonSerializer.Serialize(manifest, MississippiMrecCapture.JsonOptions), ct);
                File.Move(target + ".tmp", target, true);
            }
            for (var page = 1; ; page++)
            {
                ct.ThrowIfCancellationRequested();
                received += content.Length;
                var result = MississippiMrecCapture.Parse(Encoding.UTF8.GetString(content));
                population ??= result.Total;
                pageCount ??= result.PageCount;
                if (population is null or < 1 or > 10000 || pageCount != (population + 49) / 50
                    || result.Total != population || result.Page != page || result.PageCount != pageCount
                    || !result.Headers.SequenceEqual(MississippiMrecCapture.Headers(kind))
                    || result.Rows.Length != Math.Min(50, population.Value - (page - 1) * 50))
                    throw new InvalidDataException("Mississippi statewide query count, headers or page width changed.");
                pages.Add(new(await Save(kind, $"page-{page:D4}", content), page, population.Value,
                    pageCount.Value, result.Rows.Length));
                await Checkpoint(false);
                foreach (var (row, index) in result.Rows.Select((row, index) => (row, index)))
                {
                    if (kind == "C" && row.Fields[2].Trim().Length == 0)
                    {
                        excluded.Add(new(page, index + 1, row.Fields, "Missing license number"));
                        await Checkpoint(false);
                        recordProgress("Excluded unnumbered company; original listing evidence retained", records, null);
                        continue;
                    }
                    var numeric = MississippiMrecCapture.Numeric(row.Fields[2], kind);
                    var identity = kind + "-" + numeric;
                    if (!seen.Add(identity)) throw new InvalidDataException("Repeated Mississippi statewide license identity.");
                    observed.Add(identity);
                    currentIndex[identity] = ScrapingCollectorKit.ListingFingerprint(
                        row.Fields, MississippiMrecCapture.JsonOptions);
                    if (checkpointRoot is not null)
                    {
                        var checkpoint = await LoadCheckpointAsync<
                            MississippiCombinedDetail>(
                            ScrapingCollectorKit.CheckpointPath(
                                checkpointRoot, "details", identity), ct,
                            MississippiMrecCapture.JsonOptions);
                        var listingFingerprint = ScrapingCollectorKit.ListingFingerprint(
                            row.Fields, MississippiMrecCapture.JsonOptions);
                        if (checkpoint is not null
                            && !gaps.IsPending(identity)
                            && string.Equals(checkpoint.CombinedFingerprint,
                                ScrapingCollectorKit.CombinedFingerprint(
                                    listingFingerprint, checkpoint.Detail,
                                    MississippiMrecCapture.JsonOptions),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            var parsed = MississippiMrecCapture.Parse(
                                Encoding.UTF8.GetString(checkpoint.Detail.Detail));
                            MississippiVerifiedRow verified;
                            try { verified = MississippiMrecCapture.VerifyDetail(
                                kind, row, parsed); }
                            catch (InvalidDataException) { goto FetchDetail; }
                            details.Add(new(
                                await Save(kind, $"detail-{page:D4}-{index + 1:D2}",
                                    checkpoint.Detail.Detail),
                                checkpoint.Detail.Lookup is null ? null
                                    : await Save(kind, $"lookup-{page:D4}-{index + 1:D2}",
                                        checkpoint.Detail.Lookup),
                                numeric, page, index + 1, row.Fields[2].Trim().ToUpperInvariant(),
                                verified.Type, "Active", verified.Effective?.ToString("MM/dd/yyyy")
                                    ?? "", verified.Expiration?.ToString("MM/dd/yyyy") ?? "",
                                verified.OriginalIssue?.ToString("MM/dd/yyyy") ?? ""));
                            records++;
                            continue;
                        }
                    }
                FetchDetail:
                    if (!gaps.IsPending(identity) && baselineRows.TryGetValue(identity, out var oldRow)
                        && oldRow.Fields.Skip(1).SequenceEqual(row.Fields.Skip(1))
                        && baselineDetails.TryGetValue(identity, out var old)
                        && DateTime.UtcNow - old.Detail.Evidence.RetrievedAtUtc < TimeSpan.FromDays(30))
                    {
                        async Task<MississippiEvidence> Reuse(MississippiEvidence metadata, byte[] bytes, string name)
                        {
                            MississippiMrecCapture.ReadEvidence(bytes, metadata);
                            retained += bytes.Length;
                            if (retained > 512L * 1024 * 1024)
                                throw new InvalidDataException("Mississippi retained evidence exceeds 512 MiB.");
                            await File.WriteAllBytesAsync(Path.Combine(directory, name), bytes, ct);
                            return metadata with { File = name };
                        }
                        var evidence = await Reuse(old.Detail.Evidence, old.Evidence, $"detail-{page:D4}-{index + 1:D2}.json");
                        var reusedLookup = old.Detail.Lookup is null ? null : await Reuse(old.Detail.Lookup,
                            old.Lookup!, $"lookup-{page:D4}-{index + 1:D2}.json");
                        details.Add(old.Detail with { Evidence = evidence, Lookup = reusedLookup, Page = page,
                            Row = index + 1, License = row.Fields[2].Trim().ToUpperInvariant() });
                        if (checkpointRoot is not null)
                            await SaveCheckpointAsync(checkpointRoot, identity, row.Fields,
                                new(old.Evidence, old.Lookup), ct);
                        records++;
                        if (index + 1 == result.Rows.Length)
                            recordProgress($"{kind}: {details.Count}/{population}; unchanged details reused (original dates retained)", records, null);
                        continue;
                    }
                    if (row.Target.Length == 0) throw new InvalidDataException("Mississippi listing omitted a detail action.");
                    var fetched = await gaps.TryDetailAsync(identity, async () =>
                    {
                        var lookupBytes = await ReadAsync(client, url,
                            MississippiMrecCapture.SearchForm(initial, kind, numeric), ct, recordProgress);
                        var lookupHtml = Encoding.UTF8.GetString(lookupBytes);
                        CampaignDetailGaps.RejectAccessChallenge(lookupHtml);
                        var lookup = MississippiMrecCapture.Parse(lookupHtml);
                        MississippiRow matched;
                        try { matched = MississippiMrecCapture.ValidateLookup(kind, row, lookup); }
                        catch (InvalidDataException ex) { throw new RejectedCampaignDetail(ex.Message); }
                        var post = new Dictionary<string, string>(lookup.Hidden);
                        foreach (var pair in lookup.Selected) post[pair.Key] = pair.Value;
                        post["__EVENTTARGET"] = matched.Target;
                        post["__EVENTARGUMENT"] = "";
                        var detailBytes = await ReadAsync(client, url, post, ct, recordProgress);
                        if (lookupBytes.Length + detailBytes.Length > 1024 * 1024)
                            throw new InvalidDataException("MREC exact-license query exceeded the 1 MiB efficiency budget.");
                        var detailHtml = Encoding.UTF8.GetString(detailBytes);
                        CampaignDetailGaps.RejectAccessChallenge(detailHtml);
                        var parsed = MississippiMrecCapture.Parse(detailHtml);
                        try { return new ValidatedDetail(lookupBytes, detailBytes, parsed, MississippiMrecCapture.VerifyDetail(kind, row, parsed)); }
                        catch (InvalidDataException ex) { throw new RejectedCampaignDetail(ex.Message); }
                    }, message => recordProgress(message, records, null), ct, row.Fields[1].Trim());
                    if (fetched is null)
                    {
                        scopeGaps++;
                        unresolved++;
                        deferredRows.Add((row, page, index + 1));
                        continue;
                    }
                    string Value(string suffix)
                    {
                        var prefix = kind is "S" or "B" ? "ctl00_Main_lblIndvLicense"
                            : kind == "C" ? "ctl00_Main_lblRealEstateCompanyLicense" : "ctl00_Main_lblRealEstateBranchLicense";
                        return fetched.Parsed.Values[prefix + suffix];
                    }
                    details.Add(new(await Save(kind, $"detail-{page:D4}-{index + 1:D2}", fetched.DetailBytes),
                        await Save(kind, $"lookup-{page:D4}-{index + 1:D2}", fetched.LookupBytes), numeric, page, index + 1,
                        row.Fields[2].Trim().ToUpperInvariant(), kind is "S" or "B" ? fetched.Verified.Type : kind,
                        "Active", Value("EffDate"), Value("ExpDate"), Value("OrgIssueDate")));
                    if (checkpointRoot is not null)
                        await SaveCheckpointAsync(checkpointRoot, identity, row.Fields,
                            new(fetched.DetailBytes, fetched.LookupBytes), ct);
                    received += fetched.LookupBytes.Length + fetched.DetailBytes.Length;
                    records++;
                    await Checkpoint(false);
                    gaps.Resolve(identity);
                    recordProgress($"{kind}: page {page}/{pageCount}; {details.Count:N0}/{population:N0} full details; exact-license queries",
                        records, null);
                    progress(received, null);
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                }
                await Checkpoint(false);
                if (page == pageCount)
                {
                    if (deferredRows.Count > 0)
                    {
                        var deferredIds = deferredRows
                            .Select(item => kind + "-" + MississippiMrecCapture.Numeric(
                                item.Row.Fields[2], kind))
                            .ToHashSet(StringComparer.Ordinal);
                        var pending = (await gaps.ReadAsync(ct))
                            .Where(gap => deferredIds.Contains(gap.License))
                            .ToArray();
                        await gaps.RetryPendingOnceAsync(pending,
                            async (gap, retryToken) =>
                            {
                                var item = deferredRows.Single(candidate =>
                                    (kind + "-" + MississippiMrecCapture.Numeric(
                                        candidate.Row.Fields[2], kind))
                                    .Equals(gap.License, StringComparison.Ordinal));
                                var numeric = MississippiMrecCapture.Numeric(
                                    item.Row.Fields[2], kind);
                                var fetched = await gaps.RetryDeferredOnceAsync(gap, async () =>
                                {
                                    var lookupBytes = await ReadAsync(client, url,
                                        MississippiMrecCapture.SearchForm(initial, kind, numeric),
                                        retryToken, recordProgress);
                                    var lookupHtml = Encoding.UTF8.GetString(lookupBytes);
                                    CampaignDetailGaps.RejectAccessChallenge(lookupHtml);
                                    var lookup = MississippiMrecCapture.Parse(lookupHtml);
                                    MississippiRow matched;
                                    try { matched = MississippiMrecCapture.ValidateLookup(
                                        kind, item.Row, lookup); }
                                    catch (InvalidDataException error)
                                    {
                                        throw new RejectedCampaignDetail(error.Message);
                                    }
                                    var post = new Dictionary<string, string>(lookup.Hidden);
                                    foreach (var pair in lookup.Selected) post[pair.Key] = pair.Value;
                                    post["__EVENTTARGET"] = matched.Target;
                                    post["__EVENTARGUMENT"] = "";
                                    var detailBytes = await ReadAsync(client, url, post,
                                        retryToken, recordProgress);
                                    if (lookupBytes.Length + detailBytes.Length > 1024 * 1024)
                                        throw new InvalidDataException(
                                            "MREC exact-license query exceeded the 1 MiB efficiency budget.");
                                    var detailHtml = Encoding.UTF8.GetString(detailBytes);
                                    CampaignDetailGaps.RejectAccessChallenge(detailHtml);
                                    var parsed = MississippiMrecCapture.Parse(detailHtml);
                                    try
                                    {
                                        return new ValidatedDetail(lookupBytes, detailBytes, parsed,
                                            MississippiMrecCapture.VerifyDetail(kind, item.Row, parsed));
                                    }
                                    catch (InvalidDataException error)
                                    {
                                        throw new RejectedCampaignDetail(error.Message);
                                    }
                                }, retryToken);
                                if (fetched is null) return false;

                                string Value(string suffix)
                                {
                                    var prefix = kind is "S" or "B" ? "ctl00_Main_lblIndvLicense"
                                        : kind == "C" ? "ctl00_Main_lblRealEstateCompanyLicense"
                                        : "ctl00_Main_lblRealEstateBranchLicense";
                                    return fetched.Parsed.Values[prefix + suffix];
                                }
                                details.Add(new(
                                    await Save(kind,
                                        $"detail-{item.Page:D4}-{item.RowIndex:D2}",
                                        fetched.DetailBytes),
                                    await Save(kind,
                                        $"lookup-{item.Page:D4}-{item.RowIndex:D2}",
                                        fetched.LookupBytes),
                                    numeric, item.Page, item.RowIndex,
                                    item.Row.Fields[2].Trim().ToUpperInvariant(),
                                    kind is "S" or "B" ? fetched.Verified.Type : kind,
                                    "Active", Value("EffDate"), Value("ExpDate"),
                                    Value("OrgIssueDate")));
                                if (checkpointRoot is not null)
                                    await SaveCheckpointAsync(checkpointRoot, gap.License,
                                        item.Row.Fields,
                                        new(fetched.DetailBytes, fetched.LookupBytes), retryToken);
                                records++;
                                scopeGaps--;
                                unresolved--;
                                await Checkpoint(false);
                                await Task.Delay(TimeSpan.FromMilliseconds(250), retryToken);
                                return true;
                            },
                            (index, total, gap) => recordProgress(
                                $"{kind}: deferred detail retry {index:N0}/{total:N0}; {gap.License}",
                                records, null),
                            ct);
                        details.Sort((left, right) =>
                        {
                            var pageOrder = left.Page.CompareTo(right.Page);
                            return pageOrder != 0 ? pageOrder : left.Row.CompareTo(right.Row);
                        });
                    }
                    if (details.Count + excluded.Count + scopeGaps != population || seen.Count != details.Count + scopeGaps)
                        throw new InvalidDataException("Mississippi terminal unique count differs.");
                    await Checkpoint(scopeGaps == 0);
                    break;
                }
                var next = new Dictionary<string, string>(result.Hidden);
                foreach (var pair in result.Selected) next[pair.Key] = pair.Value;
                next["__EVENTTARGET"] = "ctl00$Main$lnkNextPage";
                next["__EVENTARGUMENT"] = "";
                content = await ReadAsync(client, url, next, ct, recordProgress);
            }
        }
        if (unresolved != 0) throw CampaignDetailGaps.Incomplete(unresolved);
        var statusObservations = new List<MississippiStatusObservation>();
        foreach (var old in baselineRows.Values.Where(r => !observed.Contains(r.Number)))
        {
            var url = MississippiMrecCapture.Url(old.Kind);
            var initialBytes = await ReadAsync(client, url, null, ct, recordProgress);
            var initial = MississippiMrecCapture.Parse(Encoding.UTF8.GetString(initialBytes));
            var query = MississippiMrecCapture.SearchForm(initial, old.Kind, MississippiMrecCapture.Numeric(old.Number, old.Kind));
            query["ctl00$Main$ddlLicenseStatus"] = "";
            var bytes = await ReadAsync(client, url, query, ct, recordProgress);
            var result = MississippiMrecCapture.Parse(Encoding.UTF8.GetString(bytes));
            var status = MississippiMrecCapture.VerifyStatusLookup(old.Kind, old.Number, result);
            var evidence = await Save(old.Kind, "status-" + old.Number, bytes);
            statusObservations.Add(new(old.Kind, old.Number, status, evidence));
            recordProgress($"{old.Number}: {(status ?? "not found; status unknown")} verified separately from Active listing", records, null);
        }
        foreach (var kind in MississippiMrecCapture.Kinds)
        {
            manifests[kind] = manifests[kind] with { StatusObservations = statusObservations.Where(o => o.Kind == kind).ToArray() };
            await File.WriteAllTextAsync(Path.Combine(root, kind, "manifest.json"),
                JsonSerializer.Serialize(manifests[kind], MississippiMrecCapture.JsonOptions), ct);
        }
        using (var zip = ZipFile.Open(path + ".tmp", ZipArchiveMode.Create))
            foreach (var (kind, manifest) in manifests)
            {
                ct.ThrowIfCancellationRequested();
                zip.CreateEntryFromFile(Path.Combine(root, kind, "manifest.json"), kind + "/manifest.json");
                foreach (var evidence in manifest.Pages.Select(p => p.Evidence).Concat(
                             manifest.Details.SelectMany(d => new[] { d.Evidence, d.Lookup }).OfType<MississippiEvidence>())
                             .Concat((manifest.StatusObservations ?? []).Select(o => o.Evidence)))
                    zip.CreateEntryFromFile(Path.Combine(root, kind, evidence.File), kind + "/" + evidence.File);
            }
        var verifiedArchive = await MississippiMrecImportService.ValidateAsync(path + ".tmp", ct);
        if (verifiedArchive.Rows.Count != records) throw new InvalidDataException("Mississippi packaged count differs.");
        File.Move(path + ".tmp", path);
        var delta = ScrapingCollectorKit.CompareListingIndexes(previousIndex, currentIndex);
        var length = new FileInfo(path).Length;
        if (checkpointRoot is not null)
            ScrapingCollectorKit.CompleteCombinedCampaign(checkpointRoot, State);
        progress(length, length);
        recordProgress($"Mississippi update complete; {delta.Added:N0} new, {delta.Changed:N0} changed, "
            + $"{delta.Unchanged:N0} unchanged, {delta.Removed:N0} removed", records, records);
        recordProgress("All four Active license scopes validated; staging transactional import", records, records);
        return new(length, null, null);
    }

    private sealed record ValidatedDetail(byte[] LookupBytes, byte[] DetailBytes, MississippiForm Parsed,
        MississippiVerifiedRow Verified);

    private static async Task<LoadedMississippiCheckpoint<T>?> LoadCheckpointAsync<T>(
        string path, CancellationToken ct, JsonSerializerOptions options) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
            var root = document.RootElement;
            if (!root.TryGetProperty("CombinedFingerprint", out var fingerprint)
                || !root.TryGetProperty("Detail", out var detailElement))
                return null;
            var detail = detailElement.Deserialize<T>(options);
            return detail is null ? null : new(detail, fingerprint.GetString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static Task SaveCheckpointAsync(string root, string identity, string[] listing,
        MississippiCombinedDetail detail, CancellationToken ct) =>
        ScrapingCollectorKit.SaveDetailCheckpointAsync(
            ScrapingCollectorKit.CheckpointPath(root, "details", identity),
            detail, ScrapingCollectorKit.ListingFingerprint(
                listing, MississippiMrecCapture.JsonOptions), ct,
            MississippiMrecCapture.JsonOptions);

    private sealed record MississippiCombinedDetail(byte[] Detail, byte[]? Lookup);
    private sealed record LoadedMississippiCheckpoint<T>(
        T Detail, string? CombinedFingerprint) where T : class;

    private static async Task<byte[]> ReadAsync(HttpClient client, string url, Dictionary<string, string>? form,
        CancellationToken ct, Action<string, long, long?> recordProgress)
    {
        var recovery = new CollectionRequestRecovery(message => recordProgress($"MREC: {message}", 0, null));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, url);
                if (form is not null) request.Content = new FormUrlEncodedContent(form);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.RequestMessage?.RequestUri?.AbsoluteUri != url || response.Headers.Location is not null
                    || !response.IsSuccessStatusCode && !CollectionRequestRecovery.IsTransientStatus(response.StatusCode))
                    throw new InvalidDataException("MREC response redirected, failed or requires user intervention.");
                CollectionRequestRecovery.EnsureSuccess(response, "MREC");
                if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri?.AbsoluteUri != url
                    || response.Headers.Location is not null || response.Content.Headers.ContentType?.MediaType != "text/html")
                    throw new InvalidDataException("MREC response redirected, failed or requires user intervention.");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var memory = new MemoryStream();
                var buffer = new byte[81920];
                int count;
                while ((count = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (memory.Length + count > MississippiMrecCapture.MaxResponse)
                        throw new InvalidDataException("MREC response exceeds 15 MiB.");
                    await memory.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                }
                return memory.ToArray();
            }
            catch (Exception error) when (CollectionRequestRecovery.IsRecoverable(error, ct))
            {
                if (!await recovery.WaitToRetryAsync(error, ct)) throw;
            }
        }
    }
}

public sealed class MississippiBulkCollectionOptions : FloridaBulkCollectionOptions
{
    public MississippiBulkCollectionOptions() => WeeklyEnabled = false;
}
public sealed class MississippiBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<MississippiBulkCollectionOptions> options,
    ILogger<MississippiBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new MississippiMrecBulkRosterProvider(
            CampaignDetailGaps.DirectoryFor(environment.ContentRootPath, "Mississippi"),
            Path.Combine(environment.ContentRootPath,
                string.IsNullOrWhiteSpace(options.Value.ArchiveDirectory)
                    ? Path.Combine("App_Data", "mississippi-mrec-bulk")
                    : options.Value.ArchiveDirectory, "checkpoints")), schedules);
