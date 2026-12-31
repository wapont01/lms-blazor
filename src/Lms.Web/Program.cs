using Lms.Application.Services;
using Lms.Application.Data;
using Lms.Domain.Entities;
using Lms.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Lms.Web.Components;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using System.Data.Common;

if (args.Length > 0 && args[0] == "--tennessee-package-capture")
{
    if (args.Length is < 2 or > 3)
        throw new ArgumentException("Usage: --tennessee-package-capture <capture directory> [output ZIP path]");
    Console.WriteLine(await TennesseeVerifyImportService.PackageAsync(args[1], args.Length == 3 ? args[2] : null));
    return;
}

if (args.Length > 0 && args[0] == "--mississippi-import-capture")
{
    if (args.Length != 3)
        throw new ArgumentException("Usage: --mississippi-import-capture <complete capture ZIP> <existing database path>");
    if (!File.Exists(args[2])) throw new FileNotFoundException("Existing LMS database is required.", args[2]);
    await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseSqlite($"Data Source={Path.GetFullPath(args[2])}").Options);
    Console.WriteLine(await new MississippiMrecImportService(db).ImportAsync(args[1]));
    return;
}

if (args.Length > 0 && args[0] == "--georgia-import-individual-sample")
{
    if (args.Length != 3)
        throw new ArgumentException("Usage: --georgia-import-individual-sample <capture directory> <existing database path>");
    if (!File.Exists(args[2])) throw new FileNotFoundException("Existing LMS database is required.", args[2]);
    await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseSqlite($"Data Source={Path.GetFullPath(args[2])}").Options);
    Console.WriteLine(await new GeorgiaIndividualSampleImportService(db).ImportAsync(args[1]));
    return;
}

var builder = WebApplication.CreateBuilder(args);
if (builder.Environment.IsEnvironment("Testing"))
    builder.WebHost.UseStaticWebAssets();

var appDataDirectory = Path.Combine(builder.Environment.ContentRootPath, "App_Data");
Directory.CreateDirectory(appDataDirectory);
var configuredDatabasePath = builder.Configuration["Lms:DatabasePath"];
var environmentDatabasePath = Environment.GetEnvironmentVariable("LMS_DATABASE_PATH");
var databasePath = string.IsNullOrWhiteSpace(configuredDatabasePath)
    ? string.IsNullOrWhiteSpace(environmentDatabasePath)
        ? Path.Combine(appDataDirectory, "lms.db")
        : Path.GetFullPath(environmentDatabasePath)
    : Path.GetFullPath(configuredDatabasePath);

var databaseDirectory = Path.GetDirectoryName(databasePath);
if (!string.IsNullOrWhiteSpace(databaseDirectory))
{
    Directory.CreateDirectory(databaseDirectory);
}

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthorization();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/access-denied";
        options.Cookie.Name = "Lms.Web.Auth";
    });
builder.AddMetaSignIn();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 8,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlite($"Data Source={databasePath}"));

builder.Services.AddScoped<ICourseService, CourseService>();
builder.Services.AddScoped<IAuditLogService, AuditLogService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<IUserAccountService, UserAccountService>();
builder.Services.AddScoped<IAssessmentService, AssessmentService>();
builder.Services.AddScoped<IEnrollmentService, EnrollmentService>();
builder.Services.AddScoped<IDueDateReminderService, DueDateReminderService>();
builder.Services.AddScoped<IRegulatoryDirectoryService, RegulatoryDirectoryService>();
builder.Services.AddSingleton<RegulatoryStatisticsCache>();
builder.Services.AddSingleton<IRegulatoryLastRunSource, BulkCollectionLastRunSource>();
builder.Services.AddScoped<RegulatoryStatisticsService>();
builder.Services.AddSignalR();
builder.Services.AddSingleton(services => new NorthCarolinaDiscrepancyReader(
    Path.GetFullPath(builder.Configuration["NorthCarolinaCollection:ArchiveDirectory"]
        ?? Path.Combine("..", "docs", "NORTH CAROLINA", "LICENSING", "roster-archive"),
        services.GetRequiredService<IWebHostEnvironment>().ContentRootPath)));
builder.Services.AddHostedService<RegulatoryStatisticsWarmupService>();
builder.Services.AddSingleton(_ => new CollectionPowerSettings(Path.Combine(
    builder.Environment.ContentRootPath, builder.Configuration["CollectionPower:SettingsFilePath"]
        ?? Path.Combine("App_Data", "collection-power-settings.json"))));
builder.Services.AddSingleton(_ => new CollectionAlarmSettings(Path.Combine(
    builder.Environment.ContentRootPath, builder.Configuration["CollectionAlarm:SettingsFilePath"]
        ?? Path.Combine("App_Data", "collection-alarm-settings.json"))));
builder.Services.AddSingleton(_ => new LicenseTypeSelection(Path.Combine(
    builder.Environment.ContentRootPath, "App_Data", "collection-type-selection.json")));
var regulatoryCollections = new RegulatoryCollectionOptions();
builder.Configuration.GetSection("RegulatoryCollections").Bind(regulatoryCollections);
regulatoryCollections.Validate();
builder.Services.AddSingleton(regulatoryCollections);
var scheduleFilePath = builder.Configuration["BulkCollectionSchedules:FilePath"];
builder.Services.AddSingleton(_ => new BulkCollectionScheduleStore(string.IsNullOrWhiteSpace(scheduleFilePath)
    ? Path.Combine(builder.Environment.ContentRootPath, "App_Data", "bulk-collection-schedules.json")
    : Path.GetFullPath(scheduleFilePath)));
var collectionControl = new CollectionControlCenterOptions();
builder.Configuration.GetSection("CollectionControlCenter").Bind(collectionControl);
if (collectionControl.MaximumConcurrentCollectors < 1
    || collectionControl.MaximumConcurrentBrowserCollectors < 1
    || collectionControl.MaximumConcurrentBrowserCollectors > collectionControl.MaximumConcurrentCollectors
    || collectionControl.MinimumFreeSpaceBytes < 1)
    throw new InvalidOperationException("Collection control concurrency and free-space settings are invalid.");
builder.Services.AddSingleton(
    Microsoft.Extensions.Options.Options.Create(collectionControl));
builder.Services.AddSingleton<CollectionQueueCoordinator>();
builder.Services.AddHostedService(services => services.GetRequiredService<CollectionQueueCoordinator>());
builder.Services.AddSingleton<CollectionControlCenterService>();
builder.Services.AddHostedService<CollectionDashboardPublisher>();
builder.Services.AddSingleton<ColoradoDoraDisplaySelectionStore>();
builder.Services.AddSingleton<IColoradoDoraLicenseTypeSelection>(services =>
    services.GetRequiredService<ColoradoDoraDisplaySelectionStore>());
