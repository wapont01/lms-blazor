using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class WashingtonDolBulkRosterProvider : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => WashingtonDolBulkImportService.State;
    public string ArchiveFolder => "washington-dol-bulk";
    public string ParserVersion => WashingtonDolBulkImportService.ParserVersion;
    public string Layout => "Combined Seattle Active-only DOL campaign CSV; people and firms retained separately by exact published type; not statewide";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => WashingtonDolBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null) =>
        Task.FromResult(WashingtonDolBulkImportService.CheckFile(path, ct, progress));
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        WashingtonDolBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<WashingtonDolBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);
}

public sealed class WashingtonBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class WashingtonBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<WashingtonBulkCollectionOptions> options,
    ILogger<WashingtonBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new WashingtonDolBulkRosterProvider(), schedules);
