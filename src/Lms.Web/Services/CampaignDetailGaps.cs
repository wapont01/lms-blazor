using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lms.Web.Services;

public sealed record CampaignDetailGap(
    string License, string Reason, int Attempts, DateTimeOffset CheckedAtUtc, string? Name = null);

internal sealed class RejectedCampaignDetail(string reason) : Exception(reason);

internal sealed class CampaignDetailGaps(string directory)
{
    public static bool Supports(string state) => state is "Arkansas" or "Mississippi" or "North Dakota";

    public static string DirectoryFor(string contentRoot, string state) =>
        Path.Combine(contentRoot, "App_Data", "campaign-detail-gaps", state);

    private string EntryPath(string license) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(license))) + ".json");

    public bool IsPending(string license) => File.Exists(EntryPath(license));

    public void Resolve(string license)
    {
        if (IsPending(license)) File.Delete(EntryPath(license));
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
                    report($"Detail {license} rejected; retrying in {wait.TotalSeconds}s.");
                    await Task.Delay(wait, ct);
                    continue;
                }

                Directory.CreateDirectory(directory);
                var target = EntryPath(license);
                var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        await JsonSerializer.SerializeAsync(stream,
                            new CampaignDetailGap(license, error.Message, attempts, DateTimeOffset.UtcNow, name),
                            cancellationToken: ct);
                    File.Move(temporary, target, true);
                }
                finally { File.Delete(temporary); }
                report($"Unresolved detail {license}; continuing collection without it.");
                return null;
            }
        }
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