builder.Services.AddHttpClient<IRegulatoryCollectionClient, RegulatoryCollectionClient>(client =>
    client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
var floridaBulk = new FloridaBulkCollectionOptions();
builder.Configuration.GetSection("FloridaBulk").Bind(floridaBulk);
if (floridaBulk.RefreshDays is < 1 or > 365)
    throw new InvalidOperationException("Florida bulk refresh days must be between 1 and 365.");
builder.Services.AddSingleton(floridaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<FloridaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(floridaBulk));
builder.Services.AddScoped<FloridaBulkImportService>();
builder.Services.AddSingleton<FloridaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<FloridaBulkCollectionService>());
builder.Services.AddScoped<FloridaBulkBrowseService>();
builder.Services.AddScoped<FloridaBulkAlertService>();
var texasBulk = new TexasBulkCollectionOptions();
builder.Configuration.GetSection("TexasBulk").Bind(texasBulk);
builder.Services.AddSingleton(texasBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<TexasBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(texasBulk));
builder.Services.AddScoped<TexasBulkImportService>();
builder.Services.AddScoped<TexasBulkBrowseService>();
builder.Services.AddScoped<NevadaNredBulkImportService>();
builder.Services.AddScoped<NevadaBulkBrowseService>();
var nevadaBulk = new NevadaBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("NevadaBulk").Bind(nevadaBulk);
builder.Services.AddSingleton(nevadaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<NevadaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(nevadaBulk));
builder.Services.AddSingleton<NevadaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<NevadaBulkCollectionService>());
builder.Services.AddHttpClient("NevadaBulk", client => client.Timeout = TimeSpan.FromMinutes(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<NevadaBulkRefreshBackgroundService>();
// NY DOS posts the dataset daily.
var newYorkBulk = new NewYorkBulkCollectionOptions { RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("NewYorkBulk").Bind(newYorkBulk);
builder.Services.AddSingleton(newYorkBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<NewYorkBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(newYorkBulk));
builder.Services.AddScoped<NewYorkDosBulkImportService>();
builder.Services.AddSingleton<NewYorkBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<NewYorkBulkCollectionService>());
builder.Services.AddHttpClient("New YorkBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<NewYorkBulkRefreshBackgroundService>();
// ADRE generates its lists on demand from the live license database.
var arizonaBulk = new ArizonaBulkCollectionOptions { RefreshDays = 7, StaleAfterDays = 8 };
builder.Configuration.GetSection("ArizonaBulk").Bind(arizonaBulk);
builder.Services.AddSingleton(arizonaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<ArizonaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(arizonaBulk));
builder.Services.AddScoped<ArizonaAdreBulkImportService>();
builder.Services.AddSingleton<ArizonaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<ArizonaBulkCollectionService>());
builder.Services.AddHttpClient("ArizonaBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<ArizonaBulkRefreshBackgroundService>();
// CT DCP posts its open-data license datasets daily.
var connecticutBulk = new ConnecticutBulkCollectionOptions { RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("ConnecticutBulk").Bind(connecticutBulk);
builder.Services.AddSingleton(connecticutBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<ConnecticutBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(connecticutBulk));
builder.Services.AddScoped<ConnecticutDcpBulkImportService>();
builder.Services.AddSingleton<ConnecticutBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<ConnecticutBulkCollectionService>());
builder.Services.AddHttpClient("ConnecticutBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<ConnecticutBulkRefreshBackgroundService>();
// OREA generates its free licensee rosters on request through an ASP.NET form; cookies are handled per download.
var oregonBulk = new OregonBulkCollectionOptions { RefreshDays = 7, StaleAfterDays = 8 };
builder.Configuration.GetSection("OregonBulk").Bind(oregonBulk);
builder.Services.AddSingleton(oregonBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<OregonBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(oregonBulk));
builder.Services.AddScoped<OregonOreaBulkImportService>();
builder.Services.AddSingleton<OregonBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<OregonBulkCollectionService>());
builder.Services.AddHttpClient("OregonBulk", client =>
    {
        client.Timeout = TimeSpan.FromMinutes(20);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; LMS-RosterCollector/1.0)");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHostedService<OregonBulkRefreshBackgroundService>();
// DE DPR's statewide professional licensing dataset is published daily; only real estate and appraiser rows are requested.
var delawareBulk = new DelawareBulkCollectionOptions { RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("DelawareBulk").Bind(delawareBulk);
builder.Services.AddSingleton(delawareBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<DelawareBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(delawareBulk));
builder.Services.AddScoped<DelawareDprBulkImportService>();
builder.Services.AddSingleton<DelawareBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<DelawareBulkCollectionService>());
builder.Services.AddHttpClient("DelawareBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<DelawareBulkRefreshBackgroundService>();
// IL IDFPR's statewide professional licensing dataset is published daily; real estate and appraisal rows are requested, excluding course approvals.
var illinoisBulk = new IllinoisBulkCollectionOptions { RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("IllinoisBulk").Bind(illinoisBulk);
builder.Services.AddSingleton(illinoisBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<IllinoisBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(illinoisBulk));
builder.Services.AddScoped<IllinoisIdfprBulkImportService>();
builder.Services.AddSingleton<IllinoisBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<IllinoisBulkCollectionService>());
builder.Services.AddHttpClient("IllinoisBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<IllinoisBulkRefreshBackgroundService>();
// DPOR updates its regulant lists every 5 business days (usually Mondays); the site rejects requests without a browser user agent.
var virginiaBulk = new VirginiaBulkCollectionOptions { RefreshDays = 7, StaleAfterDays = 8 };
builder.Configuration.GetSection("VirginiaBulk").Bind(virginiaBulk);
builder.Services.AddSingleton(virginiaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<VirginiaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(virginiaBulk));
builder.Services.AddScoped<VirginiaDporBulkImportService>();
builder.Services.AddSingleton<VirginiaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<VirginiaBulkCollectionService>());
builder.Services.AddHttpClient("VirginiaBulk", client =>
    {
        client.Timeout = TimeSpan.FromMinutes(20);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; LMS-RosterCollector/1.0)");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<VirginiaBulkRefreshBackgroundService>();
var michiganBulk = new MichiganBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("MichiganBulk").Bind(michiganBulk);
builder.Services.AddSingleton(michiganBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<MichiganBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(michiganBulk));
builder.Services.AddScoped<MichiganLaraBulkImportService>();
builder.Services.AddSingleton<MichiganBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<MichiganBulkCollectionService>());
builder.Services.AddHttpClient("MichiganBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHostedService<MichiganBulkRefreshBackgroundService>();
var westVirginiaBulk = new WestVirginiaBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 35 };
builder.Configuration.GetSection("WestVirginiaBulk").Bind(westVirginiaBulk);
builder.Services.AddSingleton(westVirginiaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<WestVirginiaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(westVirginiaBulk));
builder.Services.AddScoped<WestVirginiaRecBulkImportService>();
builder.Services.AddSingleton<WestVirginiaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<WestVirginiaBulkCollectionService>());
builder.Services.AddHttpClient("West VirginiaBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<WestVirginiaBulkRefreshBackgroundService>();
var maineBulk = new MaineBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("MaineBulk").Bind(maineBulk);
builder.Services.AddSingleton(maineBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<MaineBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(maineBulk));
builder.Services.AddScoped<MaineAlmsBulkImportService>();
builder.Services.AddSingleton<MaineBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<MaineBulkCollectionService>());
builder.Services.AddHttpClient("MaineBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHostedService<MaineBulkRefreshBackgroundService>();
var vermontBulk = new VermontBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("VermontBulk").Bind(vermontBulk);
builder.Services.AddSingleton(vermontBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<VermontBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(vermontBulk));
builder.Services.AddScoped<VermontOprBulkImportService>();
builder.Services.AddSingleton<VermontBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<VermontBulkCollectionService>());
builder.Services.AddHttpClient("VermontBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHostedService<VermontBulkRefreshBackgroundService>();
builder.Services.AddScoped<MontanaRreBulkImportService>();
builder.Services.AddSingleton<MontanaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<MontanaBulkCollectionService>());
var idahoBulk = new IdahoBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("IdahoBulk").Bind(idahoBulk);
builder.Services.AddSingleton(idahoBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<IdahoBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(idahoBulk));
builder.Services.AddScoped<IdahoDoplBulkImportService>();
builder.Services.AddSingleton<IdahoBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<IdahoBulkCollectionService>());
builder.Services.AddHttpClient("IdahoBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHostedService<IdahoBulkRefreshBackgroundService>();
var kentuckyBulk = new KentuckyBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("KentuckyBulk").Bind(kentuckyBulk);
builder.Services.AddSingleton(kentuckyBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<KentuckyBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(kentuckyBulk));
builder.Services.AddScoped<KentuckyOopBulkImportService>();
builder.Services.AddSingleton<KentuckyBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<KentuckyBulkCollectionService>());
builder.Services.AddHttpClient("KentuckyBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHostedService<KentuckyBulkRefreshBackgroundService>();
var wyomingBulk = new WyomingBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("WyomingBulk").Bind(wyomingBulk);
builder.Services.AddSingleton(wyomingBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<WyomingBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(wyomingBulk));
builder.Services.AddScoped<WyomingWrecBulkImportService>();
builder.Services.AddSingleton<WyomingBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<WyomingBulkCollectionService>());
builder.Services.AddHttpClient("WyomingBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHostedService<WyomingBulkRefreshBackgroundService>();
var rhodeIslandBulk = new RhodeIslandBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 1, StaleAfterDays = 2 };
builder.Configuration.GetSection("RhodeIslandBulk").Bind(rhodeIslandBulk);
builder.Services.AddSingleton(rhodeIslandBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<RhodeIslandBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(rhodeIslandBulk));
builder.Services.AddScoped<RhodeIslandDbrBulkImportService>();
builder.Services.AddSingleton<RhodeIslandBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<RhodeIslandBulkCollectionService>());
builder.Services.AddHttpClient("Rhode IslandBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHostedService<RhodeIslandBulkRefreshBackgroundService>();
builder.Services.AddSingleton<TexasBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<TexasBulkCollectionService>());
builder.Services.AddHttpClient("TexasBulk", client => client.Timeout = TimeSpan.FromMinutes(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<TexasBulkRefreshBackgroundService>();
var californiaBulk = new CaliforniaBulkCollectionOptions();
builder.Configuration.GetSection("CaliforniaBulk").Bind(californiaBulk);
builder.Services.AddSingleton(californiaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<CaliforniaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(californiaBulk));
builder.Services.AddScoped<CaliforniaBulkImportService>();
builder.Services.AddScoped<CaliforniaBulkBrowseService>();
builder.Services.AddSingleton<CaliforniaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<CaliforniaBulkCollectionService>());
builder.Services.AddHttpClient("CaliforniaBulk", client => client.Timeout = TimeSpan.FromMinutes(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<CaliforniaBulkRefreshBackgroundService>();
var coloradoDoraBulk = new ColoradoDoraBulkCollectionOptions();
builder.Configuration.GetSection("ColoradoDoraBulk").Bind(coloradoDoraBulk);
builder.Services.AddSingleton(coloradoDoraBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<ColoradoDoraBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(coloradoDoraBulk));
builder.Services.AddScoped<ColoradoDoraBulkImportService>();
builder.Services.AddSingleton<ColoradoDoraBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<ColoradoDoraBulkCollectionService>());
builder.Services.AddHttpClient("ColoradoBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<ColoradoDoraBulkRefreshBackgroundService>();
builder.Services.AddHostedService<ColoradoDoraBaselineBootstrapService>();
builder.Services.AddHttpClient("FloridaBulk", client => client.Timeout = TimeSpan.FromMinutes(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<FloridaBulkRefreshBackgroundService>();
builder.Services.AddScoped<AlaskaCbplBulkImportService>();
builder.Services.AddSingleton<AlaskaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<AlaskaBulkCollectionService>());
builder.Services.AddScoped<AlaskaBulkBrowseService>();
var ohioBulk = new OhioBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("OhioBulk").Bind(ohioBulk);
builder.Services.AddSingleton(ohioBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<OhioBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(ohioBulk));
builder.Services.AddScoped<OhioBulkImportService>();
builder.Services.AddSingleton<OhioBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<OhioBulkCollectionService>());
builder.Services.AddHttpClient("OhioBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<OhioBulkRefreshBackgroundService>();
var newHampshireBulk = new NewHampshireBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("NewHampshireBulk").Bind(newHampshireBulk);
builder.Services.AddSingleton(newHampshireBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<NewHampshireBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(newHampshireBulk));
builder.Services.AddScoped<NewHampshireOplcBulkImportService>();
builder.Services.AddSingleton<NewHampshireBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<NewHampshireBulkCollectionService>());
builder.Services.AddHttpClient("New HampshireBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<NewHampshireBulkRefreshBackgroundService>();
var arkansasBulk = new ArkansasBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("ArkansasBulk").Bind(arkansasBulk);
arkansasBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(arkansasBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<ArkansasBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(arkansasBulk));
builder.Services.AddScoped<ArkansasArecBulkImportService>();
builder.Services.AddSingleton<ArkansasBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<ArkansasBulkCollectionService>());
builder.Services.AddHttpClient("ArkansasBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<ArkansasBulkRefreshBackgroundService>();
var northDakotaBulk = new NorthDakotaBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("NorthDakotaBulk").Bind(northDakotaBulk);
builder.Services.AddSingleton(northDakotaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<NorthDakotaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(northDakotaBulk));
builder.Services.AddScoped<NorthDakotaNdrecBulkImportService>();
builder.Services.AddSingleton<NorthDakotaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<NorthDakotaBulkCollectionService>());
builder.Services.AddHttpClient("North DakotaBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<NorthDakotaBulkRefreshBackgroundService>();
var kansasBulk = new KansasBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("KansasBulk").Bind(kansasBulk);
builder.Services.AddSingleton(kansasBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<KansasBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(kansasBulk));
builder.Services.AddScoped<KansasKrecBulkImportService>();
builder.Services.AddSingleton<KansasBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<KansasBulkCollectionService>());
builder.Services.AddHttpClient("KansasBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
var utahBulk = new UtahBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("UtahBulk").Bind(utahBulk);
builder.Services.AddSingleton(utahBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<UtahBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(utahBulk));
builder.Services.AddScoped<UtahDreBulkImportService>();
builder.Services.AddSingleton<UtahBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<UtahBulkCollectionService>());
builder.Services.AddHttpClient("UtahBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<UtahBulkRefreshBackgroundService>();
var iowaBulk = new IowaBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("IowaBulk").Bind(iowaBulk);
builder.Services.AddSingleton(iowaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<IowaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(iowaBulk));
builder.Services.AddScoped<IowaPlbBulkImportService>();
builder.Services.AddSingleton<IowaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<IowaBulkCollectionService>());
builder.Services.AddHttpClient("IowaBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<IowaBulkRefreshBackgroundService>();
var southDakotaBulk = new SouthDakotaBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("SouthDakotaBulk").Bind(southDakotaBulk);
builder.Services.AddSingleton(southDakotaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<SouthDakotaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(southDakotaBulk));
builder.Services.AddScoped<SouthDakotaSdrecBulkImportService>();
builder.Services.AddSingleton<SouthDakotaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<SouthDakotaBulkCollectionService>());
builder.Services.AddHttpClient("South DakotaBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<SouthDakotaBulkRefreshBackgroundService>();
var nebraskaBulk = new NebraskaBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("NebraskaBulk").Bind(nebraskaBulk);
nebraskaBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(nebraskaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<NebraskaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(nebraskaBulk));
builder.Services.AddScoped<NebraskaNrecBulkImportService>();
builder.Services.AddSingleton<NebraskaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<NebraskaBulkCollectionService>());
builder.Services.AddHttpClient("NebraskaBulk", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
var puertoRicoBulk = new PuertoRicoBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("PuertoRicoBulk").Bind(puertoRicoBulk);
puertoRicoBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(puertoRicoBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<PuertoRicoBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(puertoRicoBulk));
builder.Services.AddScoped<PuertoRicoPcsBulkImportService>();
builder.Services.AddSingleton<PuertoRicoBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<PuertoRicoBulkCollectionService>());
var massachusettsBulk = new MassachusettsBulkCollectionOptions
    { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("MassachusettsBulk").Bind(massachusettsBulk);
massachusettsBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(massachusettsBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<MassachusettsBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(massachusettsBulk));
builder.Services.AddScoped<MassachusettsDolBulkImportService>();
builder.Services.AddScoped<MassachusettsDolLiveCapture>();
builder.Services.AddSingleton<MassachusettsBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services =>
    services.GetRequiredService<MassachusettsBulkCollectionService>());
var indianaBulk = new IndianaBulkCollectionOptions
    { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("IndianaBulk").Bind(indianaBulk);
indianaBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(indianaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<IndianaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(indianaBulk));
builder.Services.AddScoped<IndianaPlaBulkImportService>();
builder.Services.AddSingleton<IndianaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services =>
    services.GetRequiredService<IndianaBulkCollectionService>());
builder.Services.AddHttpClient("IndianaBulk", client =>
    {
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LMS-Indiana-PLA-Evidence-Collector/1.0");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    });
var northCarolinaBulk = new NorthCarolinaBulkCollectionOptions
    { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("NorthCarolinaBulk").Bind(northCarolinaBulk);
northCarolinaBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(northCarolinaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<NorthCarolinaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(northCarolinaBulk));
builder.Services.AddScoped<NorthCarolinaNcrecBulkImportService>();
builder.Services.AddSingleton<NorthCarolinaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services =>
    services.GetRequiredService<NorthCarolinaBulkCollectionService>());
builder.Services.AddHttpClient("North CarolinaBulk", client =>
    {
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LMS-NCREC-Evidence-Collector/1.0");
    })
    .ConfigurePrimaryHttpMessageHandler(() =>
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
var washingtonBulk = new WashingtonBulkCollectionOptions
    { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("WashingtonBulk").Bind(washingtonBulk);
washingtonBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(washingtonBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<WashingtonBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(washingtonBulk));
builder.Services.AddScoped<WashingtonDolBulkImportService>();
builder.Services.AddScoped<WashingtonDolLiveCapture>();
builder.Services.AddSingleton<WashingtonBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services =>
    services.GetRequiredService<WashingtonBulkCollectionService>());
builder.Services.AddHttpClient("WashingtonBulk", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() =>
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
var louisianaBulk = new LouisianaBulkCollectionOptions
    { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("LouisianaBulk").Bind(louisianaBulk);
louisianaBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(louisianaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<LouisianaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(louisianaBulk));
builder.Services.AddScoped<LouisianaLrecBulkImportService>();
builder.Services.AddScoped<LouisianaLrecLiveCapture>();
builder.Services.AddSingleton<LouisianaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services =>
    services.GetRequiredService<LouisianaBulkCollectionService>());
builder.Services.AddHttpClient("LouisianaBulk", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() =>
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
var marylandBulk = new MarylandBulkCollectionOptions
    { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("MarylandBulk").Bind(marylandBulk);
marylandBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(marylandBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<MarylandBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(marylandBulk));
builder.Services.AddScoped<MarylandDllrBulkImportService>();
builder.Services.AddScoped<MarylandDllrLiveCapture>();
builder.Services.AddSingleton<MarylandBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services =>
    services.GetRequiredService<MarylandBulkCollectionService>());
builder.Services.AddHttpClient("MarylandBulk", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() =>
        new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
var minnesotaBulk = new MinnesotaBulkCollectionOptions { WeeklyEnabled = false };
builder.Configuration.GetSection("MinnesotaBulk").Bind(minnesotaBulk);
minnesotaBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(minnesotaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<MinnesotaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(minnesotaBulk));
builder.Services.AddScoped<MinnesotaPulseBulkImportService>();
builder.Services.AddSingleton<MinnesotaSirconBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services =>
    services.GetRequiredService<MinnesotaSirconBulkCollectionService>());
builder.Services.AddHostedService(services => new CollectionWatchdog("Minnesota",
    services.GetRequiredService<MinnesotaSirconBulkCollectionService>(),
    services.GetRequiredService<ILogger<CollectionWatchdog>>(), "detail "));
var southCarolinaBulk = new SouthCarolinaBulkCollectionOptions { WeeklyEnabled = false };
builder.Configuration.GetSection("SouthCarolinaBulk").Bind(southCarolinaBulk);
southCarolinaBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(southCarolinaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<SouthCarolinaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(southCarolinaBulk));
builder.Services.AddScoped<SouthCarolinaLlrBulkImportService>();
builder.Services.AddScoped<SouthCarolinaLlrLiveCapture>();
builder.Services.AddSingleton<SouthCarolinaLlrAssistBridge>();
builder.Services.AddSingleton<SouthCarolinaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<SouthCarolinaBulkCollectionService>());
var alabamaBulk = new AlabamaBulkCollectionOptions { WeeklyEnabled = false };
builder.Services.AddSingleton(alabamaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<AlabamaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(alabamaBulk));
builder.Services.AddSingleton<AlabamaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<AlabamaBulkCollectionService>());
var hawaiiBulk = new HawaiiBulkCollectionOptions { WeeklyEnabled = false };
builder.Services.AddSingleton(hawaiiBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<HawaiiBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(hawaiiBulk));
builder.Services.AddSingleton<HawaiiBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<HawaiiBulkCollectionService>());
var dcBulk = new DistrictOfColumbiaBulkCollectionOptions { WeeklyEnabled = false };
builder.Services.AddSingleton(dcBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<DistrictOfColumbiaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(dcBulk));
builder.Services.AddSingleton<DistrictOfColumbiaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<DistrictOfColumbiaBulkCollectionService>());
var missouriBulk = new MissouriBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("MissouriBulk").Bind(missouriBulk);
builder.Services.AddSingleton(missouriBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<MissouriBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(missouriBulk));
builder.Services.AddScoped<MissouriMoproBulkImportService>();
builder.Services.AddSingleton<MissouriBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<MissouriBulkCollectionService>());
builder.Services.AddHttpClient("MissouriBulk", client => client.Timeout = TimeSpan.FromMinutes(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<MissouriBulkRefreshBackgroundService>();
builder.Services.AddScoped<NewJerseyNjdobiBulkImportService>();
var newJerseyBulk = new NewJerseyBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("NewJerseyBulk").Bind(newJerseyBulk);
newJerseyBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(newJerseyBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<NewJerseyBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(newJerseyBulk));
builder.Services.AddSingleton<NewJerseyBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<NewJerseyBulkCollectionService>());
builder.Services.AddHostedService(services => new CollectionWatchdog("New Jersey",
    services.GetRequiredService<NewJerseyBulkCollectionService>(),
    services.GetRequiredService<ILogger<CollectionWatchdog>>()));
builder.Services.AddHttpClient("New JerseyBulk", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true });
builder.Services.AddScoped<PennsylvaniaPalsBulkImportService>();
var egressIp = new EgressIpOptions();
builder.Configuration.GetSection("EgressIp").Bind(egressIp);
builder.Services.AddSingleton(egressIp);
builder.Services.AddSingleton<EgressIpRotator>();
builder.Services.AddHttpClient("EgressIp", client => client.Timeout = TimeSpan.FromSeconds(30));
var pennsylvaniaBulk = new PennsylvaniaBulkCollectionOptions
    { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("PennsylvaniaBulk").Bind(pennsylvaniaBulk);
pennsylvaniaBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(pennsylvaniaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<PennsylvaniaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(pennsylvaniaBulk));
builder.Services.AddSingleton<PennsylvaniaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services =>
    services.GetRequiredService<PennsylvaniaBulkCollectionService>());
builder.Services.AddHostedService(services => new CollectionWatchdog("Pennsylvania",
    services.GetRequiredService<PennsylvaniaBulkCollectionService>(),
    services.GetRequiredService<ILogger<CollectionWatchdog>>()));
builder.Services.AddHttpClient("PennsylvaniaBulk", client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddScoped<WisconsinDspsBulkImportService>();
var wisconsinBulk = new WisconsinBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("WisconsinBulk").Bind(wisconsinBulk);
wisconsinBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(wisconsinBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<WisconsinBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(wisconsinBulk));
builder.Services.AddSingleton<WisconsinBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<WisconsinBulkCollectionService>());
builder.Services.AddHttpClient("WisconsinBulk", client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddScoped<OklahomaOrecBulkImportService>();
var oklahomaBulk = new OklahomaBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("OklahomaBulk").Bind(oklahomaBulk);
oklahomaBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(oklahomaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<OklahomaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(oklahomaBulk));
builder.Services.AddSingleton<OklahomaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<OklahomaBulkCollectionService>());
builder.Services.AddHttpClient("OklahomaBulk", client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddScoped<TennesseeVerifyImportService>();
var tennesseeBulk = new TennesseeBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("TennesseeBulk").Bind(tennesseeBulk);
tennesseeBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(tennesseeBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<TennesseeBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(tennesseeBulk));
builder.Services.AddSingleton<TennesseeBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<TennesseeBulkCollectionService>());
builder.Services.AddHttpClient("TennesseeBulk", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddScoped<NewMexicoRldCapture>();
var newMexicoBulk = new NewMexicoBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("NewMexicoBulk").Bind(newMexicoBulk);
newMexicoBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(newMexicoBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<NewMexicoBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(newMexicoBulk));
builder.Services.AddSingleton<NewMexicoBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<NewMexicoBulkCollectionService>());
builder.Services.AddHttpClient("New MexicoBulk", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true });
builder.Services.AddScoped<GeorgiaGrecFirmImportService>();
builder.Services.AddScoped<GeorgiaGrecRosterImportService>();
var georgiaBulk = new GeorgiaBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("GeorgiaBulk").Bind(georgiaBulk);
georgiaBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(georgiaBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<GeorgiaBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(georgiaBulk));
builder.Services.AddSingleton<GeorgiaBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<GeorgiaBulkCollectionService>());
builder.Services.AddHttpClient("GeorgiaBulk", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true });
builder.Services.AddScoped<MississippiMrecImportService>();
var mississippiBulk = new MississippiBulkCollectionOptions { WeeklyEnabled = false, RefreshDays = 30, StaleAfterDays = 32 };
builder.Configuration.GetSection("MississippiBulk").Bind(mississippiBulk);
mississippiBulk.WeeklyEnabled = false;
builder.Services.AddSingleton(mississippiBulk);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<MississippiBulkCollectionOptions>>(
    Microsoft.Extensions.Options.Options.Create(mississippiBulk));
builder.Services.AddSingleton<MississippiBulkCollectionService>();
builder.Services.AddSingleton<BulkCollectionService>(services => services.GetRequiredService<MississippiBulkCollectionService>());
builder.Services.AddHttpClient("MississippiBulk", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true });
builder.Services.AddScoped<IRegulatoryComplianceService, RegulatoryComplianceService>();
builder.Services.AddSingleton<IBackgroundJobMonitor, BackgroundJobMonitor>();
builder.Services.AddHostedService<DueDateReminderBackgroundService>();
builder.Services.AddScoped<ILearnerDashboardService, LearnerDashboardService>();
builder.Services.AddScoped<IModuleCheckpointService, ModuleCheckpointService>();
builder.Services.AddScoped<ICourseActivityService, CourseActivityService>();
builder.Services.AddScoped<IShoppingCartService, ShoppingCartService>();
builder.Services.AddScoped<IPolicyDisclosureService, PolicyDisclosureService>();
builder.Services.AddScoped<ISchoolProfileService, SchoolProfileService>();
builder.Services.AddScoped<IComplianceReportingService, ComplianceReportingService>();
builder.Services.AddHostedService<ComplianceReminderBackgroundService>();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<IPDFInvoiceService, PDFInvoiceService>();
builder.Services.AddScoped<IPaymentService, PaymentService>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    var userAccountService = scope.ServiceProvider.GetRequiredService<IUserAccountService>();
    await EnsureLegacyDatabaseMigrationBaselineAsync(dbContext);
    await EnsureEnrollmentProvenanceSchemaAsync(dbContext);
    await EnsureRegulatoryAffiliationEmailSchemaAsync(dbContext);
    await EnsureUserLicenseTypeSchemaAsync(dbContext);
    await EnsureInstructorProfileSchemaAsync(dbContext);
    await EnsureSchoolProfileStateSchemaAsync(dbContext);
    await EnsureUserAndCourseStateSchemaAsync(dbContext);
    await dbContext.Database.MigrateAsync();
    await EnsureEnrollmentProvenanceSchemaAsync(dbContext);
    await EnsureRegulatoryAffiliationEmailSchemaAsync(dbContext);
    await EnsureUserLicenseTypeSchemaAsync(dbContext);
    await EnsureInstructorProfileSchemaAsync(dbContext);
    await EnsureSchoolProfileStateSchemaAsync(dbContext);
    await EnsureUserAndCourseStateSchemaAsync(dbContext);
    await userAccountService.EnsureSeedUsersAsync();
    await CourseSeed.SeedAsync(dbContext);
    if (!app.Environment.IsEnvironment("Testing") || !builder.Configuration.GetValue<bool>("Testing:SkipRegulatoryCaptureSeed"))
    {
        await FloridaDbprCaptureSeed.SeedAsync(dbContext);
        await NcRecCaptureSeed.SeedAsync(dbContext);
        await NcRecCharlotteCaptureSeed.SeedAsync(dbContext);
        await NcRecNewLicenseCaptureSeed.SeedAsync(dbContext);
        await StateRosterCaptureSeed.SeedAsync(dbContext);
        await TexasTrecCaptureSeed.SeedAsync(dbContext);
        await CaliforniaDreCaptureSeed.SeedAsync(dbContext);
        await AlaskaCbplCaptureSeed.SeedAsync(dbContext);
        await NevadaNredCaptureSeed.SeedAsync(dbContext);
        await KansasKrecCaptureSeed.SeedAsync(dbContext);
        await UtahDreCaptureSeed.SeedAsync(dbContext);
        await NewHampshireOplcCaptureSeed.SeedAsync(dbContext);
        await OregonOreaCaptureSeed.SeedAsync(dbContext);
        await SouthDakotaCitySampleCaptureSeed.SeedAsync(dbContext);
        await NorthDakotaFargoCaptureSeed.SeedAsync(dbContext);
        await NorthDakotaBismarckCaptureSeed.SeedAsync(dbContext);
        await IowaPlbCaptureSeed.SeedAsync(dbContext);
        await MinnesotaPulseCaptureSeed.SeedAsync(dbContext);
        await TennesseeCaptureSeed.SeedAsync(dbContext);
    }
    await CourseSeed.SeedEnrollmentsAsync(dbContext);
    var floridaProfile = await dbContext.SchoolProfiles
        .Include(profile => profile.StaffMembers)
        .FirstOrDefaultAsync(profile => profile.State == "Florida");
    if (floridaProfile is not null)
    {
        ProductionReadinessGuard.Validate(app.Environment.EnvironmentName, floridaProfile);
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

if (!app.Environment.IsEnvironment("Testing"))
{
    app.UseHttpsRedirection();
}
app.UseStaticFiles();
app.UseAntiforgery();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.Use(async (httpContext, next) =>
{
    if (httpContext.User.Identity?.IsAuthenticated != true)
    {
        await next();
        return;
    }

    var path = httpContext.Request.Path;
    if (path.StartsWithSegments("/account") ||
        path.StartsWithSegments("/auth/logout") ||
        path.StartsWithSegments("/_blazor") ||
        path.StartsWithSegments("/_framework") ||
        path.StartsWithSegments("/_content") ||
        path.StartsWithSegments("/css") ||
        path.StartsWithSegments("/js") ||
        path.StartsWithSegments("/lib") ||
        path.StartsWithSegments("/favicon"))
    {
        await next();
        return;
    }

    var userIdClaim = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if (!Guid.TryParse(userIdClaim, out var userId))
    {
        await next();
        return;
    }

    var dbContext = httpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
    var userExists = await dbContext.UserAccounts
        .AsNoTracking()
        .AnyAsync(user => user.Id == userId);

    if (!userExists)
    {
        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        var returnUrl = httpContext.Request.Path + httpContext.Request.QueryString;
        httpContext.Response.Redirect($"/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
        return;
    }

    var mustChangePassword = await dbContext.UserAccounts
        .AsNoTracking()
        .Where(user => user.Id == userId)
        .Select(user => user.ForcePasswordChange)
        .FirstOrDefaultAsync();

    if (mustChangePassword)
    {
        httpContext.Response.Redirect("/account?forceChange=1");
        return;
    }

    await next();
});

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();
app.MapHub<CollectionDashboardHub>("/hubs/collection-dashboard")
    .RequireAuthorization(policy => policy.RequireRole("Admin"));
app.MapTennesseeBulkCollectionExports();
app.MapNewMexicoBulkCollectionExports();
app.MapMississippiBulkCollectionExports();
app.MapGeorgiaBulkCollectionExports();
app.MapSouthCarolinaLlrAssist();
app.MapMetaSignIn();

app.MapPost("/auth/login", async (HttpContext httpContext, [FromForm] LoginForm form, IUserAccountService userAccountService, IAuditLogService auditLogService) =>
{
    var loginResult = await userAccountService.AuthenticateAsync(form.Email, form.Password);

    if (loginResult.Status != LoginStatus.Succeeded || loginResult.User is null)
    {
        var details = loginResult.Status switch
        {
            LoginStatus.Inactive => "Disabled account",
            LoginStatus.LockedOut => $"Locked out for {Math.Ceiling((loginResult.LockoutRemaining ?? TimeSpan.FromMinutes(15)).TotalMinutes)} minutes",
            LoginStatus.PasswordExpired => "Password expired",
            _ => "Invalid credentials"
        };

        await auditLogService.WriteAsync(null, form.Email, "auth.login.failed", "UserAccount", null, details);

        var errorCode = loginResult.Status switch
        {
            LoginStatus.Inactive => "inactive",
            LoginStatus.LockedOut => "locked",
            LoginStatus.PasswordExpired => "expired",
            _ => "1"
        };

        var lockoutMinutes = loginResult.Status == LoginStatus.LockedOut
            ? (int)Math.Ceiling((loginResult.LockoutRemaining ?? TimeSpan.FromMinutes(15)).TotalMinutes)
            : 0;

        var failedReturnUrl = string.IsNullOrWhiteSpace(form.ReturnUrl) ? "/" : form.ReturnUrl;
        var baseRedirect = $"/login?returnUrl={Uri.EscapeDataString(failedReturnUrl)}&error={Uri.EscapeDataString(errorCode)}";
        var finalRedirect = lockoutMinutes > 0 ? $"{baseRedirect}&lockoutMinutes={lockoutMinutes}" : baseRedirect;
        return Results.LocalRedirect(finalRedirect);
    }

    var authenticatedUser = loginResult.User;

    var displayName = authenticatedUser.DisplayName ?? string.Empty;
    if (displayName.EndsWith(" ADMIN", StringComparison.OrdinalIgnoreCase))
    {
        displayName = displayName[..^6].TrimEnd();
    }
    else if (displayName.EndsWith(" BROKER", StringComparison.OrdinalIgnoreCase))
    {
        displayName = displayName[..^7].TrimEnd();
    }
    else if (displayName.EndsWith(" INSTRUCTOR", StringComparison.OrdinalIgnoreCase))
    {
        displayName = displayName[..^11].TrimEnd();
    }
    else if (displayName.EndsWith(" LEARNER", StringComparison.OrdinalIgnoreCase))
    {
        displayName = displayName[..^8].TrimEnd();
    }

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, authenticatedUser.Id.ToString()),
        new(ClaimTypes.Name, displayName),
        new(ClaimTypes.Email, authenticatedUser.Email),
        new(ClaimTypes.Role, authenticatedUser.Role)
    };

    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme, ClaimTypes.Name, ClaimTypes.Role);
    var principal = new ClaimsPrincipal(identity);

    await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
    await auditLogService.WriteAsync(authenticatedUser.Id, authenticatedUser.Email, "auth.login.succeeded", "UserAccount", authenticatedUser.Id);

    if (authenticatedUser.ForcePasswordChange)
    {
        return Results.LocalRedirect("/account?forceChange=1");
    }

    var returnUrl = string.IsNullOrWhiteSpace(form.ReturnUrl) ? "/" : form.ReturnUrl;
    return Results.LocalRedirect(returnUrl);
}).DisableAntiforgery().RequireRateLimiting("login");

