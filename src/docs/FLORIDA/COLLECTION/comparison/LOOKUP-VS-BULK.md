# Lookup versus weekly bulk: October 31, 2026

## What was collected

Twenty official CSV files, totaling 460,640,686 bytes, were organized alongside
five original reference PDFs and four saved official web pages.

| Main dataset | Rows |
| --- | ---: |
| Statewide brokers/sales associates | 449,776 |
| Appraisal license roster | 9,438 |
| Corporations, partnerships and branches | 37,941 |
| Shared schools/instructors/locations | 2,669 |
| Real-estate continuing-education events | 974,574 |
| Appraisal continuing-education events | 119,163 |

The shared file contains 1,663 instructors, 653 schools and 353 additional
locations. Fourteen regional files are also preserved, but their rows overlap
the statewide datasets and must not be added to these totals.

These are license records/events, not a count of unique professionals in Florida.

## Comparable license identities

Only Broker/Sales (2501) and Instructor (2505) were compared. Appraisal and firms
were not collected by the stopped lookup scraper, so no lookup comparison exists
for them. Twelve lookup Temporary Qualifying Broker records are retained but
excluded from this comparison.

Identity uses category, credential family and numeric license number. Numeric
lookup numbers and BK/SL/ZH-prefixed numbers are treated equivalently. Bulk BL
Broker Sales maps to the BK credential family while preserving its separate rank.

| Comparison | Licenses |
| --- | ---: |
| Lookup saved export, comparable categories | 281,031 |
| Statewide bulk, comparable categories | 451,439 |
| Present in both | 128,704 |
| Bulk only | 322,735 |
| Lookup only | 152,327 |

| Category | Lookup | Bulk | Matched |
| --- | ---: | ---: | ---: |
| Brokers/sales associates | 277,902 | 449,776 | 127,146 |
| Instructors | 3,129 | 1,663 | 1,558 |

**Bulk-only does not mean newly licensed.** The lookup scraper was incomplete,
covered only 67 Florida counties and excluded out-of-state/foreign/unknown
geographies. Bulk has broader current-license coverage.

**Lookup-only does not mean deleted.** Of those 152,327 records, 149,458 have a
Null & Void primary status, explicitly excluded by the bulk source. Other
lookup-only records include deceased, revoked, relinquished and military
statuses. There are also 60 Current Active/Inactive and seven involuntary
inactive lookup identities absent from these statewide bulk files, requiring
individual verification rather than an inferred removal.

## Matched-record differences

Of 128,704 matched identities:

- **126,029 (97.92%)** agree on normalized name, rank, comparable status,
  expiration date and county.
- **2,675 (2.08%)** differ in at least one of those fields.

| Field | Matched licenses with a difference |
| --- | ---: |
| County | 2,377 |
| Name | 265 |
| Status, excluding equivalent wording | 41 |
| Expiration date | 4 |
| Rank | 1 |

Counts overlap: one license may differ in several fields.

County in the lookup export is a search-county attribution; bulk supplies its
county field. They are not guaranteed equivalent geographic facts. Name
differences are normalized-text discrepancies, not proven name changes.

11,522 matched statuses differ only in known source wording:
`INVOL INACTIVE` versus `Involuntary Inactive`, or `PROBATION` versus
`Current with Probation`. Raw values are retained in the detailed differences
file. These wording-only cases are not counted among the 41 status differences.

| Lookup status | Bulk status | Count |
| --- | --- | ---: |
| Current, Active | Current, Inactive | 20 |
| Current, Inactive | Current, Active | 17 |
| Current, Active | Invol Inactive, Active | 2 |
| Current, Inactive | Invol Inactive, Inactive | 1 |
| Current with Probation, Active | Current, Active | 1 |

These are cross-source differences, not proven chronological transitions:
the bulk publication timestamp was not independently verified.

Address comparison is separate: after ignoring comma separators, capitalization
and repeated whitespace, 101,372 matched address texts agree and 27,332 differ.
Bulk mailing addresses and lookup main addresses are not necessarily the same
address role. Do not interpret all 27,332 as address updates.

## Completed lookup counties: a fairer coverage check

The saved status metadata marks Broker/Sales searches complete in 24 counties:
Alachua, Baker, Bay, Bradford, Calhoun, Citrus, Clay, Collier, Columbia, DeSoto,
Dixie, Duval, Escambia, Flagler, Franklin, Gadsden, Gilchrist, Glades, Gulf,
Hamilton, Hardee, Hendry, Hernando and Highlands.

Of 45,905 bulk Broker/Sales identities attributed to those counties, **23 are
absent from the entire saved lookup export**. That is about 0.05%, a much smaller
gap than the statewide raw difference. Different timestamps/geographic
attribution and the last export preceding the stop still require caution.

Brevard, Broward, Charlotte and Dade were not complete, so their missing lookup
records cannot be counted as bulk-source discrepancies.

## Statewide versus regional bulk is not identical

For Broker/Sales and Instructor identities:

- Statewide files: 451,439 unique identities.
- Regional files: 451,977 unique identities.
- 551 regional identities are absent from the statewide files.
- 13 statewide identities are absent from all regional files.
- 451 shared identities have different normalized field values across the
  statewide/regional records.

No conflicting duplicate identities were detected inside the compared statewide
files or the lookup export. Regional extracts are preserved independently and
were not merged into a pretend single synchronized snapshot.

## Evidence and limitations

- Comparison verified October 31, 2026, 15:26 UTC.
- Lookup export timestamp: October 31, 2026, 14:42:51 UTC.
- Lookup status timestamp: October 31, 2026, 14:49:46 UTC.
- The copied status file says `collecting`, but that is stale saved metadata:
  the process was stopped. Its later progress totals are not the CSV row count.
- Acquisition date is not a verified weekly publication date.
- Raw source files remain unmodified. Manifests include SHA-256, byte sizes,
  row counts, actual layouts and quoting defects.
- Real-estate bulk statuses include involuntary inactive, suspended and
  probation even though the public-page coverage description emphasizes
  Current Active/Inactive.
- Appraisal layout actually has 20 fields, not the documented 21. No missing
  field was invented.

## Detailed results

- [Machine-readable summary](summary.json)
- [Matched field differences](matched-field-differences.csv)
- [Bulk-only identities](bulk-only.csv)
- [Lookup-only identities](lookup-only.csv)
- [Bulk file manifest](../bulk-dbpr/2026-10-31/manifest.json)
- [Lookup copy manifest](../lookup-dbpr/2026-10-31-stopped/manifest.json)

**Conclusion:** use bulk as the primary weekly license source and lookup as a
historical/detail verification supplement. They serve different coverage
purposes; neither missing identities nor cross-source field differences should
automatically change or delete approved LMS records.
