using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class PuertoRicoPcsBulkRosterProvider : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => PuertoRicoPcsBulkImportService.State;
    public string ArchiveFolder => "puerto-rico-pcs-bulk";
    public string ParserVersion => PuertoRicoPcsBulkImportService.ParserVersion;
    public string Layout => "Two administrator-supplied complete PCS CSV captures: deduplicated all-status individuals and business entities; no affiliations inferred";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => PuertoRicoPcsBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null) =>
        Task.FromResult(PuertoRicoPcsBulkImportService.CheckFile(path, file.Name, ct, progress));
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        PuertoRicoPcsBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<PuertoRicoPcsBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);
}

public sealed class PuertoRicoBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class PuertoRicoBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<PuertoRicoBulkCollectionOptions> options,
    ILogger<PuertoRicoBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new PuertoRicoPcsBulkRosterProvider(), schedules);
