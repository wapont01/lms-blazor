using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class MassachusettsDolBulkRosterProvider : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => MassachusettsDolBulkImportService.State;
    public string ArchiveFolder => "massachusetts-dol-bulk";
    public string ParserVersion => MassachusettsDolBulkImportService.ParserVersion;
    public string Layout => "Prepared partitioned eLIPSE individual captures plus explicit held rows; all captured statuses; business credentials remain a later phase";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => MassachusettsDolBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null) =>
        Task.FromResult(MassachusettsDolBulkImportService.CheckFile(path, file.Name, ct, progress));
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        MassachusettsDolBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<MassachusettsDolBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);
}

public sealed class MassachusettsBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class MassachusettsBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<MassachusettsBulkCollectionOptions> options,
    ILogger<MassachusettsBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new MassachusettsDolBulkRosterProvider(), schedules);