app.MapPost("/auth/register", async (HttpContext httpContext, [FromForm] RegisterForm form, IUserAccountService userAccountService, IRegulatoryDirectoryService regulatoryDirectoryService, IAuditLogService auditLogService) =>
{
    string Fail(string code) => $"/register?error={Uri.EscapeDataString(code)}";

    if (string.IsNullOrWhiteSpace(form.Email) || string.IsNullOrWhiteSpace(form.Password))
    {
        return Results.LocalRedirect(Fail("missing"));
    }

    if (!string.Equals(form.Password, form.ConfirmPassword, StringComparison.Ordinal))
    {
        return Results.LocalRedirect(Fail("mismatch"));
    }

    UserAccount newUser;
    try
    {
        // unchecked checkboxes are absent from the form, which breaks record binding; read directly
        var marketingOptIn = !string.IsNullOrEmpty(httpContext.Request.Form["marketingEmails"]);
        newUser = await userAccountService.RegisterLearnerAsync(form.Email, form.Password, marketingOptIn);
    }
    catch (InvalidOperationException exception)
    {
        await auditLogService.WriteAsync(null, form.Email, "auth.register.failed", "UserAccount", null, exception.Message);
        var code = exception.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ? "exists" : "password";
        return Results.LocalRedirect(Fail(code));
    }

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, newUser.Id.ToString()),
        new(ClaimTypes.Name, newUser.DisplayName),
        new(ClaimTypes.Email, newUser.Email),
        new(ClaimTypes.Role, newUser.Role)
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme, ClaimTypes.Name, ClaimTypes.Role);
    await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    await auditLogService.WriteAsync(newUser.Id, newUser.Email, "auth.login.succeeded", "UserAccount", newUser.Id, "Post-registration sign-in");

    var registerReturnUrl = string.IsNullOrWhiteSpace(form.ReturnUrl) ? "/courses" : form.ReturnUrl;
    return Results.LocalRedirect(registerReturnUrl);
}).DisableAntiforgery().RequireRateLimiting("login");

