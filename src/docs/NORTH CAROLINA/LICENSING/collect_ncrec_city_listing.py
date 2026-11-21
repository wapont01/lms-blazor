"""Capture one NCREC broker city search; city and statewide coverage remain unverified."""

import argparse
import hashlib
import json
import re
from datetime import datetime, timezone
from pathlib import Path

from collect_ncrec_listing import URL, acquire_with_recovery
from validate_ncrec_listing import decode_source_response, validate_response


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("city", help="City search criterion")
    parser.add_argument("response", type=Path, help="New raw response file path")
    parser.add_argument("--limit", type=int, default=0, help="0 requests no explicit limit; otherwise 1-2000")
    args = parser.parse_args()
    if not re.fullmatch(r"[A-Za-z][A-Za-z .'-]{0,59}", args.city) or not 0 <= args.limit <= 2000:
        raise ValueError("Invalid city criterion or result limit")
    manifest_path = args.response.with_name(args.response.name + ".json")
    if args.response.exists() or manifest_path.exists():
        raise FileExistsError("Output evidence or manifest already exists")
    data = acquire_with_recovery("", args.limit, args.city)
    captured = datetime.now(timezone.utc).isoformat()
    with args.response.open("xb") as output:
        output.write(data)
    text, encoding = decode_source_response(data)
    records = validate_response(text, allow_empty=True)
    if args.limit and len(records) > args.limit:
        raise ValueError("Source result exceeds the requested limit")
    manifest = {
        "sourceUrl": URL, "query": {"city": args.city, "limit": args.limit},
        "capturedAtUtc": captured, "responseSha256": hashlib.sha256(data).hexdigest(),
        "responseEncoding": encoding, "displayedRows": len(records),
        "possiblyTruncated": len(records) == args.limit if args.limit else None,
        "coverage": "City query criterion only; source limits and matching semantics remain unverified.",
    }
    with manifest_path.open("x", encoding="utf-8") as output:
        json.dump(manifest, output, indent=2)
        output.write("\n")
    print(f"Saved {len(records)} identities for city criterion {args.city}; coverage remains unverified.")


if __name__ == "__main__":
    main()
