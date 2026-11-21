"""Compare two complete detail captures for the same NCREC prefix without publishing."""

import argparse
import hashlib
import json
import string
from datetime import datetime
from pathlib import Path

from collect_ncrec_broker_details import validate_saved
from collect_ncrec_listing import FIRM_URL, URL, validate_partition
from validate_ncrec_listing import decode_source_response


def load_capture(listing, archive, kind, require_fresh_details=False):
    source_url = URL if kind == "broker" else FIRM_URL
    raw = listing.read_bytes()
    metadata = json.loads(listing.with_name(listing.name + ".json").read_text(encoding="utf-8"))
    query = metadata["query"]
    name = query.get("name", "")
    prefix = name[:-1]
    valid_prefix = prefix.isalpha() if kind == "broker" else prefix.isalnum()
    if (metadata["sourceUrl"] != source_url or set(query) != {"name", "limit"}
            or query["limit"] != 0 or len(name) < 2 or not name.endswith("*")
            or not prefix.isascii() or not valid_prefix or prefix.upper() != prefix):
        raise ValueError("Capture is not an unlimited ASCII prefix query of the expected source")
    rows = validate_partition(raw, name[:-1], 0, kind)
    if (metadata["responseSha256"] != hashlib.sha256(raw).hexdigest()
            or metadata["responseEncoding"] != decode_source_response(raw)[1]
            or metadata["displayedRows"] != len(rows) or metadata["possiblyTruncated"] is not None):
        raise ValueError("Listing evidence does not match its manifest")
    listing_time = datetime.fromisoformat(metadata["capturedAtUtc"])
    if listing_time.tzinfo is None or listing_time.utcoffset() is None:
        raise ValueError("Listing capture timestamp lacks a timezone")
    detail_manifest = json.loads((archive / "manifest.json").read_text(encoding="utf-8"))
    expected = {"listingSha256": hashlib.sha256(raw).hexdigest(), "listingCount": len(rows),
                "coverage": "Unverified; detail crawl does not establish statewide completeness."}
    if kind == "firm":
        expected["kind"] = "firm"
    if detail_manifest != expected:
        raise ValueError("Detail archive does not match its listing")
    details = {}
    for row in rows:
        path = archive / (row["licenseNumber"] + ".json")
        validate_saved(path, row, kind)
        saved = json.loads(path.read_text(encoding="utf-8"))
        detail_time = datetime.fromisoformat(saved["capturedAtUtc"])
        if require_fresh_details and detail_time < listing_time:
            raise ValueError("Detail predates the listing capture")
        details[row["licenseNumber"]] = (saved["fields"], detail_time)
    return query, listing_time, details


def compare_details(old, new):
    added, changed, unchanged = [], [], 0
    for number, (fields, captured) in new.items():
        if number not in old:
            added.append(number)
            continue
        previous, previous_time = old[number]
        if captured <= previous_time:
            raise ValueError("Current detail is not newer than its baseline")
        differences = sorted(key for key in fields.keys() | previous.keys()
                             if fields.get(key) != previous.get(key))
        if differences:
            changed.append({"licenseNumber": number, "fields": differences})
        else:
            unchanged += 1
    return {
        "new": sorted(added),
        "changed": sorted(changed, key=lambda row: row["licenseNumber"]),
        "unchanged": unchanged, "missingFromCurrentListing": sorted(old.keys() - new.keys()),
    }


def compare_captures(baseline_listing, baseline_archive, current_listing, current_archive, kind):
    if kind not in ("broker", "firm"):
        raise ValueError("Unexpected capture kind")
    old_query, old_time, old = load_capture(baseline_listing, baseline_archive, kind)
    new_query, new_time, new = load_capture(current_listing, current_archive, kind, require_fresh_details=True)
    if old_query != new_query or new_time <= old_time:
        raise ValueError("Capture scopes differ or current listing is not newer")
    return {
        "kind": kind, "query": new_query, "baselineListingAtUtc": old_time.isoformat(),
        "currentListingAtUtc": new_time.isoformat(), **compare_details(old, new),
        "coverage": "Unverified. Missing identities require review, not deletion; names can move between prefixes.",
    }


def compare_all_prefixes(baseline_listings, baseline_details, current_listings, current_details,
                         kind, baseline_z_details=None):
    if kind not in ("broker", "firm"):
        raise ValueError("Unexpected capture kind")
    prefixes = string.ascii_uppercase + (string.digits if kind == "firm" else "")
    old_all, new_all, capture_times = {}, {}, {}
    for prefix in prefixes:
        old_archive = baseline_z_details if prefix == "Z" and baseline_z_details else baseline_details / prefix
        old_query, old_time, old = load_capture(baseline_listings / (prefix + ".response"), old_archive, kind)
        new_query, new_time, new = load_capture(
            current_listings / (prefix + ".response"), current_details / prefix, kind, require_fresh_details=True)
        if old_query != {"name": prefix + "*", "limit": 0} or old_query != new_query or new_time <= old_time:
            raise ValueError("Capture scopes differ or current listing is not newer for " + prefix)
        if old_all.keys() & old.keys() or new_all.keys() & new.keys():
            raise ValueError("Duplicate license identity across prefix captures")
        old_all.update(old)
        new_all.update(new)
        capture_times[prefix] = {"baseline": old_time.isoformat(), "current": new_time.isoformat()}
    return {
        "kind": kind, "prefixes": prefixes, "listingCapturedAtUtc": capture_times,
        **compare_details(old_all, new_all),
        "coverage": "Unverified. Missing identities require review, not deletion; other name prefixes may be absent.",
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline_listing", type=Path)
    parser.add_argument("baseline_archive", type=Path)
    parser.add_argument("current_listing", type=Path)
    parser.add_argument("current_archive", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--kind", choices=("broker", "firm"), default="broker")
    parser.add_argument("--all-prefixes", action="store_true",
                        help="Treat listing and archive arguments as directories containing prefix captures")
    parser.add_argument("--baseline-z-details", type=Path,
                        help="Alternate Z detail directory when using --all-prefixes")
    args = parser.parse_args()
    if args.baseline_z_details and not args.all_prefixes:
        parser.error("--baseline-z-details requires --all-prefixes")
    result = (compare_all_prefixes(args.baseline_listing, args.baseline_archive,
                                   args.current_listing, args.current_archive, args.kind, args.baseline_z_details)
              if args.all_prefixes else
              compare_captures(args.baseline_listing, args.baseline_archive,
                               args.current_listing, args.current_archive, args.kind))
    with args.output.open("x", encoding="utf-8") as output:
        json.dump(result, output, indent=2)
        output.write("\n")
    print(f"Compared validated details: {len(result['new'])} new, {len(result['changed'])} changed, "
          f"{result['unchanged']} unchanged, {len(result['missingFromCurrentListing'])} missing for review.")


if __name__ == "__main__":
    main()
