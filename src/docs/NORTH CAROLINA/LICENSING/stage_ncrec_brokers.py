"""Stage validated current-listing brokers for review; never publish or import."""

import argparse
import csv
import hashlib
import json
from datetime import datetime, timezone
from pathlib import Path

from collect_ncrec_broker_details import validate_saved
from collect_ncrec_listing import URL
from reconcile_ncrec_listings import load_listings, reconcile


FILENAME = "north-carolina-brokers.csv"
LEGACY_PATH = "NORTH CAROLINA\\staging\\" + FILENAME
COVERAGE = ("Incomplete A-Z broker review capture; source limits, non-ASCII prefixes and statewide "
            "coverage unverified. Missing details and missing listing identities are held for review; "
            "unchanged names may have stale detail fields.")


def stage(baseline, details, prior_z, current, changes, output):
    comparison = reconcile(baseline, current)
    if json.loads((changes / "listing-reconciliation.json").read_text(encoding="utf-8")) != comparison:
        raise ValueError("Change details do not match these validated listings")
    old, _, _ = load_listings(baseline)
    new, times, _ = load_listings(current)
    date = max(times.values()).date().isoformat()
    if output.exists():
        raise FileExistsError("Staging output must be a new directory")
    destination = output / "north-carolina" / date / "prepared" / "staging"
    destination.mkdir(parents=True)
    csv_path = destination / FILENAME
    holds = []
    imported = 0
    with csv_path.open("x", encoding="utf-8", newline="") as stream:
        writer = csv.DictWriter(stream, fieldnames=[
            "LicenseNumber", "PublishedName", "SourceLicenseType", "SourceStatus",
            "IssueDate", "LicenseLevel", "BicEligible", "DetailCapturedAtUtc", "DetailSha256", "EvidencePath",
        ])
        writer.writeheader()
        for number, record in sorted(new.items()):
            previous = old.get(number)
            changed = previous is None or previous["name"] != record["name"]
            if changed:
                root = changes / "details-by-prefix" / record["prefix"]
                expected = record
            else:
                root = prior_z if previous["prefix"] == "Z" else details / previous["prefix"]
                expected = previous
            path = root / (number + ".json")
            if not path.is_file():
                holds.append({"licenseNumber": number, "name": record["name"],
                              "reason": "Validated detail not yet available", "evidencePath": str(path)})
                continue
            validate_saved(path, expected)
            saved = json.loads(path.read_text(encoding="utf-8"))
            fields = saved["fields"]
            try:
                if fields["Issue Date"]:
                    datetime.strptime(fields["Issue Date"], "%m/%d/%Y")
            except ValueError:
                holds.append({"licenseNumber": number, "name": record["name"],
                              "reason": "Unrecognized published issue date", "evidencePath": str(path)})
                continue
            if not fields["Level"] or len(fields["Level"]) > 20 or fields.get("BIC Eligible") not in ("Yes", "No"):
                holds.append({"licenseNumber": number, "name": record["name"],
                              "reason": "Missing or invalid published level or BIC eligibility",
                              "evidencePath": str(path)})
                continue
            writer.writerow({
                "LicenseNumber": number, "PublishedName": fields["Name"], "SourceLicenseType": fields["Type"],
                "SourceStatus": fields["Status"], "IssueDate": fields["Issue Date"],
                "LicenseLevel": fields["Level"], "BicEligible": fields.get("BIC Eligible", ""),
                "DetailCapturedAtUtc": saved["capturedAtUtc"], "DetailSha256": saved["sha256"],
                "EvidencePath": str(path),
            })
            imported += 1
            if imported % 1000 == 0:
                print(f"Validated {imported} details for review; staging remains incomplete.", flush=True)
    holds.extend({"licenseNumber": item["licenseNumber"], "name": item["name"],
                  "reason": "Absent from current listing; not a deletion"} for item in comparison["missingForReview"])
    sha = hashlib.sha256(csv_path.read_bytes()).hexdigest().upper()
    manifest = {
        "SchemaVersion": 1, "Jurisdiction": "North Carolina", "CaptureDate": date,
        "CaptureDateMeaning": "Most recent current listing date; individual detail timestamps vary.",
        "PreparedAtUtc": datetime.now(timezone.utc).isoformat(),
        "Approval": "INCOMPLETE review staging only; no database import or approval.",
        "Files": [{"Path": "prepared\\staging\\" + FILENAME, "Role": "prepared",
                   "LegacyRelativePath": LEGACY_PATH, "Sha256": sha, "Bytes": csv_path.stat().st_size,
                   "OfficialSourceUrl": URL, "Coverage": COVERAGE, "Rows": imported}],
        "ListingReconciliation": comparison,
        "Held": holds,
    }
    manifest_path = output / "north-carolina" / date / "manifest.json"
    with manifest_path.open("x", encoding="utf-8") as stream:
        json.dump(manifest, stream, ensure_ascii=False, indent=2)
        stream.write("\n")
    with (output / "source-catalog.csv").open("x", encoding="utf-8", newline="") as stream:
        writer = csv.DictWriter(stream, fieldnames=["Jurisdiction", "LegacyRelativePath", "CaptureDate",
                                                    "Role", "OfficialSourceUrl", "Coverage"])
        writer.writeheader()
        writer.writerow({"Jurisdiction": "North Carolina", "LegacyRelativePath": LEGACY_PATH, "CaptureDate": date,
                         "Role": "prepared", "OfficialSourceUrl": URL, "Coverage": COVERAGE})
    print(f"Staged {imported} validated brokers; {len(holds)} identities held for review. "
          "No records imported or published.", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("details", type=Path)
    parser.add_argument("prior_z", type=Path)
    parser.add_argument("current", type=Path)
    parser.add_argument("changes", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    stage(args.baseline, args.details, args.prior_z, args.current, args.changes, args.output)


if __name__ == "__main__":
    main()
