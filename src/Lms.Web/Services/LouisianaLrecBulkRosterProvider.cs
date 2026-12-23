using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class LouisianaLrecBulkRosterProvider : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => LouisianaLrecBulkImportService.State;
    public string ArchiveFolder => "louisiana-lrec-bulk";
    public string ParserVersion => LouisianaLrecBulkImportService.ParserVersion;
    public string Layout => "Baton Rouge-bounded individual and entity capture; blank grid-only statuses remain unknown; not statewide";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => LouisianaLrecBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null) =>
        Task.FromResult(LouisianaLrecBulkImportService.CheckFile(path, file.Name, ct, progress));
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        LouisianaLrecBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<LouisianaLrecBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);
}

public sealed class LouisianaBulkCollectionOptions : FloridaBulkCollectionOptions;

public sealed class LouisianaBulkCollectionService(
    IServiceScopeFactory scopes, IHttpClientFactory clients, IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment, IOptions<LouisianaBulkCollectionOptions> options,
    ILogger<LouisianaBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new LouisianaLrecBulkRosterProvider(), schedules);
