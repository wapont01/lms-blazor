"""Crawl broker or firm details from a validated NCREC listing; never imports or publishes."""

import argparse
import base64
import errno
import gzip
import hashlib
import http.client
import io
import json
import math
import os
import shutil
import socket
import tempfile
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from html.parser import HTMLParser
from pathlib import Path

from validate_ncrec_listing import decode_source_response, validate_response


DETAIL_URL = "https://license.ncrec.gov/ncrec/oecgi3.exe/O4W_WRAPPER?ID=O4W_LIC_SHOW_DETAIL_CMP&LIC_NO="
FIRM_DETAIL_URL = "https://license.ncrec.gov/ncrec/oecgi3.exe/O4W_WRAPPER?ID=O4W_FIRM_SHOW_DETAIL_NEW&CID="
MIN_FREE = 5 * 1024 * 1024 * 1024
MAX_RESPONSE = 2 * 1024 * 1024


class DetailResponseError(ValueError):
    pass


class DetailIdentityMismatch(DetailResponseError):
    pass


class DetailParser(HTMLParser):
    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.depth = 0
        self.container_seen = False
        self.span = None
        self.current = None
        self.values = {}
        self.headings = []

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == "div":
            if attrs.get("id") == "o4wOverallParent":
                if self.container_seen:
                    raise DetailResponseError("Multiple detail containers")
                self.container_seen = True
                self.depth = 1
            elif self.depth:
                self.depth += 1
        if not self.depth:
            return
        if tag == "span" and "BLD" in attrs.get("class", "").split():
            self.span = []
        elif tag == "br" and self.current:
            self.current = None

    def handle_data(self, data):
        if self.span is not None:
            self.span.append(data)
        elif self.current:
            self.values[self.current].append(data)

    def handle_endtag(self, tag):
        if not self.depth:
            return
        if tag == "span" and self.span is not None:
            label = "".join(self.span).strip()
            self.span = None
            if label.endswith(":"):
                label = label[:-1].strip()
                if label in self.values:
                    raise DetailResponseError("Duplicate detail field: " + label)
                self.values[label] = []
                self.current = label
            elif label:
                self.headings.append(" ".join(label.split()))
        elif tag == "div":
            self.depth -= 1


def parse_detail(content, listing_record, kind="broker"):
    if kind not in ("broker", "firm"):
        raise ValueError("Unexpected detail kind")
    parser = DetailParser()
    parser.feed(decode_source_response(content)[0])
    parser.close()
    if not parser.container_seen or parser.depth:
        raise DetailResponseError("Missing or incomplete detail container")
    values = {key: " ".join("".join(parts).split()) for key, parts in parser.values.items()}
    if kind == "firm":
        if (len(parser.headings) != 1 or values.get("License") != listing_record["licenseNumber"]
                or parser.headings[0].casefold() != " ".join(listing_record["name"].split()).casefold()
                or not values.get("Status") or "Qualifying Broker" not in values):
            raise DetailIdentityMismatch("Firm detail identity or status does not match listing")
        values["Name"] = parser.headings[0]
        return values
    for field in ("License", "Name", "Type", "Level", "Status", "Issue Date"):
        if field not in values:
            raise DetailResponseError("Missing detail field: " + field)
    if (values["License"] != listing_record["licenseNumber"]
            or values["Name"].casefold() != " ".join(listing_record["name"].split()).casefold()
            or values["Type"].upper() != "BROKER" or not values["Status"]):
        raise DetailIdentityMismatch("Detail identity or type does not match listing")
    return values


class SourceOnlyRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ValueError("Unexpected redirect from official source: " + newurl)


def is_transient_url_error(error):
    reason = error.reason
    return (isinstance(reason, (ConnectionError, TimeoutError, socket.timeout, socket.gaierror))
            or isinstance(reason, FileNotFoundError) and reason.errno == errno.ENOENT)


