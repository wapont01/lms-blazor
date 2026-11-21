# California DRE licensee capture

## Sources and capture

- Full current licensee list: [DRE data files](https://dre.ca.gov/Licensees/ExamineeLicenseeListDataFiles.html), `CurrList_20261009.zip` (`CurrList.csv`).
- Current broker-associate affiliations: the same DRE page, `broker_associates_list_20261009.xls`, converted without Excel automation to `XLXS/broker_associates_20261009.csv`.
- Saved official source-page printout: [Examinee List Licensee List Data Files.pdf](./PDFs/Examinee%20List%20Licensee%20List%20Data%20Files.pdf).
- DRE field definitions and labels: [RE 776 - Examinee/Licensee Data File Definition](./PDFs/RE776-Examinee-Licensee-Data-File-Definition.pdf).
- DRE describes its [MLO License Endorsement Information](https://dre.ca.gov/Licensees/MLOLicense.html) and identifies NMLS as the management system.
- Source files were captured on October 9, 2026; the combined snapshot retrieval timestamp is `2026-10-10T00:32:13.1852840Z`.
- The earlier staged California files were preserved and not used for this snapshot.

## Import handling

- The full licensee file is the source for all license roles, statuses, issue/effective dates, original license dates, and expiration dates. License numbers shared across roles remain separate records.
- RE 776's `Multiple_License_Ind` is retained on every full-list row as `IsAdditionalLicenseRecord` (`N` = first record for that DRE licensee, `Y` = an additional record); broker-associate-only records are null because that file does not provide this indicator.
- Related license number, type, and source name are preserved. Matching broker/corporation relationships are represented as affiliations; missing related-license records remain recorded on the licensee.
- The broker-associate file adds each responsible-broker affiliation and its effective date. Current-list expiration dates remain authoritative; conflicting dates between the two DRE sources stop the import instead of being guessed.
- The restricted flag and `Ethics_and_Agency_Ind` are retained from RE 776. The latter means the next renewal requires only Ethics, Agency, Trust Fund, and Fair Housing continuing education; it does not mean only ethics and agency. Mailing addresses are not imported.
- The import is idempotent for this dated capture and is written transactionally in batches.

## Other DRE downloads inspected

On October 31, 2026, the MLO workbook was inspected for headers and row count
only; no individual rows were retained. It contained 29,085 data rows and 20
columns, including the DRE license ID/type/status, NMLS ID, endorsement type
and status, sponsor NMLS ID, sponsor name and contact details. RE 776 says it
includes DRE licenses with status `Licensed` or `Licensed NBA`, and NMLS
endorsement status `Approved` or `Approved Inactive`. A broker working as a sole
proprietorship may have separate individual and company MLO endorsement rows,
with separate NMLS IDs; therefore workbook rows do not count unique MLOs.
DRE's MLO endorsement information page says NMLS manages these endorsements.
This is a cross-reference/endorsement dataset keyed to DRE licenses, not another
profession; it is not currently imported into the LMS.

The weekly-Monday new-licensees workbook had 228 data rows and 27 columns,
including license identity/type/status, dates, related-license and restriction
fields that substantially overlap the full daily licensee ZIP. It is a subset
for recent licensees, not an additional statewide population, and is not
currently imported. These are observed workbook counts, not regulator-published
totals. The examinee workbook was not downloaded or inspected because the DRE
page expressly restricts that list to professional-education information.

## Verified legacy capture snapshot totals

These describe the original dated seed, not a fresh collection or the newer
official bulk adapter. The latter requires actual responsible credentials before
forming affiliations and does not infer `Licensed` for associate-only records,
so its entity/status totals can differ from this legacy capture.

The isolated import completed and a repeat run did not create duplicate data. RE 776 defines `Multiple_License_Ind` as whether a row starts a licensee's records or continues a licensee already represented in the file:

- The primary DRE file has 427,890 license records: 405,152 first records (`N`) and 22,738 additional records (`Y`).
- The 405,152 `N` values count DRE licensee groups, including corporations; they are not a count of individual people/professionals.
- The broker-associate source contributes 100 additional broker-license records not present as broker records in the primary list. Their indicator is unknown and stored as null.
- The combined snapshot has 427,990 license records: 340,540 `Licensed` and 87,450 `Licensed NBA`; 405,246 distinct license numbers, with 20,162 license numbers appearing in multiple records.
- 35,006 firms and 268,151 affiliations.

The first-record indicator is the source's basis for counting licensee groups. The snapshot still preserves each license/role record, and its combined record total is not the number of professionals. Distinct license numbers are not necessarily distinct people either.

## Deferred follow-up: military-spouse out-of-state registrations

The separate [DRE military-spouse registration list](./TXTs/List%20of%20Active-Duty%20Servicemembers%20Spouses%20Currently%20Registered%20to%20Work%20in%20California%20with%20an%20Out-of-State%20License%20PORTAL.txt) was captured from a page last updated October 8, 2026. It lists 36 registration IDs: 22 `Registered`, 4 `Registered NBA`, and 10 `Expired`.

After roster research for all states is complete, research whether and how these active-duty servicemember spouse work registrations should be represented. They are California work registrations based on out-of-state licenses, not California-issued DRE licenses. The page includes registration dates and status, originating jurisdiction/license details, California supervising broker or corporation, and personal contact/location information. Do not merge these records into the California-issued license roster or include them in license renewal campaigns before the source's applicable retention and use rules are established. No importer or database model has been implemented for this source.

## Permitted use

The DRE source page's Civil Code 1798.61(b) notice says the **examinee list**
may be used solely to provide information about available professional education
materials or courses. That notice is not worded on the page as a restriction on
the separate `CurrList.zip` licensee list or broker-associate list; those are the
two sources in the bulk adapter. Examinee lists are excluded. This distinction
corrects the earlier broader summary, but is a reading of the published source
wording, not legal advice or a blanket determination of permitted use under
other applicable law or terms. The LMS does not import the source mailing-address
columns. Public availability alone does not establish account ownership or
consent for a particular outreach campaign.
