# Florida regulatory collection

## Start here

- [Source comparison and findings](comparison/LOOKUP-VS-BULK.md)
- [Weekly bulk snapshot, acquired October 31, 2026](bulk-dbpr/2026-10-31/)
- [Official reference PDFs](bulk-dbpr/reference/pdf/)
- [Searchable official web-page companions](bulk-dbpr/reference/txt/)
- [Stopped lookup exports](lookup-dbpr/2026-10-31-stopped/)

## Directory map

```text
COLLECTION/
  bulk-dbpr/
    2026-10-31/
      licensees/
        real-estate/          Statewide brokers and sales associates
        appraisal/            Appraisal license roster
        firms/                Corporations, partnerships and branches
        schools-instructors/  Shared schools, locations and instructors file
        county-regions/       All 14 regional extracts; overlapping coverage
      continuing-education/
        real-estate/          Course-completion records, NOT a license roster
        appraisal/            Course-completion records, NOT a license roster
      manifest.json           URLs, acquisition origin, hashes, rows and layouts
    reference/
      pdf/                    Five original user-provided PDFs
      html/                   Four saved official source pages
      txt/                    Searchable text extracted from those web pages
      manifest.json           Reference hashes and PDF extraction findings
  lookup-dbpr/
    2026-10-31-stopped/        Copies of saved exports and collector status
      manifest.json           Original paths, sizes and verified copy hashes
  comparison/
    LOOKUP-VS-BULK.md          Interpretation and measured differences
    summary.json              Machine-readable comparison
    matched-field-differences.csv
    bulk-only.csv
    lookup-only.csv
```

## Source policy

The official DBPR bulk public-records site is the primary source for future
weekly collections. A dated folder records acquisition, not a verified source
publication date. DBPR states that files update weekly; maintenance can delay
refreshes. No weekly scheduler has been started.

The lookup portal remains the supplementary source for historical statuses,
individual verification and details not supplied in bulk. The saved lookup
collection is incomplete, not an authoritative statewide baseline.

The bulk documentation says Current Active/Inactive and excludes Null & Void.
The actual real-estate files also contain involuntary inactive, suspended and
probation records. Use observed statuses and preserve source values rather than
assuming every row is Current.

Do not sum statewide and regional files or assume they are synchronized. They
overlap and this snapshot contains measured discrepancies. Regional county
groupings use license-location county; bulk addresses are mailing addresses.
County and address differences are not automatically personal-data updates.

The shared school/instructor CSV is stored once. Both real-estate and appraisal
source pages reference it. Continuing-education files represent completion
events, not unique licensees or unique people.

All five supplied PDFs are image-only: pypdf found zero extractable text across
41 pages. Original PDFs are retained. The TXT files are searchable companions
from the corresponding official web pages, not OCR or exact PDF transcriptions.

## Preservation and validation

- Three user-downloaded CSVs and five PDFs were moved from the redirected
  OneDrive Downloads folder, preserving original filenames.
- Seventeen remaining CSVs were downloaded directly from the official site.
- All 20 CSVs were checked for exact field counts and hashed with SHA-256.
- Some source records contain unescaped interior quotation marks. Raw files
  are unchanged; manifests disclose affected rows. This analysis used the
  observed quoted DBPR field boundary `","`, with exact record lengths required,
  preserving literal quotes inside names/course titles.
- Actual layouts: statewide real-estate files 21 fields; regional files 23;
  appraisal roster 20; continuing-education files 12. The appraisal file does
  not supply the documented 21st alternate-license-number field.
- Lookup exports were copied and their hashes checked against the original
  working store. Its database, checkpoint files and scripts were not relocated.
- Existing course materials and legacy development samples elsewhere under
  FLORIDA were not moved, because application code may reference them.
- Raw datasets, PDFs, HTML and machine-readable reports are locally ignored by
  Git to prevent accidentally publishing regulatory records.

The initial organization did not import data. The admin bulk implementation now
imports and automatically activates complete, validated Florida rosters.
Validation failure or cancellation leaves the current roster intact. Earlier
versions remain available, and missing licenses are not deleted or revoked.
Manual approval is no longer required for commission bulk files; other sources
retain their existing review process. See the repository README for runtime
synchronization, current-roster counts and schedule configuration.

## Official sources

- [Real Estate Commission public records](https://www2.myfloridalicense.com/real-estate-commission/public-records/)
- [Real Estate Appraisal Board public records](https://www2.myfloridalicense.com/real-estate-appraisal-board/public-records/)
- [Public-records disclaimer](https://www2.myfloridalicense.com/public-records-read-medisclaimer/)
- [Understanding DBPR codes](https://www2.myfloridalicense.com/about-us/understanding-dbpr-codes/)
- [Lookup portal](https://www.myfloridalicense.com/wl11.asp?mode=2&search=LicTyp)