app.MapPost("/auth/logout", async (HttpContext httpContext, IAuditLogService auditLogService) =>
{
    var userIdClaim = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    var email = httpContext.User.FindFirst(ClaimTypes.Email)?.Value;
    Guid? userId = Guid.TryParse(userIdClaim, out var parsedUserId) ? parsedUserId : null;

    await auditLogService.WriteAsync(userId, email, "auth.logout", "UserAccount", userId);
    await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect("/");
}).DisableAntiforgery();

app.MapGet("/certificates/{certificateId:guid}/download", async (Guid certificateId, HttpContext httpContext, IEnrollmentService enrollmentService) =>
{
    if (httpContext.User.Identity?.IsAuthenticated != true)
    {
        return Results.Unauthorized();
    }

    var userIdClaim = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if (!Guid.TryParse(userIdClaim, out var userId))
    {
        return Results.Unauthorized();
    }

    var isPrivileged = httpContext.User.IsInRole("Admin") || httpContext.User.IsInRole("Broker");
    var payload = await enrollmentService.GetCertificateDownloadPayloadAsync(certificateId, userId, isPrivileged);
    if (payload is null)
    {
        return Results.NotFound();
    }

    var pdf = await enrollmentService.GenerateCertificatePdfAsync(certificateId, userId, isPrivileged);
    if (pdf is null)
    {
        return Results.NotFound();
    }

    return Results.File(pdf, "application/pdf", $"{payload.CertificateNumber}.pdf");
}).RequireAuthorization();

