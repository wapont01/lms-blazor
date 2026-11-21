namespace Lms.Application.Data;

public sealed record RosterImportSource(string Jurisdiction, string FileName, string Kind,
    string Coverage, string? FixedType = null);

public static class RosterImportSources
{
    public static IReadOnlyDictionary<string, IReadOnlyList<RosterImportSource>> Named { get; } =
        new Dictionary<string, IReadOnlyList<RosterImportSource>>(StringComparer.Ordinal)
        {
            ["north-carolina-broker-review"] =
            [
                new("North Carolina", "north-carolina-brokers.csv", "Individual",
                    "Incomplete A-Z broker review capture; source limits, non-ASCII prefixes and statewide coverage unverified. Missing details and missing listing identities are held; unchanged names may have stale details.")
            ],
            ["indiana-new-mexico-20261115"] =
            [
                new("Indiana", "indiana-candidates.csv", "Individual",
                    "Active broker and instructor capture; unresolved detail and two previously seen brokers not observed on reconciliation are held; completeness unverified."),
                new("New Mexico", "new-mexico-individual-candidates.csv", "Individual",
                    "All returned statuses; 1300 duplicate typed-license groups and invalid identity rows held; original issue dates unknown; completeness unverified."),
                new("New Mexico", "new-mexico-firm-candidates.csv", "Business license",
                    "All returned Trade Name statuses; one prior firm not returned is an observation, not deletion; completeness unverified.")
            ]
        };

