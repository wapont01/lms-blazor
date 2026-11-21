# State licensing Q&A source assessment

Assessment date: **2026-10-23**.

This is the saved baseline for future source collection and Q&A improvements.
The user requested that this assessment be retained so they can help supply
missing or stronger sources. Revisit this document when asked for the state
licensing Q&A summary; do not assume all states have equally reliable coverage.

## Implementation baseline

- 257 substantive answers across all 50 states, with at least five per state.
- Each answer has source citations, a review date, and currency limitations.
- Generic unanswered-state placeholders and internal LMS catalog explanations
  were replaced with researched licensing answers.
- The state dropdown and state-specific URLs are retained.
- All 50 rendered state pages were checked. Ten focused licensing tests and the
  Web build passed.
- These checks validate coverage, citation paths, and rendering, not legal
  correctness or current regulatory approval.

Answer content:

- [Alabama through Missouri](../Lms.Application/Services/StateLicensingContent.FirstHalf.cs)
- [Montana through Wyoming](../Lms.Application/Services/StateLicensingContent.SecondHalf.cs)
- [Reference service and citation model](../Lms.Application/Services/StateLicensingReferenceService.cs)
- [Licensing page](../Lms.Web/Components/Pages/StateLicensing.razor)

## Rating criteria

**Well-founded:** substantive official materials support the principal topics
covered. Saved documents can provide a good foundation without establishing
that every rule remains current.

**Partially supported:** useful factual answers exist, but topic gaps, dated
material, or indirect verification prevent a comprehensive-guide rating.

**Insufficiently supported:** the evidence still needs substantial strengthening,
even though the page contains substantive answers.

A minimum answer count, citation count, or passing test does not establish
evidence quality. A review date is not a document's effective date. Search-result
excerpts are weaker than reading the underlying official document. A guide hosted
by a school is not the same as retrieving it directly from the regulator.

## Well-founded: 18 states

### Retrieved official pages or primary documents: 9

| State | Evidence context |
| --- | --- |
| Arkansas | Official licensing page retrieved during research. |
| California | Official licensing page retrieved during research. |
| Delaware | Official licensing page retrieved during research. |
| Louisiana | Official licensing page retrieved during research. |
| Nebraska | Retrieved official requirements support the initial education pathway; research identified 96 hours rather than the older 66-hour figure. |
| North Carolina | Actual April 2026 NCREC licensing booklet reviewed from a public school-hosted copy. This is an official document obtained through a mirror, not directly from NCREC. |
| Oregon | Retrieved official material includes 2026 education changes. |
| South Carolina | Retrieved statutory/official material distinguishes the entry associate category and renewal-cycle provisions. |
| Virginia | Retrieved primary sources substantively support the main topics covered. |

North Carolina booklet used:
https://www.superiorschoolnc.com/wp-content/uploads/2026/09/RELINC-April-2026.pdf

### Substantive saved official materials or mixed legal sources: 9

| State | Evidence context and limitation |
| --- | --- |
| Montana | Substantive saved official materials; confirm later amendments. |
| Nevada | Substantive saved official materials covering core topics; not live legal verification. |
| New Hampshire | Saved handbook and 2024 rule update, supplemented by retrieved legal text; current online application mechanics remain unverified. |
| New Jersey | Saved official licensing guidance and 2025-2027 CE material; check subsequent updates. |
| Pennsylvania | Substantive saved official materials; confirm current instructions. |
| Tennessee | Substantive saved material includes a 2026 FAQ. |
| Vermont | Saved renewal material includes February 2026 guidance. |
| Washington | Substantive saved official sources; confirm current instructions. |
| Wyoming | Substantive saved official material distinguishes salesperson and responsible-broker CE; confirm later changes. |

## Partially supported: 29 states