app.MapGet("/api/certificates/verify", async (string certificateNumber, string verificationCode, IEnrollmentService enrollmentService) =>
{
    var payload = await enrollmentService.VerifyCertificateAsync(certificateNumber, verificationCode);
    if (payload is null)
    {
        return Results.NotFound(new { verified = false, message = "Certificate not found or verification code is invalid." });
    }

    return Results.Ok(new
    {
        verified = true,
        payload.CertificateNumber,
        payload.VerificationCode,
        payload.LearnerName,
        payload.CourseTitle,
        payload.IssuedAt,
        payload.ExpiresAt,
        payload.Status,
        payload.IsRevoked,
        payload.RevocationReason
    });
});

app.MapGet("/ops/background-jobs/status", (ClaimsPrincipal user, IBackgroundJobMonitor monitor) =>
{
    if (!user.IsInRole("Admin"))
    {
        return Results.Forbid();
    }

    return Results.Ok(monitor.GetStatus());
}).RequireAuthorization();

app.MapGet("/ops/background-jobs/health", async (ClaimsPrincipal user, IBackgroundJobMonitor monitor) =>
{
    if (!user.IsInRole("Admin"))
    {
        return Results.Forbid();
    }

    var health = await monitor.HealthCheckAsync();
    return Results.Ok(health);
}).RequireAuthorization();

