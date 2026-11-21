using Lms.Application.Services;

namespace Lms.Web.Services;

public sealed class KansasKrecBulkRosterProvider : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => KansasKrecBulkImportService.State;
    public string ArchiveFolder => "kansas-krec-bulk";
    public string ParserVersion => KansasKrecBulkImportService.ParserVersion;
    public string Layout => "Official monthly KREC Licensee Data.csv, all statuses; explicit active-company affiliations only; no firm status inferred";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => KansasKrecBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct, Action<long>? progress = null)
    {
        if (!Files.Contains(file)) throw new InvalidDataException("Unknown Kansas export.");
        return Task.FromResult(KansasKrecBulkImportService.CheckFile(path, ct, progress));
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => KansasKrecBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<KansasKrecBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);
}
