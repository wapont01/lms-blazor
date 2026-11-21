using Lms.Application.Services;

namespace Lms.Web.Services;

public sealed class NewHampshireOplcBulkRosterProvider : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => NewHampshireOplcBulkImportService.State;
    public string ArchiveFolder => "new-hampshire-oplc-bulk";
    public string ParserVersion => NewHampshireOplcBulkImportService.ParserVersion;
    public string Layout => "OPLC real-estate roster XLSX; active individuals, firms, branches and trade names imported; no affiliations inferred";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => NewHampshireOplcBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);

    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var rows = NewHampshireOplcBulkImportService.CheckFile(path);
        progress?.Invoke(rows);
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        NewHampshireOplcBulkImportService.ValidateArchiveAsync(root, ct, progress);

    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<NewHampshireOplcBulkImportService>()
            .ImportArchiveAsync(root, ct, progress, staged);
}
