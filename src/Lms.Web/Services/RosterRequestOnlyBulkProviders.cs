using Lms.Application.Services;
using Microsoft.Extensions.Options;

namespace Lms.Web.Services;

public abstract class RosterRequestOnlyBulkProvider(string state, string page, string parser,
    string layout) : IBulkRosterProvider
{
    public bool SupportsDownload => false;
    public string State => state;
    public string ArchiveFolder => state.ToLowerInvariant().Replace(' ', '-') + "-bulk";
    public string ParserVersion => parser;
    public string Layout => layout;
    public IReadOnlyList<FloridaBulkFileDefinition> Files => [];
    public string? RowCountUrl => null;
    public Task<long?> GetPublishedRowsAsync(IHttpClientFactory clients, CancellationToken ct) =>
        Task.FromResult<long?>(null);
    public Task<long> CheckFileAsync(string path, FloridaBulkFileDefinition file, CancellationToken ct,
        Action<long>? progress = null) =>
        throw new InvalidOperationException($"An official {state} roster must be acquired before import.");
    public Task<IReadOnlyList<FloridaBulkManifestEntry>> ValidateAsync(string root, CancellationToken ct,
        Action<string, long, long>? progress) =>
        throw new InvalidOperationException($"An official {state} roster must be acquired before import.");
    public Task<Guid> ImportAsync(IServiceProvider services, string root, CancellationToken ct,
        Action<string, long, long>? progress, Action<long>? staged) =>
        throw new InvalidOperationException($"An official {state} roster must be acquired before import.");
    public string SourcePage => page;
}

public sealed class AlabamaRequestOnlyBulkRosterProvider()
    : RosterRequestOnlyBulkProvider("Alabama", RosterAcquisitionOnlySources.AlabamaPage,
        RosterAcquisitionOnlySources.AlabamaParser,
        "Blocked: official $10 Licensee or Company/Personnel list requires reCAPTCHA and purchase; no source roster retained");
public sealed class HawaiiRequestOnlyBulkRosterProvider()
    : RosterRequestOnlyBulkProvider("Hawaii", RosterAcquisitionOnlySources.HawaiiPage,
        RosterAcquisitionOnlySources.HawaiiParser,
        "Blocked: official complete roster purchase/request required; lookup caps and reCAPTCHA prevent a completeness guarantee");
public sealed class DistrictOfColumbiaRequestOnlyBulkRosterProvider()
    : RosterRequestOnlyBulkProvider("District of Columbia", RosterAcquisitionOnlySources.DistrictOfColumbiaPage,
        RosterAcquisitionOnlySources.DistrictOfColumbiaParser,
        "Blocked: no structured real-estate roster or acquisition manifest retained; official records/request path required");

public sealed class AlabamaBulkCollectionOptions : FloridaBulkCollectionOptions;
public sealed class AlabamaBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<AlabamaBulkCollectionOptions> options,
    ILogger<AlabamaBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new AlabamaRequestOnlyBulkRosterProvider(), schedules);

public sealed class HawaiiBulkCollectionOptions : FloridaBulkCollectionOptions;
public sealed class HawaiiBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<HawaiiBulkCollectionOptions> options,
    ILogger<HawaiiBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new HawaiiRequestOnlyBulkRosterProvider(), schedules);

public sealed class DistrictOfColumbiaBulkCollectionOptions : FloridaBulkCollectionOptions;
public sealed class DistrictOfColumbiaBulkCollectionService(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IHostApplicationLifetime lifetime, IWebHostEnvironment environment, IOptions<DistrictOfColumbiaBulkCollectionOptions> options,
    ILogger<DistrictOfColumbiaBulkCollectionService> logger, BulkCollectionScheduleStore? schedules = null)
    : BulkCollectionService(scopes, clients, lifetime, environment, options.Value, logger,
        new DistrictOfColumbiaRequestOnlyBulkRosterProvider(), schedules);
