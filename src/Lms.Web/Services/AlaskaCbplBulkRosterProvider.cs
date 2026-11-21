using Lms.Application.Services;

namespace Lms.Web.Services;

public sealed class AlaskaCbplBulkRosterProvider : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => AlaskaCbplBulkImportService.State;
    public string ArchiveFolder => "alaska-bulk";
    public string ParserVersion => AlaskaCbplBulkImportService.ParserVersion;
    public string Layout => "Administrator-supplied full CBPL professional CSV; all real-estate statuses and main/branch offices; no inferred relationships";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => AlaskaCbplBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct, Action<long>? progress = null)
    {
        if (!Files.Contains(file)) throw new InvalidDataException("Unknown Alaska export.");
        return Task.FromResult(AlaskaCbplBulkImportService.CheckFile(path, ct, progress));
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct, Action<string, long, long>? progress) =>
        AlaskaCbplBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<AlaskaCbplBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);
}