app.MapGet("/admin/campaign-targets.csv", async (ClaimsPrincipal user, string? state, IRegulatoryDirectoryService regulatoryDirectoryService) =>
{
    if (!user.IsInRole("Admin"))
    {
        return Results.Forbid();
    }

    var normalizedState = string.IsNullOrWhiteSpace(state) ? null : state.Trim();
    var targets = await regulatoryDirectoryService.GetCampaignFirmTargetsAsync(normalizedState, take: 100_000);
    var csv = new StringBuilder();
    csv.AppendLine("State,Firm,TradeName,FirmLicense,Broker,Address,Licensees,NextRenewal,RenewalDateSource,RenewalsWithin12Months");
    foreach (var target in targets)
    {
        csv.AppendLine(string.Join(',',
            CsvField(target.State),
            CsvField(target.FirmName),
            CsvField(target.TradeName),
            CsvField(target.FirmLicenseNumber),
            CsvField(target.BrokerName),
            CsvField(target.Address),
            target.LicenseeCount,
            CsvField(target.NextRenewalDate?.ToString("yyyy-MM-dd")),
            CsvField(target.RenewalDateSource),
            target.RenewalsWithinTwelveMonths));
    }

    var stateFileName = normalizedState is null
        ? "all-states"
        : string.Concat(normalizedState.Where(char.IsLetterOrDigit)).ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(stateFileName))
    {
        stateFileName = "selected-state";
    }

    return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv", $"campaign-targets-{stateFileName}.csv");

    static string CsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
    }
}).RequireAuthorization();