def fetch_detail(opener, number, kind="broker"):
    if kind not in ("broker", "firm"):
        raise ValueError("Unexpected detail kind")
    for attempt in range(3):
        try:
            url = DETAIL_URL if kind == "broker" else FIRM_DETAIL_URL
            request = urllib.request.Request(url + number, headers={"User-Agent": "LMS roster evidence collector"})
            with opener.open(request, timeout=60) as response:
                if response.status != 200:
                    raise ValueError("Unexpected HTTP status")
                content = response.read(MAX_RESPONSE + 1)
                if len(content) > MAX_RESPONSE:
                    raise ValueError("Detail response exceeds size limit")
                return content
        except urllib.error.HTTPError as error:
            if error.code not in (408, 429, 500, 502, 503, 504) or attempt == 2:
                raise
            retry_after = error.headers.get("Retry-After")
            if retry_after is not None:
                if not retry_after.isdigit() or int(retry_after) > 3600:
                    raise ValueError("Source requested a long or unparseable Retry-After") from error
                delay = max(5 * (2 ** attempt), int(retry_after))
            else:
                delay = 5 * (2 ** attempt)
        except urllib.error.URLError as error:
            if not is_transient_url_error(error):
                raise
            if attempt == 2:
                raise
            print(f"Detail connection error: {error.reason}", flush=True)
            delay = 5 * (2 ** attempt)
        except (ConnectionError, TimeoutError, socket.timeout, http.client.IncompleteRead):
            if attempt == 2:
                raise
            delay = 5 * (2 ** attempt)
        print(f"Transient detail request failure for {number}; retrying in {delay}s.", flush=True)
        time.sleep(delay)
    raise RuntimeError("Detail retries unexpectedly exhausted")


def fetch_detail_with_recovery(opener, number, kind="broker"):
    for recovery in range(7):
        minimum_delay = 0
        try:
            return fetch_detail(opener, number) if kind == "broker" else fetch_detail(opener, number, kind)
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
            print(f"Detail connection recovery after: {error.reason}", flush=True)
        except (ConnectionError, TimeoutError, socket.timeout, http.client.IncompleteRead):
            if recovery == 6:
                raise
        delay = max(minimum_delay, min(30 * (2 ** recovery), 60))
        print(f"Detail request recovery for {number}; retrying after {delay}s.", flush=True)
        time.sleep(delay)
    raise RuntimeError("Detail recovery unexpectedly exhausted")


def digest(data):
    return hashlib.sha256(data).hexdigest()


def validate_saved(path, record, kind="broker"):
    saved = json.loads(path.read_text(encoding="utf-8"))
    compressed = base64.b64decode(saved["gzipBase64"], validate=True)
    with gzip.GzipFile(fileobj=io.BytesIO(compressed)) as stream:
        content = stream.read(MAX_RESPONSE + 1)
    if len(content) > MAX_RESPONSE:
        raise ValueError("Saved detail evidence exceeds size limit")
    captured = datetime.fromisoformat(saved["capturedAtUtc"])
    if captured.tzinfo is None or captured.utcoffset() is None:
        raise ValueError("Saved detail evidence lacks a timezone")
    if len(content) != saved["byteCount"] or digest(content) != saved["sha256"]:
        raise ValueError("Saved detail evidence hash or length mismatch")
    parsed = parse_detail(content, record, kind)
    if saved["licenseNumber"] != record["licenseNumber"] or saved["fields"] != parsed:
        raise ValueError("Saved detail evidence does not match listing")
    if "responseEncoding" in saved and saved["responseEncoding"] != decode_source_response(content)[1]:
        raise ValueError("Saved detail encoding does not match evidence")


def write_atomic(path, data):
    tmp = None
    try:
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, delete=False) as out:
            tmp = Path(out.name)
            json.dump(data, out, ensure_ascii=False)
            out.flush()
            os.fsync(out.fileno())
        for attempt in range(7):
            try:
                os.replace(tmp, path)
                break
            except OSError as error:
                if getattr(error, "winerror", None) != 1450 or attempt == 6:
                    raise
                delay = min(30 * (2 ** attempt), 900)
                print(f"Windows resource exhaustion saving {path.name}; retaining the temporary checkpoint "
                      f"and retrying the atomic rename in {delay}s (retry {attempt + 1}/6).", flush=True)
                time.sleep(delay)
    finally:
        if tmp is not None and tmp.exists():
            tmp.unlink()


def response_evidence(content):
    return {"capturedAtUtc": datetime.now(timezone.utc).isoformat(),
            "sha256": digest(content), "byteCount": len(content),
            "responseEncoding": decode_source_response(content)[1],
            "gzipBase64": base64.b64encode(gzip.compress(content, mtime=0)).decode("ascii")}


