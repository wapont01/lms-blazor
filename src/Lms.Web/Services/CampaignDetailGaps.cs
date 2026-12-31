using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lms.Web.Services;

public sealed record CampaignDetailGap(
    string License, string Reason, int Attempts, DateTimeOffset CheckedAtUtc, string? Name = null);

internal sealed class RejectedCampaignDetail(string reason) : Exception(reason);

internal sealed class CampaignDetailGaps(string directory)
{
    public static bool Supports(string state) =>
        !string.IsNullOrWhiteSpace(state)
        && state is "Arkansas" or "Georgia" or "Indiana" or "Louisiana" or "Minnesota" or "Mississippi" or "Nebraska" or "New Jersey" or "New Mexico"
            or "North Dakota" or "Oklahoma" or "Pennsylvania" or "South Dakota" or "Tennessee"
            or "North Carolina"
            or "Rhode Island" or "Washington" or "Wisconsin";

    public static string DirectoryFor(string contentRoot, string state) =>
        Path.Combine(contentRoot, "App_Data", "campaign-detail-gaps", state);

    // Reasons can embed license numbers or row indexes; remove them so identical failures group together.
    public static string ReasonCategory(string reason)
    {
        var category = System.Text.RegularExpressions.Regex.Replace(reason.Trim(), @"\s+at row \d+", "");
        category = System.Text.RegularExpressions.Regex.Replace(
            category, @"\s+for\s+[A-Za-z]{0,4}\d[\w-]*(?=\.?$)", "");
        return System.Text.RegularExpressions.Regex.Replace(category, @"\b[A-Za-z]{0,4}\d{4,}[\w-]*\b", "#");
    }