// Re-imports a retained acquisition folder (manifest.json + files) through the normal validation and review hold.
if (app.Configuration["RosterArchiveImport:State"] is { Length: > 0 } archiveImportState
    && app.Configuration["RosterArchiveImport:Path"] is { Length: > 0 } archiveImportPath)
{
    var archiveCollection = app.Services.GetServices<BulkCollectionService>()
        .SingleOrDefault(service => string.Equals(service.State, archiveImportState, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"No roster collection is registered for {archiveImportState}.");
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
    {
        try { await archiveCollection.ImportArchiveAsync(archiveImportPath, app.Lifetime.ApplicationStopping); }
        catch (Exception ex) { app.Logger.LogError(ex, "Archive import failed for {State}.", archiveImportState); }
    }));
}

app.Run();

static async Task EnsureLegacyDatabaseMigrationBaselineAsync(ApplicationDbContext dbContext)
{
    var firstMigrationId = dbContext.Database.GetMigrations().OrderBy(migration => migration).FirstOrDefault();
    if (string.IsNullOrWhiteSpace(firstMigrationId))
    {
        return;
    }

    if (await SqliteTableExistsAsync(dbContext, "__EFMigrationsHistory"))
    {
        return;
    }

    // Detect legacy databases created before EF migrations tracking existed.
    var hasLegacySchema = await SqliteTableExistsAsync(dbContext, "Courses") &&
                          await SqliteTableExistsAsync(dbContext, "UserAccounts") &&
                          await SqliteTableExistsAsync(dbContext, "CompletionCertificates");

    if (!hasLegacySchema)
    {
        return;
    }

    await dbContext.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
            "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
            "ProductVersion" TEXT NOT NULL
        );
        """);

    await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
        SELECT {firstMigrationId}, {"8.0.11"}
        WHERE NOT EXISTS (
            SELECT 1
            FROM "__EFMigrationsHistory"
            WHERE "MigrationId" = {firstMigrationId}
        );
        """);
}

