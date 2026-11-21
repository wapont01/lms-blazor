# Commission roster sources

This is the canonical home for locally collected roster source files. Keep
rosters separate from the course, statute and licensing-reference documents in
`src/docs`.

## State coverage and collector gaps

Record known state-specific coverage gaps and collector limitations in
[inventory.csv](inventory.csv) and, when investigated, in the
[regulatory source registry](../../docs/REGULATORY%20LOOKUP%20SOURCES.json).
Distinguish partial captures from verified rosters, identify unresolved
validation and incremental-update limitations, and note official paid-list
alternatives and their terms. Do not purchase a list without authorization.

## Keeping the collector host awake

On Windows, the app automatically holds system and execution power requests
for the duration of an active network roster collection, including its retries,
validation and publication. Completion, cancellation, failure or process exit
releases protection. Each concurrent collection owns its own request, so finishing
one does not release another's protection. Manual folder/file imports and idle
scheduler waits do not acquire it.

This works on the computer running the collector, not on a remote browser.
No administrator setup or permanent AC/battery sleep, hibernation or display
settings are changed; the screen may still turn off. Native acquisition failures
fail the run explicitly. Other operating systems log an unsupported-platform
warning and require their hosting environment to keep the process awake.

Expand **Collection power settings** in the admin collection panel to see the
host power source and active/protected collection counts. The plugged-in and
battery switches independently control temporary sleep/idle-hibernation
protection (both default on). Changes apply to running collections and power
source changes within five seconds. They are saved under the application's
`App_Data/collection-power-settings.json`, not to machine-wide power settings.
Deploy this settings file with the app to retain the policy on another host;
`CollectionPower:SettingsFilePath` can override its location.
Protection errors appear in the panel and server logs until the affected
collection recovers or ends; another collection cannot clear its error. Settings apply across
states on that app host. Session-only external collectors are not controlled
by this panel.

Windows power policies still take precedence: deliberate sleep/lid close,
critical-battery actions and forced shutdown are not overridden. On Modern
Standby hardware using battery power, Windows limits system/execution requests
to five minutes beyond the configured sleep timeout. Use plugged-in power for
unattended long collections on those machines; protection is not a guarantee
against every form of suspension.

## Campaign collection policy

An isolated empty, malformed, missing, or identity-mismatched detail must not
abort an overnight campaign. Retry the detail a limited number of times using
the source's safe request flow. If it still fails, record its listing identity,
reason, and review status durably, then continue with the next safe record or
batch. Leave it out of the verified results, surface it as unresolved for admin
review, and revisit it on a later update. Finishing the pass with gaps does not
make the roster complete.

This is the standard for all scrapers, not a blanket exception handler.
Listing-wide failures, broken pagination or session identity, access challenges,
and inability to persist checkpoints or unresolved records must not be treated
as isolated detail gaps. Pause or stop the affected work if it cannot proceed
safely.

North Carolina's listing-driven campaign and the native Arkansas, Mississippi,
and North Dakota detail collectors implement this policy. The native admin
Directory and Statistics pages show a read-only unresolved list, refreshed
every 15 seconds. The native evidence stores license identity and rejection
metadata only, not the rejected response body. Arkansas reuses verified
per-license checkpoints, and North Dakota reuses sparse checkpoints only
after verifying the full directory sequence. Mississippi retries pending
identities rather than reusing their published baseline details.

The standalone Mississippi campaign keeps sparse verified detail checkpoints
and per-scope `unresolved` files; a scope with gaps cannot be packaged.
The historical Rhode Island corporation extractor writes an unresolved
sidecar and labels its business-entity outputs partial when there are gaps.
These standalone sidecars are not displayed in the native admin table.
Page-only scrapers and published roster downloads do not fetch separate
record details; their page-level completeness guards still apply. Legacy
numeric North Carolina probes are not part of the listing-driven campaign.

## Shared native collection recovery

