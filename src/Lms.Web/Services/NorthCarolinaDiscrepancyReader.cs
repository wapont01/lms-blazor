using System.Text.Json;

namespace Lms.Web.Services;

public sealed record NorthCarolinaDiscrepancy(
    string Capture, string Prefix, string LicenseNumber, string ListingName,
    string Reason, int Attempts, DateTimeOffset LastCheckedAtUtc)
{
    public string SourceUrl => "https://license.ncrec.gov/ncrec/oecgi3.exe/O4W_WRAPPER"
        + "?ID=O4W_LIC_SHOW_DETAIL_CMP&LIC_NO=" + Uri.EscapeDataString(LicenseNumber);
}

public sealed record NorthCarolinaDiscrepancyReview(
    bool ArchiveAvailable, IReadOnlyList<NorthCarolinaDiscrepancy> Unresolved);

public sealed class NorthCarolinaDiscrepancyReader(string archiveRoot)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<NorthCarolinaDiscrepancyReview> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(archiveRoot))
            return new(false, []);

        var rows = new List<NorthCarolinaDiscrepancy>();
        foreach (var capture in Directory.EnumerateDirectories(archiveRoot))
        {
            var details = Path.Combine(capture, "details-by-prefix");
            if (!Directory.Exists(details)) continue;
            foreach (var prefix in Directory.EnumerateDirectories(details))
            {
                var discrepancies = Path.Combine(prefix, "discrepancies");
                if (!Directory.Exists(discrepancies)) continue;
                foreach (var path in Directory.EnumerateFiles(discrepancies, "*.json"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Permit the collector's atomic replacement while an admin reads the previous version.
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                    var evidence = await JsonSerializer.DeserializeAsync<Evidence>(stream, JsonOptions, cancellationToken)
                        ?? throw new InvalidDataException($"Empty discrepancy evidence: {path}");
                    if (evidence.ListingRecord is not { } listing || string.IsNullOrWhiteSpace(listing.Name)
                        || string.IsNullOrEmpty(listing.LicenseNumber)
                        || !listing.LicenseNumber.All(char.IsAsciiDigit)
                        || evidence.Attempts is not { Count: > 0 } attempts
                        || attempts.Any(attempt => attempt is null || string.IsNullOrWhiteSpace(attempt.Error)
                            || attempt.CapturedAtUtc == default))
                        throw new InvalidDataException($"Invalid discrepancy evidence: {path}");
                    if (evidence.ResolvedAtUtc is not null) continue;
                    var last = attempts.MaxBy(attempt => attempt.CapturedAtUtc)!;
                    rows.Add(new(Path.GetFileName(capture), Path.GetFileName(prefix),
                        listing.LicenseNumber, listing.Name, last.Error, attempts.Count, last.CapturedAtUtc));
                }
            }
        }
        return new(true, rows.OrderByDescending(row => row.LastCheckedAtUtc)
            .ThenBy(row => row.LicenseNumber, StringComparer.Ordinal).ToArray());
    }

    private sealed record Evidence
    {
        public required Listing ListingRecord { get; init; }
        public required List<Attempt> Attempts { get; init; }
        public DateTimeOffset? ResolvedAtUtc { get; init; }
    }

    private sealed record Listing
    {
        public required string LicenseNumber { get; init; }
        public required string Name { get; init; }
    }

    private sealed record Attempt
    {
        public required string Error { get; init; }
        public required DateTimeOffset CapturedAtUtc { get; init; }
    }
}
