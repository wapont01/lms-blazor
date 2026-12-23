using Microsoft.AspNetCore.Http.HttpResults;

namespace Lms.Web.Services;

public static class FloridaBulkCollectionEndpoints
{
    private static readonly HashSet<string> Files = new(StringComparer.Ordinal)
    {
        "REALESTATE2501LICENSE_1.csv", "RealEstateCorpLicense.csv", "RealEstateSchoolLicense.csv",
        "lic64appr.csv", "re_salesperson.csv", "re_appraiser.csv", "manifest.json"
    };

    public static void MapFloridaBulkCollectionExports(this WebApplication app)
    {
        MapExports(app, "Florida", Files);
        MapExports(app, "Texas", new(StringComparer.Ordinal) { "license-holders.csv", "manifest.json" });
        MapExports(app, "California", new(StringComparer.Ordinal) { "CurrList.zip", "broker_associates_list.xls", "manifest.json" });
        MapExports(app, "Colorado", new(StringComparer.Ordinal) { "licensed-real-estate-professionals.csv", "manifest.json" });
        MapExports(app, "Nevada", new(Lms.Application.Services.NevadaNredBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "New York", new(StringComparer.Ordinal)
            { Lms.Application.Services.NewYorkDosBulkImportService.FileName, "manifest.json" });
        MapExports(app, "Arizona", new(Lms.Application.Services.ArizonaAdreBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Connecticut", new(Lms.Application.Services.ConnecticutDcpBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Oregon", new(Lms.Application.Services.OregonOreaBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Delaware", new(Lms.Application.Services.DelawareDprBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Illinois", new(Lms.Application.Services.IllinoisIdfprBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Virginia", new(Lms.Application.Services.VirginiaDporBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Michigan", new(Lms.Application.Services.MichiganLaraBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Maine", new(Lms.Application.Services.MaineAlmsBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Vermont", new(Lms.Application.Services.VermontOprBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Montana", new(Lms.Application.Services.MontanaRreBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Alaska", new(Lms.Application.Services.AlaskaCbplBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Idaho", new(Lms.Application.Services.IdahoDoplBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Kentucky", new(Lms.Application.Services.KentuckyOopBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Wyoming", new(Lms.Application.Services.WyomingWrecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Rhode Island", new(Lms.Application.Services.RhodeIslandDbrBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "West Virginia", new(Lms.Application.Services.WestVirginiaRecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Ohio", new(Lms.Application.Services.OhioBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "New Hampshire", new(Lms.Application.Services.NewHampshireOplcBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Arkansas", new(Lms.Application.Services.ArkansasArecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "North Dakota", new(Lms.Application.Services.NorthDakotaNdrecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Kansas", new(Lms.Application.Services.KansasKrecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Utah", new(Lms.Application.Services.UtahDreBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Iowa", new(Lms.Application.Services.IowaPlbBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "South Dakota", new(Lms.Application.Services.SouthDakotaSdrecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Nebraska", new(Lms.Application.Services.NebraskaNrecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Missouri", new(Lms.Application.Services.MissouriMoproBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "New Jersey", new(Lms.Application.Services.NewJerseyNjdobiBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Pennsylvania", new(Lms.Application.Services.PennsylvaniaPalsBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Wisconsin", new(Lms.Application.Services.WisconsinDspsBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Oklahoma", new(Lms.Application.Services.OklahomaOrecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Puerto Rico", new(Lms.Application.Services.PuertoRicoPcsBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Massachusetts", new(Lms.Application.Services.MassachusettsDolBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Indiana", new(Lms.Application.Services.IndianaPlaBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "North Carolina", new(Lms.Application.Services.NorthCarolinaNcrecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Washington", new(Lms.Application.Services.WashingtonDolBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Louisiana", new(Lms.Application.Services.LouisianaLrecBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Maryland", new(Lms.Application.Services.MarylandDllrBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "Minnesota", new(Lms.Application.Services.MinnesotaPulseBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        MapExports(app, "South Carolina", new(Lms.Application.Services.SouthCarolinaLlrBulkImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));
        app.MapTennesseeBulkCollectionExports();
        app.MapMississippiBulkCollectionExports();
        app.MapGeorgiaBulkCollectionExports();
    }

    public static void MapTennesseeBulkCollectionExports(this WebApplication app) =>
        MapExports(app, "Tennessee", new(Lms.Application.Services.TennesseeVerifyImportService.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));

    public static void MapNewMexicoBulkCollectionExports(this WebApplication app) =>
        MapExports(app, "New Mexico", new(Lms.Application.Services.NewMexicoRldCapture.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));

    public static void MapMississippiBulkCollectionExports(this WebApplication app) =>
        MapExports(app, "Mississippi", new(Lms.Application.Services.MississippiMrecCapture.Definitions
            .Select(file => file.Name).Append("manifest.json"), StringComparer.Ordinal));

    public static void MapGeorgiaBulkCollectionExports(this WebApplication app) =>
        MapExports(app, "Georgia", new(StringComparer.Ordinal)
            { Lms.Application.Services.GeorgiaGrecRosterImportService.ZipFileName, "manifest.json" });

    private static void MapExports(WebApplication app, string state, HashSet<string> files)
    {
        app.MapGet($"/admin/{state.ToLowerInvariant()}-bulk/exports/{{fileName}}",
            async Task<Results<PhysicalFileHttpResult, ProblemHttpResult>> (
                string fileName, IServiceProvider services, HttpContext context,
                ILogger<FloridaBulkCollectionService> logger, CancellationToken ct) =>
            {
                if (!files.Contains(fileName))
                    return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown bulk export.");
                BulkCollectionService collection = state switch
                {
                    "Utah" => services.GetRequiredService<UtahBulkCollectionService>(),
                    "Iowa" => services.GetRequiredService<IowaBulkCollectionService>(),
                    "South Dakota" => services.GetRequiredService<SouthDakotaBulkCollectionService>(),
                    "Missouri" => services.GetRequiredService<MissouriBulkCollectionService>(),
                    "Tennessee" => services.GetRequiredService<TennesseeBulkCollectionService>(),
                    "New Mexico" => services.GetRequiredService<NewMexicoBulkCollectionService>(),
                    "Mississippi" => services.GetRequiredService<MississippiBulkCollectionService>(),
                    "Georgia" => services.GetRequiredService<GeorgiaBulkCollectionService>(),
                    "California" => services.GetRequiredService<CaliforniaBulkCollectionService>(),
                    "Texas" => services.GetRequiredService<TexasBulkCollectionService>(),
                    "Colorado" => services.GetRequiredService<ColoradoDoraBulkCollectionService>(),
                    "Nevada" => services.GetRequiredService<NevadaBulkCollectionService>(),
                    "New York" => services.GetRequiredService<NewYorkBulkCollectionService>(),
                    "Arizona" => services.GetRequiredService<ArizonaBulkCollectionService>(),
                    "Connecticut" => services.GetRequiredService<ConnecticutBulkCollectionService>(),
                    "Oregon" => services.GetRequiredService<OregonBulkCollectionService>(),
                    "Delaware" => services.GetRequiredService<DelawareBulkCollectionService>(),
                    "Illinois" => services.GetRequiredService<IllinoisBulkCollectionService>(),
                    "Virginia" => services.GetRequiredService<VirginiaBulkCollectionService>(),
                    "Michigan" => services.GetRequiredService<MichiganBulkCollectionService>(),
                    "Maine" => services.GetRequiredService<MaineBulkCollectionService>(),
                    "Vermont" => services.GetRequiredService<VermontBulkCollectionService>(),
                    "Montana" => services.GetRequiredService<MontanaBulkCollectionService>(),
                    "Alaska" => services.GetRequiredService<AlaskaBulkCollectionService>(),
                    "Idaho" => services.GetRequiredService<IdahoBulkCollectionService>(),
                    "Kentucky" => services.GetRequiredService<KentuckyBulkCollectionService>(),
                    "Wyoming" => services.GetRequiredService<WyomingBulkCollectionService>(),
                    "Rhode Island" => services.GetRequiredService<RhodeIslandBulkCollectionService>(),
                    "West Virginia" => services.GetRequiredService<WestVirginiaBulkCollectionService>(),
                    "Ohio" => services.GetRequiredService<OhioBulkCollectionService>(),
                    "New Hampshire" => services.GetRequiredService<NewHampshireBulkCollectionService>(),
                    "Arkansas" => services.GetRequiredService<ArkansasBulkCollectionService>(),
                    "North Dakota" => services.GetRequiredService<NorthDakotaBulkCollectionService>(),
                    "Kansas" => services.GetRequiredService<KansasBulkCollectionService>(),
                    "Nebraska" => services.GetRequiredService<NebraskaBulkCollectionService>(),
                    "Puerto Rico" => services.GetRequiredService<PuertoRicoBulkCollectionService>(),
                    "Massachusetts" => services.GetRequiredService<MassachusettsBulkCollectionService>(),
                    "Indiana" => services.GetRequiredService<IndianaBulkCollectionService>(),
                    "North Carolina" => services.GetRequiredService<NorthCarolinaBulkCollectionService>(),
                    "Washington" => services.GetRequiredService<WashingtonBulkCollectionService>(),
                    "Louisiana" => services.GetRequiredService<LouisianaBulkCollectionService>(),
                    "Maryland" => services.GetRequiredService<MarylandBulkCollectionService>(),
                    "Minnesota" => services.GetRequiredService<MinnesotaSirconBulkCollectionService>(),
                    "South Carolina" => services.GetRequiredService<SouthCarolinaBulkCollectionService>(),
                    "Alabama" => services.GetRequiredService<AlabamaBulkCollectionService>(),
                    "Hawaii" => services.GetRequiredService<HawaiiBulkCollectionService>(),
                    "District of Columbia" => services.GetRequiredService<DistrictOfColumbiaBulkCollectionService>(),
                    "Pennsylvania" => services.GetRequiredService<PennsylvaniaBulkCollectionService>(),
                    _ => services.GetRequiredService<FloridaBulkCollectionService>()
                };
                string? path;
                try
                {
                    path = await collection.GetExportPathAsync(fileName, ct);
                }
                catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException)
                {
                    logger.LogError(exception, "{State} bulk export {FileName} could not be read", state, fileName);
                    return TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "Bulk archive is unavailable. Try again later.");
                }
                if (path is null || !File.Exists(path))
                    return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound,
                        title: "No completed bulk archive is available for this file.");
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                return TypedResults.PhysicalFile(path,
                    Path.GetExtension(fileName) switch
                    {
                        ".csv" => "text/csv; charset=utf-8",
                        ".txt" => "text/plain; charset=iso-8859-1",
                        ".zip" => "application/zip",
                        ".xls" => "application/vnd.ms-excel",
                        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                        ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
                        _ => "application/json"
                    },
                    fileDownloadName: fileName);
            })
            .RequireAuthorization(policy => policy.RequireRole("Admin"))
            .WithName($"Download{state}BulkArchive")
            .WithSummary($"Download a file from the last successful {state} bulk collection.")
            .WithDescription("Admin-only original official CSV, ZIP or XLS source file, or archive manifest. Does not collect, import or activate records.")
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }
}
