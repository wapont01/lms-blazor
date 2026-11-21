"""Capture ASCII broker or firm name-prefix queries; coverage outside them is unverified."""

import argparse
import hashlib
import json
import os
import string
import time
from datetime import datetime, timezone
from pathlib import Path

from collect_ncrec_listing import FIRM_URL, URL, acquire_with_recovery, validate_partition
from validate_ncrec_listing import decode_source_response


def collect_partition(root, prefix, kind="broker"):
    if kind not in ("broker", "firm"):
        raise ValueError("Unexpected search kind")
    source_url = URL if kind == "broker" else FIRM_URL
    response = root / (prefix + ".response")
    manifest_path = root / (prefix + ".response.json")
    if response.exists() != manifest_path.exists():
        raise ValueError(f"Incomplete prior evidence for {prefix}; inspect it before continuing")
    if response.exists():
        data = response.read_bytes()
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        records = validate_partition(data, prefix, 0, kind)
        if (manifest["sourceUrl"] != source_url or manifest["query"] != {"name": prefix + "*", "limit": 0}
                or manifest["responseSha256"] != hashlib.sha256(data).hexdigest()
                or manifest["responseEncoding"] != decode_source_response(data)[1]
                or manifest["displayedRows"] != len(records) or manifest["possiblyTruncated"] is not None):
            raise ValueError(f"Existing evidence does not reconcile for {prefix}")
        return len(records), False
    data = (acquire_with_recovery(prefix, 0) if kind == "broker"
            else acquire_with_recovery(prefix, 0, kind=kind))
    captured = datetime.now(timezone.utc).isoformat()
    with response.open("xb") as output:
        output.write(data)
    records = validate_partition(data, prefix, 0, kind)
    manifest = {
        "sourceUrl": source_url, "query": {"name": prefix + "*", "limit": 0},
        "capturedAtUtc": captured, "responseSha256": hashlib.sha256(data).hexdigest(),
        "responseEncoding": decode_source_response(data)[1],
        "displayedRows": len(records), "possiblyTruncated": None,
        "coverage": "Prefix query only; global coverage and source limits remain unverified.",
    }
    with manifest_path.open("x", encoding="utf-8") as output:
        json.dump(manifest, output, indent=2)
        output.write("\n")
    return len(records), True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("--kind", choices=("broker", "firm"), default="broker")
    args = parser.parse_args()
    args.archive.mkdir(parents=True, exist_ok=True)
    lock = args.archive / "crawl.lock"
    fd = os.open(str(lock), os.O_CREAT | os.O_EXCL | os.O_WRONLY)
    try:
        try:
            os.write(fd, str(os.getpid()).encode("ascii"))
        finally:
            os.close(fd)
        prefixes = string.ascii_uppercase + (string.digits if args.kind == "firm" else "")
        for prefix in prefixes:
            count, fetched = collect_partition(args.archive, prefix, args.kind)
            print(f"{prefix}*: {count} identities ({'captured' if fetched else 'checkpoint validated'}); "
                  "coverage remains unverified.", flush=True)
            if fetched:
                time.sleep(5)
        print("ASCII query pass finished; source limits, other name prefixes and statewide completeness remain unverified.")
    finally:
        lock.unlink()


if __name__ == "__main__":
    main()