static async Task EnsureEnrollmentProvenanceSchemaAsync(ApplicationDbContext dbContext)
{
    if (!await SqliteTableExistsAsync(dbContext, "Enrollments"))
    {
        return;
    }

    if (!await SqliteColumnExistsAsync(dbContext, "Enrollments", "EnrollmentSource"))
    {
        await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Enrollments\" ADD COLUMN \"EnrollmentSource\" TEXT NOT NULL DEFAULT 'LearnerPurchase';");
    }

    if (!await SqliteColumnExistsAsync(dbContext, "Enrollments", "SponsoredByBrokerUserId"))
    {
        await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Enrollments\" ADD COLUMN \"SponsoredByBrokerUserId\" TEXT NULL;");
    }

    if (!await SqliteColumnExistsAsync(dbContext, "Enrollments", "ConsentStatus"))
    {
        await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Enrollments\" ADD COLUMN \"ConsentStatus\" TEXT NOT NULL DEFAULT 'NotRequired';");
    }
}

static async Task EnsureUserLicenseTypeSchemaAsync(ApplicationDbContext dbContext)
{
    if (!await SqliteTableExistsAsync(dbContext, "UserAccounts") ||
        await SqliteColumnExistsAsync(dbContext, "UserAccounts", "LicenseType"))
    {
        return;
    }

    await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"UserAccounts\" ADD COLUMN \"LicenseType\" TEXT NULL;");
}

static async Task EnsureRegulatoryAffiliationEmailSchemaAsync(ApplicationDbContext dbContext)
{
    const string tableName = "RegulatoryFirmLicenseeAffiliations";
    if (!await SqliteTableExistsAsync(dbContext, tableName) ||
        await SqliteColumnExistsAsync(dbContext, tableName, "ContactEmail"))
    {
        return;
    }

    await dbContext.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{tableName}\" ADD COLUMN \"ContactEmail\" TEXT NULL;");
}

static async Task EnsureInstructorProfileSchemaAsync(ApplicationDbContext dbContext)
{
    if (!await SqliteTableExistsAsync(dbContext, "UserAccounts"))
    {
        return;
    }

    if (!await SqliteColumnExistsAsync(dbContext, "UserAccounts", "PhoneNumber"))
    {
        await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"UserAccounts\" ADD COLUMN \"PhoneNumber\" TEXT NULL;");
    }

    if (!await SqliteColumnExistsAsync(dbContext, "UserAccounts", "PermanentAddress"))
    {
        await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"UserAccounts\" ADD COLUMN \"PermanentAddress\" TEXT NULL;");
    }
}

static async Task EnsureSchoolProfileStateSchemaAsync(ApplicationDbContext dbContext)
{
    if (!await SqliteTableExistsAsync(dbContext, "SchoolProfiles"))
    {
        return;
    }

    if (!await SqliteColumnExistsAsync(dbContext, "SchoolProfiles", "State"))
    {
        await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"SchoolProfiles\" ADD COLUMN \"State\" TEXT NOT NULL DEFAULT 'Florida';");
    }

    if (!await SqliteColumnExistsAsync(dbContext, "SchoolProfiles", "AddressState"))
    {
        await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"SchoolProfiles\" ADD COLUMN \"AddressState\" TEXT NOT NULL DEFAULT 'FL';");
    }
}

static async Task EnsureUserAndCourseStateSchemaAsync(ApplicationDbContext dbContext)
{
    if (await SqliteTableExistsAsync(dbContext, "UserAccounts")
        && !await SqliteColumnExistsAsync(dbContext, "UserAccounts", "State"))
    {
        await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"UserAccounts\" ADD COLUMN \"State\" TEXT NULL;");
    }

    if (await SqliteTableExistsAsync(dbContext, "Courses")
        && !await SqliteColumnExistsAsync(dbContext, "Courses", "State"))
    {
        await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"Courses\" ADD COLUMN \"State\" TEXT NULL;");
    }
}

static async Task<bool> SqliteTableExistsAsync(ApplicationDbContext dbContext, string tableName)
{
    var connection = dbContext.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open)
    {
        await connection.OpenAsync();
    }

    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @tableName;";

    var parameter = command.CreateParameter();
    parameter.ParameterName = "@tableName";
    parameter.Value = tableName;
    command.Parameters.Add(parameter);

    var result = await command.ExecuteScalarAsync();
    return Convert.ToInt32(result) > 0;
}

static async Task<bool> SqliteColumnExistsAsync(ApplicationDbContext dbContext, string tableName, string columnName)
{
    var connection = dbContext.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open)
    {
        await connection.OpenAsync();
    }

    await using var command = connection.CreateCommand();
    command.CommandText = $"PRAGMA table_info(\"{tableName}\");";

    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }

    return false;
}

record LoginForm(string Email, string Password, string? ReturnUrl);
record RegisterForm(string Email, string Password, string ConfirmPassword, string? ReturnUrl = null);