    public static IReadOnlyList<(string Reason, int Count)> SummarizeReasons(IEnumerable<CampaignDetailGap> rows) =>
        rows.GroupBy(row => ReasonCategory(row.Reason), StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.Key, group.Count()))
            .OrderByDescending(pair => pair.Item2).ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private string EntryPath(string license) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(license))) + ".json");

    public bool IsPending(string license) => File.Exists(EntryPath(license));

    public void Resolve(string license)
    {
        if (IsPending(license)) File.Delete(EntryPath(license));
    }

    public async Task DeferAsync(string license, string reason, CancellationToken ct, string? name = null,
        int attempts = 3)
    {
        Directory.CreateDirectory(directory);
        var target = EntryPath(license);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream,
                    new CampaignDetailGap(license, reason, attempts, DateTimeOffset.UtcNow, name),
                    cancellationToken: ct);
            await ScrapingCollectorKit.ReplaceAtomicallyAsync(temporary, target, ct);
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { }
        }
    }

    public async Task<T?> TryDetailAsync<T>(string license, Func<Task<T>> fetchAndValidate,
        Action<string> report, CancellationToken ct, string? name = null) where T : class
    {
        const int attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return await fetchAndValidate(); }
            catch (RejectedCampaignDetail error)
            {
                if (attempt < attempts)
                {
                    var wait = TimeSpan.FromSeconds(attempt);
                    report($"License #{license}: detail rejected; retrying in {wait.TotalSeconds}s.");
                    await Task.Delay(wait, ct);
                    continue;
                }

                await DeferAsync(license, error.Message, ct, name, attempts);
                report($"License #{license}: detail unresolved; continuing collection without it.");
                return null;
            }
        }
    }

    public async Task<T?> RetryDeferredOnceAsync<T>(CampaignDetailGap gap,
        Func<Task<T>> fetchAndValidate, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (!IsPending(gap.License)) return null;
        try
        {
            return await fetchAndValidate();
        }
        catch (RejectedCampaignDetail error)
        {
            await DeferAsync(gap.License, error.Message, ct, gap.Name, gap.Attempts + 1);
            return null;
        }
    }

    public async Task<int> RetryPendingOnceAsync(IEnumerable<CampaignDetailGap> candidates,
        Func<CampaignDetailGap, CancellationToken, Task<bool>> retry,
        Action<int, int, CampaignDetailGap> report, CancellationToken ct)
    {
        var pending = candidates
            .GroupBy(gap => gap.License, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(gap => gap.CheckedAtUtc).First())
            .Where(gap => IsPending(gap.License))
            .OrderBy(gap => gap.License, StringComparer.Ordinal)
            .ToArray();
        var resolved = 0;
        for (var index = 0; index < pending.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var gap = pending[index];
            if (!IsPending(gap.License)) continue;
            report(index + 1, pending.Length, gap);
            if (await retry(gap, ct))
            {
                Resolve(gap.License);
                resolved++;
            }
        }
        return resolved;
    }

    public async Task<IReadOnlyList<CampaignDetailGap>> ReadAsync(CancellationToken ct)
    {
        var rows = new List<CampaignDetailGap>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Delete);
                    var row = await JsonSerializer.DeserializeAsync<CampaignDetailGap>(stream, cancellationToken: ct)
                        ?? throw new InvalidDataException("Empty campaign review entry.");
                    if (string.IsNullOrWhiteSpace(row.License) || string.IsNullOrWhiteSpace(row.Reason))
                        throw new InvalidDataException("Invalid campaign review entry.");
                    rows.Add(row);
                }
                catch (FileNotFoundException) { /* Collection resolved the entry after enumeration. */ }
            }
        }
        catch (DirectoryNotFoundException) when (!Directory.Exists(directory)) { return []; }
        return rows.OrderByDescending(row => row.CheckedAtUtc).ToArray();
    }

    public static async Task<IReadOnlyList<CampaignDetailGap>> ReadVisibleAsync(
        string contentRoot, string state, CancellationToken ct)
    {
        var regular = await new CampaignDetailGaps(DirectoryFor(contentRoot, state))
            .ReadAsync(ct);
        var checkpoint = await ReadCollectorCheckpointsCachedAsync(
            Path.Combine(contentRoot, "App_Data"), state, ct);
        return regular.Concat(checkpoint)
            .GroupBy(row => row.License + "\n" + row.Reason, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(row => row.CheckedAtUtc)
                .First())
            .OrderByDescending(row => row.CheckedAtUtc)
            .ToArray();
    }

    private static readonly TimeSpan CheckpointScanTtl = TimeSpan.FromSeconds(45);
    private sealed class CheckpointScan
    {
        public IReadOnlyList<CampaignDetailGap> Rows = [];
        public DateTime FinishedUtc = DateTime.MinValue;
        public int Running;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CheckpointScan>
        CheckpointScans = new();

    // Large campaigns hold hundreds of thousands of checkpoint files, so a page render must never
    // wait on the directory walk: serve the last finished scan and refresh it in the background.
    private static Task<IReadOnlyList<CampaignDetailGap>> ReadCollectorCheckpointsCachedAsync(
        string appData, string state, CancellationToken ct)
    {
        var scan = CheckpointScans.GetOrAdd(appData + "|" + state, _ => new CheckpointScan());
        if (DateTime.UtcNow - scan.FinishedUtc > CheckpointScanTtl
            && Interlocked.CompareExchange(ref scan.Running, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    scan.Rows = await ReadCollectorCheckpointsAsync(appData, state, CancellationToken.None);
                    scan.FinishedUtc = DateTime.UtcNow;
                }
                catch (Exception)
                {
                    scan.FinishedUtc = DateTime.UtcNow;
                }
                finally { Volatile.Write(ref scan.Running, 0); }
            });
        }
        return Task.FromResult(scan.Rows);
    }

    private static async Task<IReadOnlyList<CampaignDetailGap>> ReadCollectorCheckpointsAsync(
        string appData, string state, CancellationToken ct)
    {
        var archiveFolder = state switch
        {
            "Arkansas" => "arkansas-arec-bulk",
            "Georgia" => "georgia-grec-bulk",
            "Indiana" => "indiana-pla-bulk",
            "Louisiana" => "louisiana-lrec-bulk",
            "Minnesota" => "minnesota-pulse-bulk",
            "Mississippi" => "mississippi-mrec-bulk",
            "Nebraska" => "nebraska-nrec-bulk",
            "New Jersey" => "new-jersey-njdobi-bulk",
            "New Mexico" => "new-mexico-rld-bulk",
            "North Carolina" => "north-carolina-ncrec-bulk",
            "North Dakota" => "north-dakota-ndrec-bulk",
            "Oklahoma" => "oklahoma-orec-bulk",
            "Pennsylvania" => "pennsylvania-pals-bulk",
            "Rhode Island" => "rhode-island-dbr-bulk",
            "South Dakota" => "south-dakota-sdrec-bulk",
            "Tennessee" => "tennessee-verify-bulk",
            "Wisconsin" => "wisconsin-dsps-bulk",
            _ => null
        };
        if (archiveFolder is null) return [];
        var root = Path.Combine(appData, archiveFolder, "checkpoints");
        if (!Directory.Exists(root)) return [];
        var rows = new List<CampaignDetailGap>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (path.Contains("browser-profile", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var info = new FileInfo(path);
                if (info.Length is <= 0 or > 2 * 1024 * 1024) continue;
                await using var stream = File.OpenRead(path);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (!TryReadDeferred(document.RootElement, out var license, out var reason,
                        out var name, out var attempts, out var checkedAtUtc))
                    continue;
                rows.Add(new(license, reason, attempts,
                    checkedAtUtc ?? info.LastWriteTimeUtc, name));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                // A collector may be atomically replacing its checkpoint while the UI refreshes.
            }
        }
        return rows;
    }

    private static bool TryReadDeferred(JsonElement root, out string license, out string reason,
        out string? name, out int attempts, out DateTimeOffset? checkedAtUtc)
    {
        license = "";
        reason = "";
        name = null;
        attempts = 3;
        checkedAtUtc = null;
        var detail = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("Detail", out var nested) ? nested : root;
        reason = String(detail, "ProfileError") ?? String(detail, "DetailError")
            ?? String(detail, "Error") ?? "";
        if (string.IsNullOrWhiteSpace(reason)) return false;
        license = String(detail, "LicenseReference") ?? String(detail, "LicenseNumber")
            ?? String(detail, "CredentialNumber") ?? String(detail, "Number")
            ?? "";
        if (string.IsNullOrWhiteSpace(license)) return false;
        name = String(detail, "Name") ?? String(detail, "PublishedName")
            ?? String(detail, "LicenseeName") ?? String(detail, "FullName");
        if (root.TryGetProperty("CapturedAtUtc", out var captured)
            && captured.ValueKind == JsonValueKind.String
            && captured.TryGetDateTimeOffset(out var capturedAt))
            checkedAtUtc = capturedAt;
        if (detail.TryGetProperty("Attempts", out var attempt)
            && attempt.TryGetInt32(out var attemptCount))
            attempts = attemptCount;
        return true;
    }

    private static string? String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static InvalidDataException Incomplete(int count) =>
        new($"Campaign pass finished with {count:N0} unresolved license details. Checkpoints were retained; no roster was published.");

    public static void RejectAccessChallenge(string html)
    {
        if (html.Contains("<title>Access denied", StringComparison.OrdinalIgnoreCase)
            || html.Contains("<title>Just a moment", StringComparison.OrdinalIgnoreCase)
            || html.Contains("human verification", StringComparison.OrdinalIgnoreCase)
            || html.Contains("access challenge", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The regulator returned an access challenge; collection requires intervention.");
    }
}