Native collectors use `CollectionRequestRecovery` for their request retries and
the shared coordinator uses it for file-level recovery. Ordinary transient
connections, request timeouts (including direct `TimeoutException`) and HTTP
408/429/5xx use three-attempt bursts with 5/10-second backoff. Exhausting a
burst schedules another on the same request after 120, 240, 480, then at most
900 seconds, instead of ending collection after the third transient failure.
Progress explicitly reports each scheduled wait; cancellation and the original
collection deadline still apply. TLS/certificate authentication failures are
not classified as transient, even when wrapped in an HTTP exception.
Windows socket errors 10013/10065, including wrapped
stream errors, instead permit retries every 30 seconds inside a five-minute
recovery window. Cancellation interrupts waits immediately; an acquisition's
original deadline remains in force. Recovery messages appear in collection
progress and retained failure evidence. No network settings, VPN, firewall or
machine-wide power policy is changed.

`Retry-After` overrides shorter backoff, with waits up to one hour supported.
A source-requested wait over one hour
stops immediate retries and is propagated to coordinator scheduling. Forbidden
or unauthorized responses, challenges, changed schemas, invalid evidence,
local disk errors and deterministic South Dakota city errors are not retried as
transient connections. South Dakota retains failed-city evidence instead of
inventing zero results.

Safe resume remains source-specific: Arkansas, Georgia, North Dakota and South
Dakota firm cities revalidate their existing checkpoints. Mississippi reuses
verified baseline details. Tennessee rechecks the previous page after a
transient pagination failure before retrying. Interrupted Tennessee runs retain
page checkpoints for 24 hours; a new run re-requests and compares every saved
page before continuing, so resume still requires the source to be available.
New Mexico retains repeat-verified category checkpoints for 24 hours and rechecks
each against a fresh query before reuse. A changed checkpoint stops the run and
the next attempt starts a fresh capture; prior evidence remains. Other download workflows restart the affected file with
failed bytes retained. This is not universal cursor resume or proof of an
incremental change feed. External session scripts, including the running
Indiana capture, do not automatically inherit this native-app implementation.
The standalone Mississippi full-collection queue separately uses the same
120/240/480/900-second capped recovery schedule until its original 23-hour
deadline, validates checkpoints before resume, honors supported `Retry-After`
up to one hour, and does not retry certificate or local-data failures.
The bounded Georgia development-sample script now includes response-body reads
in transport recovery and rejects non-transient/certificate failures without
retry. Its three-attempt sample limit remains intentional; it is not the native
statewide collector and does not acquire statewide coverage.

The shared request policy is used by native Arkansas, Georgia, Mississippi,
Tennessee, New Mexico, North Dakota, South Dakota and South Dakota firm-city
acquisition, plus the common bulk-file download coordinator. This does not
silently convert every state's schema/identity validation error into a network
error. Their completeness, session-index stability and publication guards remain
source-specific; a partial roster must not pass as a complete one.

The standalone North Carolina detail collector separately retries malformed
detail pages with fresh connections and keeps persistent rejects as unresolved
evidence for the admin review table, outside validated checkpoints. Consecutive
rejects trigger a capped cooldown. Its review table also shows the saved
name, capture and prefix from its separate archive.
Its atomic checkpoint writer also has bounded retries for Windows error 1450
(temporary system-resource exhaustion), without treating other disk failures
as transient network errors or accepting an unsaved detail as captured.
For a separate fresh A-Z listing capture, `reconcile_ncrec_listings.py`
compares validated snapshots across all prefixes, flags new identities, name
changes and missing identities, and never treats absence as deletion.
`collect_ncrec_listing_changes.py` can capture details for additions and renamed
identities in a separate resumable archive; it does not refresh unchanged names,
import records, or establish complete statewide coverage. Changes to status or
other details require a fresh detail pass even when the listing name is unchanged.
`stage_ncrec_brokers.py` validates saved details against their original listings,
uses current evidence for newly listed or renamed brokers, and creates a separate
canonical `north-carolina-broker-review` source set. Missing or absent identities
are recorded for review, not interpreted as deletions. The import tool marks this
source set INCOMPLETE and only permits pending review, preserving the published
broker level and BIC eligibility when both are valid. Details captured before the
current listing may be stale; staging does not refresh or publish them.

