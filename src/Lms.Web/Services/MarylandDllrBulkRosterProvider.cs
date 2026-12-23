using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class MarylandDllrBulkRosterProvider : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => MarylandDllrBulkImportService.State;
    public string ArchiveFolder => "maryland-dllr-bulk";
    public string ParserVersion => MarylandDllrBulkImportService.ParserVersion;
    public string Layout => "Baltimore linked-location active-query personal-license CSV; 306 successful location rosters and one explicit source error; not statewide";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => MarylandDllrBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null) =>
        Task.FromResult(MarylandDllrBulkImportService.CheckFile(path, ct, progress));
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        MarylandDllrBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<MarylandDllrBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);
}

public sealed class MarylandBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class MarylandBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<MarylandBulkCollectionOptions> options,
    ILogger<MarylandBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new MarylandDllrBulkRosterProvider(), schedules);
