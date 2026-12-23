using Lms.Domain.Entities;

namespace Lms.Application.Services;

public static class RegulatoryRoster
{
    public static bool HasBulkProvider(string state) => state is "Alabama" or "Alaska" or "Florida" or "Texas" or "California" or "Colorado" or "Nevada" or "New York" or "Arizona" or "Connecticut" or "Oregon" or "Delaware" or "Virginia" or "Illinois" or "Michigan" or "West Virginia" or "Maine" or "Vermont" or "Montana" or "Idaho" or "Kentucky" or "Wyoming" or "Rhode Island" or "Ohio" or "New Hampshire" or "Arkansas" or "North Dakota" or "Kansas" or "Utah" or "Iowa" or "South Dakota" or "Missouri" or "Tennessee" or "Mississippi" or "Georgia" or "Nebraska" or "New Mexico" or "New Jersey" or "Pennsylvania" or "Wisconsin" or "Oklahoma" or "Puerto Rico" or "Massachusetts" or "Indiana" or "North Carolina" or "Washington" or "Louisiana" or "Maryland" or "Minnesota" or "South Carolina" or "Hawaii" or "District of Columbia";
    public static string BulkParser(string state) => state switch
    {
        "Alaska" => AlaskaCbplBulkImportService.ParserVersion,
        "Florida" => FloridaBulkImportService.ParserVersion,
        "Texas" => TexasBulkImportService.ParserVersion,
        "California" => CaliforniaBulkImportService.ParserVersion,
        "Colorado" => ColoradoDoraBulkImportService.ParserVersion,
        "Nevada" => NevadaNredBulkImportService.ParserVersion,
        "New York" => NewYorkDosBulkImportService.ParserVersion,
        "Arizona" => ArizonaAdreBulkImportService.ParserVersion,
        "Connecticut" => ConnecticutDcpBulkImportService.ParserVersion,
        "Oregon" => OregonOreaBulkImportService.ParserVersion,
        "Delaware" => DelawareDprBulkImportService.ParserVersion,
        "Illinois" => IllinoisIdfprBulkImportService.ParserVersion,
        "Virginia" => VirginiaDporBulkImportService.ParserVersion,
        "Michigan" => MichiganLaraBulkImportService.ParserVersion,
        "Maine" => MaineAlmsBulkImportService.ParserVersion,
        "Vermont" => VermontOprBulkImportService.ParserVersion,
        "Montana" => MontanaRreBulkImportService.ParserVersion,
        "Idaho" => IdahoDoplBulkImportService.ParserVersion,
        "Kentucky" => KentuckyOopBulkImportService.ParserVersion,
        "Wyoming" => WyomingWrecBulkImportService.ParserVersion,
        "Rhode Island" => RhodeIslandDbrBulkImportService.ParserVersion,
        "West Virginia" => WestVirginiaRecBulkImportService.ParserVersion,
        "Ohio" => OhioBulkImportService.ParserVersion,
        "New Hampshire" => NewHampshireOplcBulkImportService.ParserVersion,
        "Arkansas" => ArkansasArecBulkImportService.ParserVersion,
        "North Dakota" => NorthDakotaNdrecBulkImportService.ParserVersion,
        "Kansas" => KansasKrecBulkImportService.ParserVersion,
        "Utah" => UtahDreBulkImportService.ParserVersion,
        "Iowa" => IowaPlbBulkImportService.ParserVersion,
        "South Dakota" => SouthDakotaSdrecBulkImportService.ParserVersion,
        "Nebraska" => NebraskaNrecBulkImportService.ParserVersion,
        "Missouri" => MissouriMoproBulkImportService.ParserVersion,
        "New Jersey" => NewJerseyNjdobiBulkImportService.ParserVersion,
        "Pennsylvania" => PennsylvaniaPalsBulkImportService.ParserVersion,
        "Wisconsin" => WisconsinDspsBulkImportService.ParserVersion,
        "Oklahoma" => OklahomaOrecBulkImportService.ParserVersion,
        "Puerto Rico" => PuertoRicoPcsBulkImportService.ParserVersion,
        "Massachusetts" => MassachusettsDolBulkImportService.ParserVersion,
        "Indiana" => IndianaPlaBulkImportService.ParserVersion,
        "North Carolina" => NorthCarolinaNcrecBulkImportService.ParserVersion,
        "Washington" => WashingtonDolBulkImportService.ParserVersion,
        "Louisiana" => LouisianaLrecBulkImportService.ParserVersion,
        "Maryland" => MarylandDllrBulkImportService.ParserVersion,
        "Minnesota" => MinnesotaPulseBulkImportService.ParserVersion,
        "South Carolina" => SouthCarolinaLlrBulkImportService.ParserVersion,
        "Alabama" => RosterAcquisitionOnlySources.AlabamaParser,
        "Hawaii" => RosterAcquisitionOnlySources.HawaiiParser,
        "District of Columbia" => RosterAcquisitionOnlySources.DistrictOfColumbiaParser,
        "Tennessee" => TennesseeVerifyImportService.ParserVersion,
        "New Mexico" => NewMexicoRldCapture.ParserVersion,
        "Mississippi" => MississippiMrecCapture.ParserVersion,
        "Georgia" => GeorgiaGrecRosterImportService.ParserVersion,
        _ => throw new InvalidOperationException("No validated bulk provider is configured for this state.")
    };
    public static IOrderedQueryable<RegulatoryDataSnapshot> Published(IQueryable<RegulatoryDataSnapshot> snapshots) =>
        snapshots.Where(snapshot => snapshot.Status == RegulatorySnapshotStatuses.Approved)
            .OrderByDescending(snapshot => snapshot.State == "Alaska" || snapshot.State == "Florida" || snapshot.State == "Texas" || snapshot.State == "California" || snapshot.State == "Colorado" ||             snapshot.State == "Nevada" || snapshot.State == "New York" || snapshot.State == "Arizona" || snapshot.State == "Connecticut" || snapshot.State == "Oregon" || snapshot.State == "Delaware" || snapshot.State == "Virginia" || snapshot.State == "Illinois" || snapshot.State == "Michigan" || snapshot.State == "West Virginia" || snapshot.State == "Maine" || snapshot.State == "Vermont" || snapshot.State == "Montana" || snapshot.State == "Idaho" || snapshot.State == "Kentucky" || snapshot.State == "Wyoming" || snapshot.State == "Rhode Island" || snapshot.State == "Ohio" || snapshot.State == "New Hampshire" || snapshot.State == "Arkansas" || snapshot.State == "North Dakota" || snapshot.State == "Kansas" || snapshot.State == "Utah" || snapshot.State == "Iowa" || snapshot.State == "South Dakota" || snapshot.State == "Nebraska" || snapshot.State == "Missouri" || snapshot.State == "Tennessee" || snapshot.State == "Mississippi" || snapshot.State == "Georgia" || snapshot.State == "New Mexico" || snapshot.State == "New Jersey" || snapshot.State == "Pennsylvania" || snapshot.State == "Wisconsin" || snapshot.State == "Oklahoma" || snapshot.State == "Puerto Rico" || snapshot.State == "Massachusetts" ? snapshot.ActivatedAtUtc ?? snapshot.RetrievedAtUtc : snapshot.RetrievedAtUtc)
            .ThenByDescending(snapshot => snapshot.ImportedAtUtc).ThenBy(snapshot => snapshot.Id);
}