The directory and statistics selectors offer all 50 states plus stored
additional jurisdictions. Licensing Q&A uses the existing cited 50-state
catalog. Native acquisition/import providers currently exist for 35 states;
manual-only providers keep Auto Collect unavailable. States without a native
provider retain normalized snapshot import/review and statistics, with an
explicit missing-collector notice. This page coverage is not complete roster
coverage. No live collection is started and no recurring schedule is enabled by
this work.

November 14 validation: 91 focused recovery/power/checkpoint tests, 41
licensing/statistics tests and two browser checks passed. The broader collector
suite remains blocked by the existing Florida `RegulatoryFirms.Industry`
required-field import failure and Georgia/Mississippi's 5 GiB free-disk
requirement (about 1.9 GB was available). Do not bypass these checks or treat
this as a clean full-suite or all-state live-acquisition result.

## Organized source baseline (2026-10-24)

The catalog contains 461 files (1,346,246,541 bytes) organized into 76 capture
folders: 48 states, Puerto Rico and one shared multi-state collection. All copies
were SHA-256 verified, and a repeated apply copied zero files. Alabama, District
of Columbia and Wisconsin have no captured roster source files to organize.
This is source-file coverage, not the number of imported or searchable states.

## Import pass (2026-10-24)

The canonical importer registered current snapshots for 26 jurisdictions, with
599,646 individual credential records, 50,712 firm records and 157,364 published
firm/person affiliations. These totals cover this import pass, not all records
already in the application, and do not count historical superseded snapshots.
They are credentials, not a deduplicated count of people.

The running roster selector was verified to offer **47 states plus Puerto Rico**.
Alabama and Wisconsin have no captured roster; New Mexico has firms only. DC also
has no captured roster. Browser checks exercised Arizona, Colorado, Ohio and
Puerto Rico, including full numeric-part matching in Arizona and combined
name/type/firm filtering in Ohio. Results remain paginated at 20 with explicit
student confirmation. The web build and 29 focused import/search tests passed.

See [the initial import report](import-results-20261024.json) and
[the supplemental report](import-results-20261024-supplement.json) and
[the current gap-recovery report](import-results-20261024-gaps.json) for
per-jurisdiction counts, immutable source hashes, explicit exclusions, warning
row numbers and snapshot IDs. The supplemental pass adds Mississippi companies
and branches and a new Ohio snapshot with published primary-firm references.
Ohio effective/renewal dates are not treated as original license issuance.
Earlier snapshots and user links were not replaced.

The gap-recovery pass added 53 source-supported firms: New Jersey now has 74
(52 additional single-name company credentials, with verified profiles taking
precedence), and Louisiana has 69 (one exact repeated name/AKA value collapsed
without truncating distinct aliases). Connecticut's mixed broker sample
reconciles seven already verified firms; 13 holders remain unclassified.
Six New Jersey credentials with multiple aliases (12 source rows) still need
verified legal-name profiles. Individual and affiliation totals did not change.
All three replacement snapshots received owner-authorized interim approval;
repeat-import safety and unchanged unrelated table counts were verified.
The 34 focused import/search tests passed.

Interim acceptance follows the workspace owner's explicit instruction; it is
audited without impersonating an administrator. Future runs default to
`PendingReview` unless `--approve-interim` is explicitly supplied. Approval does
not establish student ownership, create account links or change certificates.

## Massachusetts and New Mexico review imports (2026-11-14)

Massachusetts has a new `PendingReview` snapshot with **385,101 individual
credentials**. Its 18 review-hold source rows remain separate; the older
individual and firm snapshots were not replaced.

