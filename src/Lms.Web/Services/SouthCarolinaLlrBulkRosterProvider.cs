using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public sealed class SouthCarolinaLlrBulkRosterProvider : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => SouthCarolinaLlrBulkImportService.State;
    public string ArchiveFolder => "south-carolina-llr-bulk";
    public string ParserVersion => SouthCarolinaLlrBulkImportService.ParserVersion;
    public string Layout => "Four retained Columbia lookup JSON files; 11 offices and 102 related licenses; official complete roster request remains outstanding";
    public IReadOnlyList<FloridaBulkFileDefinition> Files => SouthCarolinaLlrBulkImportService.Definitions;
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) => Task.FromResult<long?>(null);
    public async Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null)
    {
        using var document = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
        if (file.Name == SouthCarolinaLlrBulkImportService.Files[0])
            return document.RootElement.GetProperty("classifications").GetArrayLength();
        return document.RootElement.GetProperty("firms").GetArrayLength();
    }
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) => SouthCarolinaLlrBulkImportService.ValidateArchiveAsync(root, ct, progress);
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        services.GetRequiredService<SouthCarolinaLlrBulkImportService>().ImportArchiveAsync(root, ct, progress, staged);
}

public sealed class SouthCarolinaBulkCollectionOptions : FloridaBulkCollectionOptions;
public sealed class SouthCarolinaBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<SouthCarolinaBulkCollectionOptions> options,
    ILogger<SouthCarolinaBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new SouthCarolinaLlrBulkRosterProvider(), schedules);