def fetch_validated_detail(opener, record, archive, kind):
    evidence_path = archive / "discrepancies" / (record["licenseNumber"] + ".json")
    for attempt in range(3):
        content = fetch_detail_with_recovery(opener, record["licenseNumber"], kind)
        try:
            fields = parse_detail(content, record, kind)
        except DetailResponseError as error:
            evidence_path.parent.mkdir(exist_ok=True)
            evidence = (json.loads(evidence_path.read_text(encoding="utf-8"))
                        if evidence_path.exists() else {"listingRecord": record, "attempts": []})
            evidence.pop("resolvedAtUtc", None)
            evidence["attempts"].append(dict(response_evidence(content), error=str(error)))
            write_atomic(evidence_path, evidence)
            print(f"Detail discrepancy for {record['licenseNumber']}; rejected response retained at "
                  f"{evidence_path}.", flush=True)
            if attempt == 2:
                print(f"UNRESOLVED {record['licenseNumber']}; continuing other records; capture incomplete.",
                      flush=True)
                return None
            delay = (5 if isinstance(error, DetailIdentityMismatch) else 30) * (2 ** attempt)
            print(f"Rechecking discrepancy with a fresh connection in {delay}s.", flush=True)
            time.sleep(delay)
            opener = urllib.request.build_opener(SourceOnlyRedirect())
            continue
        if evidence_path.exists():
            evidence = json.loads(evidence_path.read_text(encoding="utf-8"))
            evidence["resolvedAtUtc"] = datetime.now(timezone.utc).isoformat()
            write_atomic(evidence_path, evidence)
        return dict(response_evidence(content), licenseNumber=record["licenseNumber"], fields=fields)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("listing", type=Path, help="Saved UTF-8 official search response")
    parser.add_argument("archive", type=Path, help="Detail evidence directory")
    parser.add_argument("--max-details", type=int, default=0, help="Maximum new details; zero means all")
    parser.add_argument("--delay", type=float, default=1.0, help="Minimum seconds between detail requests")
    parser.add_argument("--kind", choices=("broker", "firm"), default="broker")
    args = parser.parse_args(argv)
    if args.max_details < 0 or not math.isfinite(args.delay) or args.delay < 1:
        raise ValueError("Invalid maximum or delay; minimum delay is one second")
    listing_bytes = args.listing.read_bytes()
    records = validate_response(decode_source_response(listing_bytes)[0], allow_empty=True, kind=args.kind)
    args.archive.mkdir(parents=True, exist_ok=True)
    lock = args.archive / "crawl.lock"
    lock_fd = os.open(str(lock), os.O_CREAT | os.O_EXCL | os.O_WRONLY)
    try:
        try:
            os.write(lock_fd, str(os.getpid()).encode("ascii"))
        finally:
            os.close(lock_fd)
        manifest_path = args.archive / "manifest.json"
        manifest = {"listingSha256": digest(listing_bytes), "listingCount": len(records),
                    "coverage": "Unverified; detail crawl does not establish statewide completeness."}
        if args.kind == "firm":
            manifest["kind"] = "firm"
        if manifest_path.exists():
            if json.loads(manifest_path.read_text(encoding="utf-8")) != manifest:
                raise ValueError("Archive belongs to a different or modified listing")
        else:
            write_atomic(manifest_path, manifest)
        opener = urllib.request.build_opener(SourceOnlyRedirect())
        completed = 0
        added = 0
        unresolved = 0
        consecutive_unresolved = 0
        for record in records:
            path = args.archive / (record["licenseNumber"] + ".json")
            if path.exists():
                validate_saved(path, record, args.kind)
                completed += 1
                continue
            if args.max_details and added >= args.max_details:
                break
            if shutil.disk_usage(args.archive).free < MIN_FREE:
                raise OSError("Less than 5 GiB free; retained checkpoints and stopped")
            saved = fetch_validated_detail(opener, record, args.archive, args.kind)
            if saved is None:
                unresolved += 1
                consecutive_unresolved += 1
                if consecutive_unresolved >= 3:
                    delay = min(120 * (2 ** min(consecutive_unresolved - 3, 3)), 900)
                    print(f"{consecutive_unresolved} consecutive unresolved responses; source may be "
                          f"unavailable or changed. Cooling down for {delay}s; capture incomplete.", flush=True)
                    time.sleep(delay)
                continue
            consecutive_unresolved = 0
            write_atomic(path, saved)
            validate_saved(path, record, args.kind)
            completed += 1
            added += 1
            print(f"Validated {completed}/{len(records)} listing details ({added} newly captured).", flush=True)
            time.sleep(args.delay)
        print(f"Stopped with {completed}/{len(records)} details validated; listing completeness remains unverified.", flush=True)
        if unresolved:
            print(f"INCOMPLETE: {unresolved} unresolved detail discrepancies require review.", flush=True)
        return unresolved
    finally:
        lock.unlink()


if __name__ == "__main__":
    raise SystemExit(2 if main() else 0)