    public static IReadOnlyList<RosterImportSource> Remaining { get; } =
    [
        new("multi-state", "Full_License_Development_Data_20261011.csv", "Mixed", "Idaho captured active roster; Indiana Indianapolis sample; Kentucky captured roster; Washington Seattle only."),
        new("multi-state", "Full_License_Development_Relationships_20261011.csv", "FirmToPerson", "Explicit published Kentucky principal-broker link; not broker-in-charge or ownership verification."),
        new("Arizona", "Arizona_ADRE_Individual_Licenses_20261011.csv", "Individual", "Full captured individual export, real-estate category only; all statuses."),
        new("Arizona", "Arizona_ADRE_Entity_Licenses_20261011.csv", "Business license", "Full captured real-estate entity export."),
        new("Colorado", "Colorado_Active_Associate_Brokers_20261011.csv", "Individual", "Captured active associate brokers."),
        new("Colorado", "Colorado_Active_Responsible_Brokers_20261011.csv", "Individual", "Captured active responsible brokers; source permits text following a closing quote in DBA fields."),
        new("Colorado", "Colorado_Active_Individual_Proprietors_20261011.csv", "Individual", "Captured active individual proprietors."),
        new("Colorado", "Colorado_Active_Real_Estate_Companies_20261011.csv", "Business license", "Captured active real-estate companies. General DORA occupational export is NOT used; its EC prefix refers to a different profession."),
        new("Connecticut", "Connecticut_Hartford_Active_Real_Estate_Salesperson_Development_Sample_20261011.csv", "Individual", "20 Hartford salesperson sample rows; not statewide. Broker-category holders are not classified by name."),
        new("Connecticut", "Connecticut_Hartford_Active_Firm_Campaign_Sample_20261011.csv", "Business license", "Profile-verified Hartford business sample."),
        new("Connecticut", "Connecticut_Hartford_Active_Real_Estate_Broker_Development_Sample_20261011.csv", "UnclassifiedHolder", "Mixed broker-category sample reconciled to verified firm credentials; unmatched holder kinds remain unresolved, never classified by name."),
        new("Delaware", "Delaware_Wilmington_Active_Real_Estate_Broker_Development_Sample_20261011.csv", "Individual", "Wilmington active broker sample; not statewide."),
        new("Delaware", "Delaware_Wilmington_Active_Real_Estate_Salesperson_Development_Sample_20261011.csv", "Individual", "Wilmington active salesperson sample; not statewide."),
        new("Delaware", "Delaware_Wilmington_Active_Main_Office_Campaign_Sample_20261011.csv", "Business license", "Wilmington main-office sample."),
        new("Louisiana", "Louisiana_All_Captured_Individuals_20261012.csv", "Individual", "All saved city-limited captures; not statewide."),
        new("Louisiana", "Louisiana_All_Captured_Entities_20261012.csv", "Business license", "All saved entity captures; source status evidence preserved."),
        new("Louisiana", "Louisiana_Verified_Sponsor_Relationship_20261012.csv", "FirmToPerson", "Published sponsor reference; future supervision date is retained, not inferred effective now."),
        new("Maine", "Maine_Full_Active_Individuals_20261012.csv", "Individual", "Full captured active individual list, all locations."),
        new("Maine", "Maine_Full_Active_Entities_20261012.csv", "Business license", "Full captured active entity list."),
        new("Maine", "Maine_Published_Relationships_20261012.csv", "FirmToPerson", "Published responsible-individual links; firm-to-firm parent links retained only in source evidence."),
        new("Maryland", "Maryland_Baltimore_Location_Personal_Licensees_20261011.csv", "Individual", "Baltimore linked-location crawl; manifest reports one source error; status not inferred."),
        new("Massachusetts", "Massachusetts_Individual_Licenses_Import_Candidates_20261111.csv", "Individual",
            "Captured individual credentials from 213 exports; 5 duplicate-number credentials and 5 ZIP-discrepant credentials held for review; not statewide complete."),
        new("Michigan", "Michigan_Full_Captured_Individuals_20261012.csv", "Individual", "Full saved official reports without downsampling; capture scope per source manifest."),
        new("Michigan", "Michigan_Full_Captured_Entities_20261012.csv", "Business license", "Full captured entity report."),
        new("Michigan", "Michigan_Published_Broker_Relationships_20261012.csv", "PersonToFirm", "Published broker affiliations; unresolved or non-firm endpoints remain explicit in import evidence."),
        new("Mississippi", "Mississippi_Jackson_Resident_Salesperson_Sample_20261010.csv", "Individual", "Jackson resident salesperson sample."),
        new("Mississippi", "Mississippi_Jackson_Additional_Resident_Salespersons_20261010.csv", "Individual", "Additional Jackson resident salesperson captures."),
        new("Mississippi", "Mississippi_Jackson_Resident_Broker_Sample_20261010.csv", "Individual", "Jackson resident broker sample."),
        new("Mississippi", "Mississippi_Jackson_Additional_Resident_Brokers_20261010.csv", "Individual", "Additional Jackson resident broker captures."),
        new("Mississippi", "Mississippi_Jackson_Active_Company_Sample_20261010.csv", "Business license", "Jackson active company sample."),
        new("Mississippi", "Mississippi_Jackson_Additional_Active_Company_Sample_20261010.csv", "Business license", "Additional Jackson active company captures."),
        new("Mississippi", "Mississippi_Jackson_Active_Branch_Office_Sample_20261010.csv", "Business license", "Jackson active branch-office sample."),
        new("Missouri", "Missouri_Active_Individual_Development_Sample_20261011.csv", "Individual", "Jackson County active sample; not statewide."),
        new("Missouri", "Missouri_Active_Entity_Campaign_Development_Sample_20261011.csv", "Business license", "Jackson County business sample."),
        new("Montana", "Montana_All_Captured_Development_Campaign_20261012.csv", "Individual", "All supplied individual-category exports, mixed statuses; completeness unverified. Nameless records excluded explicitly."),
        new("Nebraska", "Nebraska_All_Captured_Development_Campaign_20261012.csv", "Individual", "Captured active and inactive individual credentials; preserve distinct source identities."),
        new("New Jersey", "New_Jersey_Smith_Active_Salesperson_Query_Results_20261011.csv", "Individual", "SMITH surname query only; not statewide."),
        new("New Jersey", "New_Jersey_Smith_Active_Broker_Salesperson_Query_Results_20261011.csv", "Individual", "SMITH surname broker-salesperson query only."),
        new("New Jersey", "New_Jersey_Smith_Active_Broker_Of_Record_Query_Results_20261011.csv", "Individual", "SMITH surname broker-of-record query only."),
        new("New Jersey", "New_Jersey_Realty_Active_Company_Branch_Campaign_Sample_20261011.csv", "Business license", "Profile-verified REALTY company/branch sample. Full query has aliases sharing license numbers and is retained as evidence, not separate firms."),
        new("New Jersey", "New_Jersey_Realty_Active_Company_Query_Results_20261011.csv", "BusinessQuery", "All 78 captured company credential IDs considered. Verified profiles take precedence; single-name query credentials are imported; unresolved multi-alias holders are not assigned an invented legal name."),
        new("New Mexico", "New_Mexico_Individual_Licenses_Import_Candidates_20261112.csv", "Individual",
            "23,380 unique typed individual candidates; all 1,300 duplicated typed-license groups, 11 missing names and two overlength identifiers remain review-held; original issue dates unknown; statewide completeness unverified."),
        new("New Mexico", "New_Mexico_Full_Active_Entities_20261012.csv", "Business license",
            "Previously captured active Trade Name businesses, retained separately from the newer individual capture."),
        new("Ohio", "repl_LicenseLookUpwithAffiliations.xlsx", "Ohio", "Statewide workbook as of 2026-09-04; real-estate broker/salesperson and brokerage/branch/sole proprietor only."),
        new("Oklahoma", "Oklahoma_Full_Captured_Licensees_20261012.csv", "Individual", "Full captured licensee file; captured total differs from source README estimate."),
        new("Oklahoma", "Oklahoma_Full_Captured_Business_Entities_20261012.csv", "Business license", "Full captured business-entity file."),
        new("Pennsylvania", "Pennsylvania_Active_Personal_Licensee_Development_Sample_20261011.csv", "Individual", "40 personal-license sample rows; not statewide."),
        new("Pennsylvania", "Pennsylvania_Active_Entity_Development_Sample_20261011.csv", "Business license", "Business-license sample."),
        new("Puerto Rico", "Puerto_Rico_Full_Captured_Licensees_20261012.csv", "Individual", "Full saved deduplicated broker and salesperson captures, mixed statuses."),
        new("Puerto Rico", "Puerto_Rico_Full_Captured_Business_Entities_20261012.csv", "Business license", "Full saved business credentials."),
        new("Rhode Island", "Rhode_Island_Full_Captured_Licensees_20261012.csv", "Individual", "Full captured broker and salesperson licenses, mixed statuses."),
        new("Rhode Island", "Rhode_Island_Full_Captured_Business_Entities_20261012.csv", "Business license", "Full captured business credentials."),
        new("Vermont", "Vermont_Active_Real_Estate_Salespersons_20261011.xlsx", "Individual", "Captured active statewide salesperson export.", "Real Estate Salesperson"),
        new("Vermont", "Vermont_Active_Real_Estate_Brokers_20261011.xlsx", "Individual", "Captured active statewide broker export.", "Real Estate Broker"),
        new("Vermont", "Vermont_Active_Real_Estate_Firms_Main_Office_20261011.xlsx", "Business license", "Captured active main offices.", "Real Estate Firm Main Office"),
        new("Vermont", "Vermont_Active_Real_Estate_Firms_Branch_Office_20261011.xlsx", "Business license", "Captured active branch offices.", "Real Estate Firm Branch Office"),
        new("Vermont", "Vermont_Active_Real_Estate_Firms_Sole_Proprietorship_20261011.xlsx", "Business license", "Captured active sole proprietorships.", "Real Estate Firm Sole Proprietorship"),
        new("Wyoming", "Wyoming_Full_Captured_Licensees_20261012.csv", "Individual", "All captured individual-license records."),
        new("Wyoming", "Wyoming_Full_Captured_Business_Entities_20261012.csv", "Business license", "Captured real-estate firms; test/delete placeholders excluded."),
        new("Wyoming", "Wyoming_Published_Broker_Relationships_20261012.csv", "WyomingRelationship", "Published individual-to-firm links, without inferring ownership or BIC status.")
    ];
}