| State | Follow-up needed |
| --- | --- |
| Alabama | Strengthen directly reviewed current licensing and renewal sources; not all official web references were directly fetched. |
| Alaska | Strengthen current primary-source coverage and first-renewal/activation details. |
| Arizona | Useful initial-license evidence, but insufficient directly retrieved current material across the full lifecycle for the final conservative rating. |
| Colorado | Useful initial-license evidence; improve direct verification and renewal/first-cycle coverage. |
| Connecticut | Strengthen substantive current official materials beyond narrow local captures and indirectly checked references. |
| Florida | Improve directly reviewed current renewal/postlicensing evidence and category-specific exceptions. |
| Georgia | Strengthen directly reviewed official material and complete first-renewal/CE coverage. |
| Hawaii | Saved curriculum includes 2020 material; obtain current licensing, application, and renewal guidance. |
| Idaho | Strengthen current initial licensing and first-renewal/CE evidence, distinguishing salesperson from broker guidance. |
| Indiana | Strengthen direct official verification and first-renewal/postlicensing coverage. |
| Iowa | Useful initial-license evidence; strengthen directly retrieved current materials and renewal exceptions. |
| Kansas | Strengthen current primary sources and first-renewal/CE details. |
| Kentucky | Obtain stronger directly reviewed regulator licensing and renewal documents; internal development notes are not authorities. |
| Maine | Useful saved qualifying-education guidance, but current full licensing lifecycle and renewal evidence need strengthening. |
| Maryland | Strengthen current primary-source coverage beyond application material, especially renewal/first-cycle details. |
| Massachusetts | Saved regulation capture includes 2013 material; replace or corroborate with current regulations and instructions. |
| Minnesota | Strengthen direct official verification and renewal/first-cycle specifics. |
| Mississippi | Saved rules dated February 2025; check later amendments and complete lifecycle coverage. |
| Missouri | Useful initial eligibility evidence; strengthen current direct verification and renewal/first-cycle coverage. |
| New Mexico | Licensing/rules evidence is substantive, but CE sheet dates to 2021; first-cycle exceptions and postlicensing need confirmation. |
| New York | Initial licensing, supervision, and exam sources retrieved; renewal CE figure was search-backed only. Mandatory topics and first-renewal specifics need stronger verification. |
| North Dakota | Official application/exam/transfer and 2025-2026 CE material available; initial 90-hour detail relies on saved provider guidance. Background/postlicensing coverage needs work. |
| Ohio | Saved official guidance supports the 100-hour initial pathway; renewal workflow and retrieved legal CE text available. First-year postlicensing total and deadline need verification. |
| Oklahoma | Initial provisional-sales-associate education/application/exam evidence is useful; renewal FAQ dates to 2020. Initial postlicensing hours and sponsor activation need confirmation. |
| Rhode Island | Actual exam handbook and official 2022 rule explanation reviewed; initial education detail was search-index-backed. Background checks, renewal dates, and first-cycle exceptions need work. |
| South Dakota | Official initial education and postlicensing/CE evidence is useful; background and sponsor-activation details need confirmation. |
| Utah | Official initial education, exam, fingerprinting, and first-renewal education evidence is useful; broker-affiliation process is not adequately covered. |
| West Virginia | Retrieved official initial licensing/exam/sponsor material is strong; renewal answer relies on 2024 material and first-renewal exception needs confirmation. |
| Wisconsin | Retrieved official initial licensing, examination, association, and ordinary CE guidance is strong; first-renewal exemption was not established. |

The first research pass described Arizona, Colorado, Iowa, and Missouri as strong
for the material found. The final user-facing assessment conservatively placed
them in this partial group because broader current-source verification and
renewal coverage were insufficient. Preserve this distinction when summarizing.
Some first-half gaps above are research follow-up priorities rather than proof
that a specific requirement is absent from the state's actual rules.

## Insufficiently supported: 3 states

| State | Main limitation | Best next source contribution |
| --- | --- | --- |
| Illinois | Sparse directly reviewed local licensing evidence; referenced regulator pages were not directly retrieved. | Current IDFPR broker applicant checklist, education/exam guidance, and first-renewal/ordinary renewal rules. |
| Michigan | Insufficient directly reviewed primary material; regulator references relied on search rather than full retrieval. | Current LARA salesperson licensing guide, application requirements, and CE/renewal guidance. |
| Texas | Actual examination handbook reviewed, but much initial licensing and renewal guidance remains search-index-backed because TREC page retrieval failed. | Downloaded current TREC sales-agent application/qualification guidance, SAE first-renewal rules, and ordinary CE requirements. |

## Research provenance and limits

- First half: 25 states, 125 answers, 16 unique saved-source paths across 15
  states. Arkansas, California, Delaware, and Louisiana licensing pages were
  directly fetched. Other online official references in this batch were
  identified through search rather than independently retrieved in full.
- Second half: 25 states, 132 answers, 44 unique saved-source paths. Reported
  citation occurrences: 83 saved-source, 50 retrieved primary-document/page
  citations (including six to the mirrored NCREC booklet), two retrieved legal
  reproductions, and seven search-index-only citations. These are citation
  occurrences, not counts of independent documents.
- Search-only second-half citations: five Texas, one Rhode Island initial
  education, and one New York CE citation.
- No internal development/sample notes should be used as licensing authorities.
- The answer-level citations are the detailed source inventory; this assessment
  is an evidence-quality baseline, not a separate legal source.

## Follow-up workflow

1. Prioritize Illinois, Michigan, and Texas.
2. Then collect current renewal, first-renewal/postlicensing, and activation
   guidance for partially supported states.
3. Prefer official downloaded guides, statutes/rules, applicant checklists,
   candidate handbooks, and regulator renewal FAQs. Include the original URL,
   document title, effective/revision date, license category, and capture date.
4. Read the actual supplied document and reconcile conflicts before updating an
   answer. Do not upgrade a state solely because a new file or URL exists.
5. Update the answer citations and this assessment together, documenting the new
   review date, remaining gaps, and reasons for any rating change.

This document records the 2026-10-23 baseline. Later summaries should say whether
they repeat this baseline or reflect a newer source review.

## Admin editing added on 2026-10-23

The baseline answers and their citations are now imported into the database.
Admins edit questions, answers, and private source notes at
`/admin/licensing-qa`, save drafts, and publish explicitly. Non-admin visitors
see published questions and answers only; removing source details from that
view does not remove the underlying source records.

The content files linked above remain the original import baseline. Subsequent
admin edits live in `StateLicensingEntries` and are not written back to those
files. When reassessing sources, review the current database entries and their
admin-only notes as well as this baseline. Startup never overwrites an imported
entry merely because an admin edited or unpublished it.