On November 15, a session-only New Mexico refresh captured and repeat-verified
**25,996 individual authorizations** and **5,277 Trade Name authorizations**
(5,130 Active). A new `PendingReview` snapshot imports **23,382 individuals**
and **5,277 firms**; **2,614 source rows** remain held, including all 1,300
duplicate individual typed-license groups. One previously active
firm was not returned. Missing records are not deletions. The repeat verifies
short-term source consistency, not statewide completeness. App-integrated
collection has since been integrated and tested with mocked responses and the
official bootstrap, but a live native run has not been verified. Unchanged
native captures reuse their snapshot after checking its stored evidence.
Changed native captures retain immutable review snapshots using membership
records, sharing unchanged source, individual and firm rows and writing new
rows for changes. The first native capture must materialize its baseline:
the existing canonical import does not contain native source records. Missing
rows remain observations, and ambiguous identities remain held. The membership
database migration was tested on a synthetic database and applied to the live
database without changing existing roster rows. The earlier session-only firm
run finished before its sleep-protection helper acquired a handle.

The preceding November 14 New Mexico `PendingReview` snapshot has **23,380 individuals** and
the **5,116 firms** from its previously captured entity roster. All 25,994 raw
individual source rows reconcile to those 23,380 candidates plus **2,614 held
rows**. Holds cover every duplicated typed-license group, including distinct
authorization IDs with matching observed fields, plus missing names and
overlength identifiers. No current status is guessed and no identifiers are
truncated. Published local period-end dates map to expiration; period-start
dates are not presented as original issue dates. Original JSON, prepared
candidates, holds, source references and hashes remain local.

Both imports used checked SQLite safety backups, transactional writes,
idempotent repeat verification and unchanged unrelated application counts.
They are database imports for review, **not approvals or publication**.
Neither establishes statewide completeness. Indiana's independent file-based
collection was not stopped or restarted.

On November 15, Indiana received a separate `PendingReview` snapshot with
**24,752** broker and instructor credentials and no firms. One unavailable
detail and two previously seen brokers absent from later reconciliation remain
in the three-row hold file. Other statuses, associate brokers and salespersons,
company details and employees were not collected. The capture is incomplete.
The November 15 Indiana and New Mexico imports shared a checked pre-import
backup, passed field-by-field comparison and idempotence checks, and did not
change unrelated table counts. Existing snapshots were preserved.

Remaining coverage limits:

- Alabama, District of Columbia and Wisconsin have no captured roster source.
- New Mexico's approved snapshot still has firms only. The new individual
  snapshot remains `PendingReview`; its held records require further source
  reconciliation before acceptance.
- Connecticut imports the 20-person Hartford salesperson sample and verified
  firms. Its mixed person/business broker-category capture is retained for
  classification rather than classifying holders by their names.
- Other city-, county- or surname-limited captures remain limited samples.
  Importing them does not establish statewide completeness.
- Missing identifiers/names, overlength fields and source test/delete
  placeholders are excluded explicitly with source row references. Appraiser,
  cemetery and other non-real-estate categories are not treated as brokers.
- Rhode Island has 197 source expirations that repeat an internal record ID
  instead of a date; those dates remain unknown, with warnings.
- Only explicit firm/person relationships with imported endpoints are linked.
  Person/person and firm/firm edges cannot be represented as firm/person
  affiliations and remain in source evidence along with unresolved endpoints; no
  broker-in-charge or account ownership is inferred.

## Import command

From `src`, preview all registered source mappings without changing the DB:

```powershell
dotnet run --project .\tools\Lms.RosterImport -- .\data\rosters .\Lms.Web\App_Data\lms.db .\preflight-report.json
```

