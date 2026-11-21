using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lms.Application.Services;

namespace Lms.Web.Services;

public sealed class SouthDakotaFirmCityCollector(string checkpointRoot)
{
    private const string Prefix = "ctl00$ContentPlaceHolder1$";
    private static readonly Uri Source = new(SouthDakotaSdrecBulkImportService.FirmSourcePage);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private sealed record Checkpoint(string RunId, SouthDakotaFirmCityCapture Capture);

    public async Task<SouthDakotaFirmCityCapture> CollectAsync(HttpClient client, CancellationToken ct,
        Action<string, long, long?> progress)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = stop.Token;
        Directory.CreateDirectory(checkpointRoot);
        var session = new Session(client, progress);
        var initial = await session.ReadAsync(null, ct);
        var cities = SouthDakotaFirmCityCapture.CityOptions(initial.Read());
        var now = DateTimeOffset.UtcNow;
        var checkpointPath = Path.Combine(checkpointRoot, "checkpoint.json");
        Checkpoint? previous = null;
        if (File.Exists(checkpointPath))
        {
            previous = await ReadJsonAsync<Checkpoint>(checkpointPath, ct);
            if (!Guid.TryParseExact(previous.RunId, "N", out _) || previous.Capture is null)
                throw new InvalidDataException("Invalid firm city checkpoint.");
            if (previous.Capture.Cities is null || previous.Capture.InitialForm is null
                || !SouthDakotaFirmCityCapture.CityOptions(previous.Capture.InitialForm.Read()).SequenceEqual(previous.Capture.Cities))
                throw new InvalidDataException("Firm city checkpoint source options disagree.");
        }
        var resume = previous is not null && previous.Capture.StartedAtUtc <= now
            && now - previous.Capture.StartedAtUtc < TimeSpan.FromHours(24)
            && previous.Capture.Cities.SequenceEqual(cities)
            && !File.Exists(Path.Combine(checkpointRoot, previous.RunId, "completed.json"));
        var checkpoint = resume ? previous! : new Checkpoint(Guid.NewGuid().ToString("N"),
            new SouthDakotaFirmCityCapture(now, initial, cities, []));
        var directory = Path.Combine(checkpointRoot, checkpoint.RunId);
        Directory.CreateDirectory(directory);
        await WriteJsonAsync(checkpointPath, checkpoint, ct);
        var queries = new SouthDakotaFirmCityQuery?[cities.Length];
        var pending = new List<int>();
        for (var index = 0; index < cities.Length; index++)
        {
            var file = Path.Combine(directory, $"{index:D4}.json");
            if (resume && File.Exists(file))
            {
                var saved = await ReadJsonAsync<SouthDakotaFirmCityQuery>(file, ct);
                if (saved.City != cities[index]) throw new InvalidDataException("Checkpoint city order changed.");
                checkpoint.Capture.ValidateQuery(saved);
                if (saved.Error is null) queries[index] = saved;
                else
                {
                    File.Copy(file, Path.Combine(directory, $"{index:D4}-previous-{Guid.NewGuid():N}.json"));
                    pending.Add(index);
                }
            }
            else pending.Add(index);
        }
        var completed = cities.Length - pending.Count;
        progress(resume ? $"Resuming {completed:N0} verified city searches (24-hour observation window)"
            : $"Collecting firms by city only; {cities.Length:N0} listed cities", completed, cities.Length);
        var position = -1;
        var reportGate = new object();
        var workers = Enumerable.Range(0, 3).Select(async _ =>
        {
            var worker = new Session(client, (message, _, _) =>
            {
                lock (reportGate) progress(message, completed, cities.Length);
            });
            string? formHtml = null;
            while (true)
            {
                var next = Interlocked.Increment(ref position);
                if (next >= pending.Count) break;
                ct.ThrowIfCancellationRequested();
                var index = pending[next];
                var city = cities[index];
                var pages = new List<SouthDakotaFirmResponse>();
                string? error = null;
                SouthDakotaFirmResponse? errorResponse = null;
                SouthDakotaFirmResponse? unvalidatedResponse = null;
                var file = Path.Combine(directory, $"{index:D4}.json");
                try
                {
                    formHtml ??= (await worker.ReadAsync(null, ct)).Read();
                    var fields = Fields(formHtml, city);
                    fields[Prefix + "btnSearch"] = "Search ";
                    for (var pageIndex = 0; ; pageIndex++)
                    {
                        var response = await worker.ReadAsync(fields, ct);
                        unvalidatedResponse = response;
                        formHtml = response.Read();
                        var page = SouthDakotaFirmCityCapture.ParsePage(formHtml, city, pageIndex);
                        pages.Add(response);
                        unvalidatedResponse = null;
                        // Persist a resumable boundary only after the entire city is validated.
                        // Partial cities remain evidence and are restarted with a fresh form.
                        await WriteJsonAsync(file, new SouthDakotaFirmCityQuery(city, "", DateTimeOffset.UtcNow,
                            "City traversal interrupted before completion.", pages.ToArray()), ct);
                        if (pageIndex + 1 >= page.PageCount) break;
                        if (pageIndex >= 3_999) throw new InvalidDataException("Firm city page safety limit exceeded.");
                        fields = Fields(formHtml, city);
                        var nextTag = Regex.Matches(formHtml, "<input\\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeout)
                            .Select(m => m.Value).SingleOrDefault(tag => Attribute(tag, "title") == "Next Page");
                        var name = nextTag is null ? null : Attribute(nextTag, "name");
                        if (name is null) throw new InvalidDataException("Missing official firm Next Page action.");
                        fields[name] = Attribute(nextTag!, "value") ?? "";
                        await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
                    }
                }
                catch (CityHttpException ex) when (ex.RetryAfterUtc is null
                    && ex.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                        or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                {
                    error = ex.Message;
                    errorResponse = ex.Response;
                    formHtml = null;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException
                    or OperationCanceledException or InvalidDataException)
                {
                    await WriteJsonAsync(file, new SouthDakotaFirmCityQuery(city, "", DateTimeOffset.UtcNow,
                        ex.Message, pages.ToArray(), (ex as CityHttpException)?.Response ?? unvalidatedResponse), ct);
                    throw;
                }
                var query = new SouthDakotaFirmCityQuery(city, "", DateTimeOffset.UtcNow, error, pages.ToArray(), errorResponse);
                checkpoint.Capture.ValidateQuery(query);
                await WriteJsonAsync(file, query, ct);
                queries[index] = query;
                lock (reportGate)
                {
                    completed++;
                    progress($"City firms: {completed:N0}/{cities.Length:N0} searches; "
                        + $"{queries.Count(q => q?.Error is not null):N0} failed cities (not empty results)",
                        completed, cities.Length);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
            }
        }).ToArray();
        await Task.WhenAll(workers.Select(async worker =>
        {
            try { await worker; }
            catch
            {
                await stop.CancelAsync();
                throw;
            }
        }));
        var capture = checkpoint.Capture with
        {
            Queries = queries.Select(q => q ?? throw new InvalidDataException("Missing firm city query.")).ToArray()
        };
        var supplement = capture.ToSupplement();
        progress($"City firms validated: {supplement.ValidatedFirms().Count:N0} unique licenses; "
            + $"{supplement.CompletedCities.Length:N0} completed, {supplement.FailedCities.Length:N0} failed cities; partial coverage",
            cities.Length, cities.Length);
        // Keep failed-city checkpoints for subsequent retries; never reuse an all-success run as a fresh acquisition.
        if (supplement.FailedCities.Length == 0)
            await WriteJsonAsync(Path.Combine(directory, "completed.json"), new { completedAtUtc = DateTimeOffset.UtcNow }, ct);
        return capture;
    }

    private static Dictionary<string, string> Fields(string html, string city)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match tag in Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase, RegexTimeout))
        {
            var name = Attribute(tag.Value, "name");
            if (name is not null && Attribute(tag.Value, "type") is "hidden" or "text")
                fields.Add(name, Attribute(tag.Value, "value") ?? "");
        }
        if (!fields.TryGetValue("__VIEWSTATE", out var state) || state.Length == 0
            || !fields.TryGetValue("__EVENTVALIDATION", out var validation) || validation.Length == 0
            || !html.Contains("name=\"" + Prefix + "ddlCity\"", StringComparison.Ordinal))
            throw new InvalidDataException("Official firm city search form changed.");
        fields["__EVENTTARGET"] = "";
        fields["__EVENTARGUMENT"] = "";
        fields[Prefix + "txtFirmName"] = "";
        fields[Prefix + "ddlCity"] = city;
        return fields;
    }

    private static string? Attribute(string tag, string name)
    {
        var match = Regex.Match(tag, "\\b" + name + "=\"([^\"]*)\"", RegexOptions.IgnoreCase, RegexTimeout);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }

    private static async Task<T> ReadJsonAsync<T>(string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > SouthDakotaSdrecBulkImportService.MaxBytes)
            throw new InvalidDataException("City checkpoint exceeds safety limit.");
        await using var input = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(input, cancellationToken: ct)
            ?? throw new InvalidDataException("Empty firm city checkpoint.");
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        var temporary = path + ".next";
        await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(output, value, cancellationToken: ct);
        for (var attempt = 1; ; attempt++)
        {
            try { File.Move(temporary, path, true); return; }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct);
            }
        }
    }

    private sealed class CityHttpException(HttpStatusCode status, SouthDakotaFirmResponse response, DateTimeOffset? retryAfterUtc)
        : BulkRosterSourceException($"Official firm city search returned HTTP {(int)status}."
            + (retryAfterUtc is { } after ? $" Retry after {after:O}." : ""), status, retryAfterUtc)
    {
        public SouthDakotaFirmResponse Response { get; } = response;
    }

    private sealed class Session(HttpClient client, Action<string, long, long?> progress)
    {
        private readonly CookieContainer cookies = new();
        public async Task<SouthDakotaFirmResponse> ReadAsync(Dictionary<string, string>? fields, CancellationToken ct)
        {
            var recovery = new CollectionRequestRecovery(message => progress($"City request: {message}", 0, null));
            while (true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    using var request = new HttpRequestMessage(fields is null ? HttpMethod.Get : HttpMethod.Post, Source);
                    request.Headers.ConnectionClose = true;
                    var cookie = cookies.GetCookieHeader(Source);
                    if (cookie.Length > 0) request.Headers.Add("Cookie", cookie);
                    if (fields is not null) request.Content = new FormUrlEncodedContent(fields);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.RequestMessage?.RequestUri != Source)
                        throw new InvalidDataException("Firm city search redirected away from official source.");
                    if (response.Headers.TryGetValues("Set-Cookie", out var values))
                        foreach (var value in values) cookies.SetCookies(Source, value);
                    await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var output = new MemoryStream();
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        if (output.Length + read > 2 * 1024 * 1024) throw new InvalidDataException("Firm response exceeds 2 MiB.");
                        output.Write(buffer, 0, read);
                    }
                    var evidence = SouthDakotaFirmResponse.Create(output.ToArray());
                    // A city-specific SQL error is deterministic; retry that city on the next run, not three times now.
                    if (!response.IsSuccessStatusCode)
                    {
                        var retry = response.Headers.RetryAfter;
                        var after = retry?.Date ?? (retry?.Delta is { } delta ? DateTimeOffset.UtcNow.Add(delta) : (DateTimeOffset?)null);
                        throw new CityHttpException(response.StatusCode, evidence, after);
                    }
                    return evidence;
                }
                catch (Exception ex) when (ex is not CityHttpException && CollectionRequestRecovery.IsRecoverable(ex, ct))
                {
                    if (!await recovery.WaitToRetryAsync(ex, ct)) throw;
                }
            }
        }
    }
}
