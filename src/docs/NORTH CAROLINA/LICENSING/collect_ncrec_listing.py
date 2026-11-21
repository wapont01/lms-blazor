"""Capture one bounded NCREC broker-name prefix query, not a statewide roster."""

import argparse
import hashlib
import http.cookiejar
import http.client
import json
import re
import socket
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from pathlib import Path

from collect_ncrec_broker_details import SourceOnlyRedirect, is_transient_url_error
from validate_ncrec_listing import decode_source_response, validate_response


URL = "https://license.ncrec.gov/ncrec/oecgi3.exe/O4W_LIC_SEARCH_NEW"
FIRM_URL = "https://license.ncrec.gov/ncrec/oecgi3.exe/O4W_FIRM_SEARCH_NEW"
MAX_BYTES = 4 * 1024 * 1024


def acquire(prefix, limit, city="", kind="broker"):
    if kind not in ("broker", "firm"):
        raise ValueError("Unexpected search kind")
    url = URL if kind == "broker" else FIRM_URL
    dispatch = "O4W_LIC_SEARCH_NEW" if kind == "broker" else "O4W_FIRM_SEARCH_NEW"
    label = prefix + "*" if prefix else "city " + city
    for attempt in range(3):
        try:
            opener = urllib.request.build_opener(
                urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()), SourceOnlyRedirect())
            with opener.open(url, timeout=60) as response:
                form_bytes = response.read(MAX_BYTES + 1)
            if len(form_bytes) > MAX_BYTES:
                raise ValueError("Search form exceeds size limit")
            form = decode_source_response(form_bytes)[0]
            session = re.search(r'o4wuniqueID="([^"]+)"', form)
            if not session:
                raise ValueError("Official search form did not expose a session ID")
            fields = {
                "O4WDispatch": dispatch, "O4WControl": "SUBMITBTN", "O4WEvent": "CLICK",
                "O4WControlBackup": "SUBMITBTN", "Name": prefix + "*" if prefix else "",
                "NO": str(limit) if limit else "", "O4WUniqueID": session.group(1), "O4WSubCount": "1",
                "O4WMobile": "0", "O4WThisDispatch": dispatch,
            }
            if kind == "broker":
                fields.update({"LIC_NO": "", "CITY": city, "County": ""})
            else:
                fields.update({"FIRM_NO": "", "Trade": "", "City": city})
            request = urllib.request.Request(url, data=urllib.parse.urlencode(fields).encode("ascii"),
                                             headers={"User-Agent": "LMS roster evidence collector"})
            with opener.open(request, timeout=180) as response:
                data = response.read(MAX_BYTES + 1)
            if len(data) > MAX_BYTES:
                raise ValueError("Listing response exceeds size limit")
            return data
        except urllib.error.HTTPError as error:
            retry_after = error.headers.get("Retry-After")
            if (error.code not in (408, 429, 500, 502, 503, 504) or attempt == 2
                    or (retry_after is not None and
                    (not retry_after.isdigit() or int(retry_after) > 3600))):
                raise
            delay = max(5 * (2 ** attempt), int(retry_after) if retry_after is not None else 0)
        except urllib.error.URLError as error:
            if not is_transient_url_error(error) or attempt == 2:
                raise
            print(f"Listing connection error: {error.reason}", flush=True)
            delay = 5 * (2 ** attempt)
        except (ConnectionError, TimeoutError, socket.timeout, http.client.IncompleteRead):
            if attempt == 2:
                raise
            delay = 5 * (2 ** attempt)
        print(f"Transient listing failure for {label}; retrying with a fresh session in {delay}s.", flush=True)
        time.sleep(delay)
    raise RuntimeError("Listing retries unexpectedly exhausted")


def acquire_with_recovery(prefix, limit, city="", kind="broker"):
    label = prefix + "*" if prefix else "city " + city
    for recovery in range(7):
        minimum_delay = 0
        try:
            return acquire(prefix, limit, city) if kind == "broker" else acquire(prefix, limit, city, kind)
        except urllib.error.HTTPError as error:
            retry_after = error.headers.get("Retry-After")
            if (error.code not in (408, 429, 500, 502, 503, 504)
                    or (retry_after is not None and
                        (not retry_after.isdigit() or int(retry_after) > 3600))
                    or recovery == 6):
                raise
            minimum_delay = int(retry_after) if retry_after is not None else 0
        except urllib.error.URLError as error:
            if not is_transient_url_error(error) or recovery == 6:
                raise
            print(f"Listing connection recovery after: {error.reason}", flush=True)
        except (ConnectionError, TimeoutError, socket.timeout, http.client.IncompleteRead):
            if recovery == 6:
                raise
        delay = max(minimum_delay, min(30 * (2 ** recovery), 60))
        print(f"Listing recovery for {label}; retrying with a fresh session in {delay}s.", flush=True)
        time.sleep(delay)
    raise RuntimeError("Listing recovery unexpectedly exhausted")


def validate_partition(data, prefix, limit, kind="broker"):
    records = validate_response(decode_source_response(data)[0], allow_empty=True, kind=kind)
    if (limit and len(records) > limit) or any(not record["name"].upper().startswith(prefix) for record in records):
        raise ValueError("Source result exceeds the limit or does not match the requested prefix")
    return records


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prefix", help="ASCII surname prefix, e.g. Z or ABB")
    parser.add_argument("response", type=Path, help="New raw response file path")
    parser.add_argument("--limit", type=int, default=2000, help="1-2000 rows; 0 requests no explicit limit")
    args = parser.parse_args()
    if not re.fullmatch(r"[A-Z]{1,6}", args.prefix) or not 0 <= args.limit <= 2000:
        raise ValueError("Prefix must contain 1-6 uppercase ASCII letters and limit must be 0-2000")
    manifest_path = args.response.with_name(args.response.name + ".json")
    if args.response.exists() or manifest_path.exists():
        raise FileExistsError("Output evidence or manifest already exists")
    data = acquire_with_recovery(args.prefix, args.limit)
    captured = datetime.now(timezone.utc).isoformat()
    with args.response.open("xb") as output:
        output.write(data)
    records = validate_partition(data, args.prefix, args.limit)
    manifest = {
        "sourceUrl": URL, "query": {"name": args.prefix + "*", "limit": args.limit},
        "capturedAtUtc": captured, "responseSha256": hashlib.sha256(data).hexdigest(),
        "responseEncoding": decode_source_response(data)[1],
        "displayedRows": len(records), "possiblyTruncated": len(records) == args.limit if args.limit else None,
        "coverage": "Prefix query only; global coverage and source limits remain unverified.",
    }
    with manifest_path.open("x", encoding="utf-8") as output:
        json.dump(manifest, output, indent=2)
        output.write("\n")
    print(f"Saved {len(records)} identities; possibly truncated: {manifest['possiblyTruncated']}.")


if __name__ == "__main__":
    main()