Add `--state Massachusetts` to preview one jurisdiction only. To apply that
jurisdiction, add both `--state Massachusetts` and `--apply`; unrelated
state-specific files are not opened. Shared multi-state sources are filtered
to the requested state before mapping. Without `--state`, the tool processes
all prepared jurisdictions. The default apply status is
`PendingReview`; add `--approve-interim` only with explicit owner authorization.
Use a new report path each time. The tool requires an existing migrated SQLite
database and makes a consistent SQLite backup before writing. The backup must
pass SQLite `quick_check` before any import transaction starts. An alternate
existing backup directory can be specified with `--backup-directory <path>`.
Each jurisdiction is transactional; previously committed jurisdictions survive
a later failure and are skipped on a repeat. Reports are checkpointed after
each jurisdiction and marked `Complete` only after all succeed.

Source SHA-256 verification, count reconciliation, repeat-import checks and
unchanged user/enrollment/certificate/account-link/request counts are mandatory.
The importer never refreshes or deletes a reviewed snapshot in place. Bump the
parser version/fingerprint for mapping changes and create a new snapshot.
Snapshots retain provenance through the import audit/report and canonical
manifest; source payloads stay local, not in an ad hoc database evidence table.

Capture dates remain unknown for 123 files (`undated`). Seven files have no
single established official URL: five shared multi-source assets, a West Virginia
ARELLO capture and a Wyoming appraisal-discipline file. Missing metadata is left
explicit rather than invented. Cataloged supporting material may include firm,
appraiser or discipline records; these are not automatically individual
real-estate licensee rosters.

```text
src/data/rosters/
  source-catalog.csv
  inventory.csv
  <state-or-territory-slug>/
    <YYYY-MM-DD-or-undated>/
      manifest.json
      raw/
      prepared/
  multi-state/
    <YYYY-MM-DD-or-undated>/
      manifest.json
      raw/
      prepared/
```

- **raw**: unchanged commission downloads, public-search captures and original
  evidence. Preserve original filenames and necessary source subdirectories.
- **prepared**: derived import datasets, filtered samples, relationship files
  and their preparation metadata. These are not substitutes for raw evidence.
- **manifest.json**: jurisdiction, source capture date, official source URL,
  coverage limitations, original location, byte length and SHA-256 for every
  stored file. An unknown capture date is `undated`; never substitute a copy date.
- **source-catalog.csv**: machine-readable registry driving source organization.
- **inventory.csv**: human-facing source coverage and import-gap inventory.
  Coverage and import status describe the inventory date, not a live DB query.
- **multi-state**: datasets inherently spanning multiple states. Do not duplicate
  those files into every state folder or imply nationwide coverage.

## Organizing and verifying files

Run from the repository root using Windows PowerShell. The execution-policy flag
applies only to that process; it does not change the machine's policy.

```powershell
# Validate the catalog and preview totals without copying anything.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\src\tools\Organize-RosterSources.ps1

# Copy missing files, verify SHA-256 and write per-capture manifests.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\src\tools\Organize-RosterSources.ps1 -Apply

# Require all canonical files and manifests to exist and match.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\src\tools\Organize-RosterSources.ps1 -VerifyOnly
```

Run the isolated organizer regression checks without accessing real roster data:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\src\tools\Test-RosterSourceOrganization.ps1
```

The organizer never overwrites differing source content, moves/deletes legacy
files, imports records, changes snapshot approval, or writes to the database.
Repeating it with unchanged sources copies nothing. A changed capture belongs in
a new dated folder, not over an existing immutable source. When two captures
occur on the same date, extend the folder convention and organizer explicitly
before recording them; do not replace the first capture.

## Compatibility and version control

Existing importers still reference files under `src/docs`. Their legacy files
remain intact during this transition; canonical copies are hash-verified
against them. New import work should resolve sources from this dedicated
store. Retire legacy copies only after their importers and tests are migrated.

Commit tooling, documentation and metadata catalogs, not licensee datasets.
The `raw` and `prepared` directories are ignored by Git. Keep local data backed
up separately; Git is not a roster backup. Do not place credentials, personal
contact data or licensee rows in catalogs/manifests.

The application database remains `src/Lms.Web/App_Data/lms.db`. Its approved
snapshots are what search uses; the presence of a source file here does not
mean it has been imported, approved, or verified as belonging to a student.
