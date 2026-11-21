"""Compare saved NCREC broker listings without treating absence as a deletion."""

import argparse
import json
import string
from datetime import datetime
from pathlib import Path

from collect_ncrec_ascii_partitions import collect_partition
from collect_ncrec_listing import validate_partition


def load_listings(root):
    records, times, hashes = {}, {}, {}
    for prefix in string.ascii_uppercase:
        listing = root / (prefix + ".response")
        manifest_path = listing.with_name(listing.name + ".json")
        if not listing.is_file() or not manifest_path.is_file():
            raise FileNotFoundError(f"Missing listing evidence for {prefix}")
        collect_partition(root, prefix)
        metadata = json.loads(manifest_path.read_text(encoding="utf-8"))
        captured = datetime.fromisoformat(metadata["capturedAtUtc"])
        if captured.tzinfo is None or captured.utcoffset() is None:
            raise ValueError(f"Listing timestamp lacks a timezone for {prefix}")
        times[prefix] = captured
        hashes[prefix] = metadata["responseSha256"]
        for record in validate_partition(listing.read_bytes(), prefix, 0):
            number = record["licenseNumber"]
            if number in records:
                raise ValueError(f"Duplicate license identity across prefixes: {number}")
            records[number] = {"prefix": prefix, **record}
    return records, times, hashes


def reconcile(baseline, current):
    old, old_times, old_hashes = load_listings(baseline)
    new, new_times, new_hashes = load_listings(current)
    if any(new_times[prefix] <= old_times[prefix] for prefix in string.ascii_uppercase):
        raise ValueError("Current listing must be newer than the baseline for every prefix")
    return {
        "baselineCount": len(old),
        "currentCount": len(new),
        "new": [new[number] for number in sorted(new.keys() - old.keys())],
        "changedNames": [{"baseline": old[number], "current": new[number]}
                         for number in sorted(old.keys() & new.keys())
                         if old[number]["name"] != new[number]["name"]],
        "missingForReview": [old[number] for number in sorted(old.keys() - new.keys())],
        "captureTimesUtc": {prefix: {"baseline": old_times[prefix].isoformat(),
                                      "current": new_times[prefix].isoformat()}
                            for prefix in string.ascii_uppercase},
        "listingSha256": {prefix: {"baseline": old_hashes[prefix], "current": new_hashes[prefix]}
                          for prefix in string.ascii_uppercase},
        "limitations": ("ASCII prefix listings only; statewide coverage and source limits are unverified. "
                        "Missing identities are not deletions. Status and other detail changes require "
                        "fresh detail captures, even when listing names are unchanged."),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("current", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    result = reconcile(args.baseline, args.current)
    with args.output.open("x", encoding="utf-8") as output:
        json.dump(result, output, ensure_ascii=False, indent=2)
        output.write("\n")
    print(f"Compared {result['baselineCount']} baseline and {result['currentCount']} current identities: "
          f"{len(result['new'])} new, {len(result['changedNames'])} changed names, "
          f"{len(result['missingForReview'])} missing for review. Coverage remains unverified.")


if __name__ == "__main__":
    main()
