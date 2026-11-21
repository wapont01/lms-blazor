"""Capture Mississippi active license search pages and full detail evidence.

This is an acquisition tool, not an importer. Resume reopens the official search
and rechecks retained evidence; partial captures are not complete rosters.
Compact JSON retains HTML without hidden session inputs, not original responses.
"""

import argparse
import gzip
import hashlib
import http.cookiejar
import http.client
import json
import re
import shutil
import socket
import ssl
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from datetime import datetime, timedelta, timezone
from email.utils import parsedate_to_datetime
from html.parser import HTMLParser
from pathlib import Path

URL = "https://www.mrec2.webapps.ms.gov/publicview/mrecPublicBrokerSearch.aspx?Div=MREC"
HEADERS = ["View Details", "Name", "License Number", "Type", "Status", "Resident Type", "City", "State", "County"]
BUSINESS_HEADERS = ["View Details", "Name", "License Number", "Status", "Address"]
MAX_RESPONSE = 15 * 1024 * 1024
MIN_FREE = 5 * 1024 * 1024 * 1024


def source_url(kind):
    if kind in ("S", "B"):
        return URL
    if kind == "C":
        return "https://www.mrec2.webapps.ms.gov/publicview/mrecPublicCompanySearch.aspx"
    if kind == "BR":
        return "https://www.mrec2.webapps.ms.gov/publicview/mrecPublicBranchSearch.aspx"
    raise ValueError("Unsupported Mississippi license type.")


def scope_for(kind):
    source_url(kind)
    return {"licenseType": kind, "status": "ACTIVE", "residentType": "",
            "state": "", "city": "", "county": ""}


class RejectedDetail(ValueError):
    """A record-level response rejected after the listing was validated."""


def parse_detail_response(content):
    if any(marker in content.lower() for marker in
           (b"<title>access denied", b"<title>just a moment", b"human verification", b"access challenge")):
        raise ValueError("Source requires intervention; not a record-level gap.")
    try:
        return parse(content)
    except UnicodeDecodeError as error:
        raise RejectedDetail("Detail response has invalid text encoding.") from error


def matching_lookup(kind, fields, lookup):
    headers = HEADERS if kind in ("S", "B") else BUSINESS_HEADERS
    if (lookup.headers != headers or not lookup.rows or len(lookup.rows) > 50
            or any(len(row) != len(headers) for row, _ in lookup.rows)
            or (lookup.notice is not None and lookup.notice != (len(lookup.rows), 1, 1))):
        raise ValueError("License-number result is incomplete or has an unexpected schema.")
    matches = [(row, target) for row, target in lookup.rows if row[2].strip().upper() == fields[2].strip().upper()]
    if len(matches) != 1 or matches[0][0][1:] != fields[1:] or not matches[0][1]:
        raise ValueError("Exact-license result disagrees with statewide row; no detail accepted.")
    return matches[0]


def exact_detail(opener, search_form, kind, fields, url):
    number = fields[2].strip().upper()
    numeric = number.removeprefix(kind + "-")
    if not numeric.isascii() or not numeric.isdigit():
        raise ValueError("Source license cannot be searched as an exact numeric identity.")
    form = dict(search_form)
    form.update({"ctl00$Main$txtLicenseNumber": numeric, "ctl00$Main$txtName": ""})
    lookup_content = fetch(opener, form, url=url)
    lookup = parse_detail_response(lookup_content)
    try:
        _, target = matching_lookup(kind, fields, lookup)
    except ValueError as error:
        raise RejectedDetail(str(error)) from error
    post = dict(lookup.hidden)
    post.update(lookup.selected)
    post.update({"__EVENTTARGET": target, "__EVENTARGUMENT": ""})
    detail_content = fetch(opener, post, url=url)
    if len(lookup_content) + len(detail_content) > 1024 * 1024:
        raise ValueError("Exact-license response exceeded its 1 MiB efficiency budget.")
    parsed = parse_detail_response(detail_content)
    try:
        detail_fields(kind, fields, parsed)
    except ValueError as error:
        raise RejectedDetail(str(error)) from error
    return lookup_content, detail_content, numeric


def detail_fields(kind, fields, detail):
    individual = kind in ("S", "B")
    if len(fields) != (9 if individual else 5):
        raise ValueError("Source row schema changed.")
    status = fields[4] if individual else fields[3]
    prefix = ("ctl00_Main_lblIndvLicense" if individual else
              "ctl00_Main_lblRealEstateCompanyLicense" if kind == "C" else
              "ctl00_Main_lblRealEstateBranchLicense")
    required = ["Number", "Status", "EffDate", "ExpDate", "OrgIssueDate"]
    if individual:
        required.append("Type")
    if any(prefix + key not in detail.values for key in required):
        raise ValueError("Source detail schema changed or a challenge appeared.")
    identity = fields[2].strip().upper()
    number = detail.values[prefix + "Number"].strip().upper()
    if not identity or (number != identity and number != kind + "-" + identity):
        raise ValueError("Source detail license does not match search row.")
    if status.lower() != "active" or detail.values[prefix + "Status"].lower() != "active":
        raise ValueError("Source detail status changed during capture.")
    if individual:
        expected_type = "Real Estate Salesperson" if kind == "S" else "Real Estate Broker"
        if (fields[3].casefold() != expected_type.casefold()
                or detail.values[prefix + "Type"].casefold() != fields[3].casefold()):
            raise ValueError("Source detail type changed during capture.")
    return {"license": identity, "type": fields[3] if individual else kind, "status": status,
            "effective": detail.values[prefix + "EffDate"],
            "expiration": detail.values[prefix + "ExpDate"],
            "originalIssue": detail.values[prefix + "OrgIssueDate"]}


class FormParser(HTMLParser):
    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.hidden = {}
        self.selected = {}
        self.select = None
        self.table_depth = 0
        self.in_row = False
        self.cell = None
        self.cell_parts = []
        self.headers = []
        self.rows = []
        self.row = []
        self.target = None
        self.notice = None
        self.span_id = None
        self.span_parts = []
        self.values = {}

    def handle_starttag(self, tag, attrs):
        attr = dict(attrs)
        if tag == "input" and attr.get("type") == "hidden" and attr.get("name"):
            self.hidden[attr["name"]] = attr.get("value", "")
        elif tag == "select":
            self.select = attr.get("name")
        elif tag == "option" and self.select and "selected" in attr:
            self.selected[self.select] = attr.get("value", "")
        elif tag == "table" and (self.table_depth or "gvLicensees" in attr.get("id", "")):
            self.table_depth += 1
        elif self.table_depth and tag == "tr":
            self.in_row = True
            self.row = []
            self.target = None
        elif self.table_depth and self.in_row and tag in ("td", "th"):
            self.cell = tag
            self.cell_parts = []
        elif self.table_depth and tag == "a":
            match = re.fullmatch(r"javascript:__doPostBack\('([^']+\$lnkBtnDetails)',''\)", attr.get("href", ""))
            if match:
                self.target = match.group(1)
        if tag == "span" and attr.get("id", "").startswith("ctl00_Main_lbl"):
            self.span_id = attr["id"]
            self.span_parts = []

    def handle_endtag(self, tag):
        if self.table_depth and tag == "table":
            self.table_depth -= 1
        elif self.table_depth and self.in_row and tag in ("td", "th") and self.cell:
            value = " ".join("".join(self.cell_parts).split())
            if self.cell == "th":
                self.headers.append(value)
            else:
                self.row.append(value)
            self.cell = None
        elif self.table_depth and tag == "tr":
            if self.row:
                self.rows.append((self.row, self.target))
            self.in_row = False
        if tag == "select":
            self.select = None
        if tag == "span" and self.span_id:
            self.values[self.span_id] = " ".join("".join(self.span_parts).split())
            self.span_id = None

    def handle_data(self, data):
        if self.cell:
            self.cell_parts.append(data)
        if self.span_id:
            self.span_parts.append(data)
        match = re.search(r"(\d+) records found\s*-\s*Page\s+(\d+)\s+of\s+(\d+)", data)
        if match:
            self.notice = tuple(map(int, match.groups()))


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise urllib.error.HTTPError(req.full_url, code, "Unexpected redirect", headers, fp)


def transient_failure(error):
    if isinstance(error, urllib.error.HTTPError):
        return error.code in (408, 429, 500, 502, 503, 504)
    cause = error.reason if isinstance(error, urllib.error.URLError) else error
    return not isinstance(cause, ssl.SSLError) and isinstance(
        cause, (socket.gaierror, TimeoutError, socket.timeout, ConnectionError, http.client.IncompleteRead))


def retry_after_seconds(error):
    value = error.headers.get("Retry-After") if isinstance(error, urllib.error.HTTPError) else None
    if not value:
        return 0
    try:
        wait = int(value) if value.isdigit() else (
            parsedate_to_datetime(value) - datetime.now(timezone.utc)).total_seconds()
    except (ValueError, TypeError, OverflowError) as invalid:
        raise ValueError("Invalid source Retry-After; stopping.") from invalid
    if wait > 3600:
        raise ValueError("Source requests a wait over one hour; stopping.") from error
    return max(0, wait)


def fetch(opener, body=None, url=URL):
    data = urllib.parse.urlencode(body).encode("utf-8") if body is not None else None
    for attempt in range(1, 4):
        try:
            request = urllib.request.Request(url, data=data, headers={"Accept": "text/html"})
            with opener.open(request, timeout=60) as response:
                if response.url != url or response.headers.get_content_type() != "text/html":
                    raise ValueError("Unexpected source response or access challenge.")
                content = response.read(MAX_RESPONSE + 1)
            if len(content) > MAX_RESPONSE:
                raise ValueError("Source response exceeds 15 MiB.")
            return content
        except urllib.error.HTTPError as error:
            if not transient_failure(error) or attempt == 3:
                raise
            delay = max(3, retry_after_seconds(error))
            print("Transient HTTP {}: retry {}/3 in {} seconds.".format(
                error.code, attempt + 1, delay), flush=True)
        except (urllib.error.URLError, TimeoutError, socket.timeout,
                ConnectionResetError, http.client.IncompleteRead) as error:
            if not transient_failure(error) or attempt == 3:
                raise
            delay = 3
            print("Transient request failure: {}; retry {}/3".format(error, attempt + 1), flush=True)
        time.sleep(delay)
    raise RuntimeError("Request retry budget exhausted.")


def parse(content):
    parser = FormParser()
    parser.feed(content.decode("utf-8", errors="strict"))
    return parser


def archive(root, name, content):
    if shutil.disk_usage(root).free < MIN_FREE:
        raise OSError("Less than 5 GiB free; collection stopped.")
    entry = {"bytes": len(content), "sha256": hashlib.sha256(content).hexdigest(),
             "retrievedAtUtc": datetime.now(timezone.utc).isoformat()}
    return write_compact(root, name, content, entry)


def read_raw(root, entry, filename):
    with gzip.open(root / filename, "rb") as stream:
        content = stream.read(MAX_RESPONSE + 1)
    if len(content) > MAX_RESPONSE or len(content) != entry["bytes"] or hashlib.sha256(content).hexdigest() != entry["sha256"]:
        raise ValueError("Checkpoint evidence hash or byte count is invalid.")
    return content


def write_compact(root, name, content, entry):
    original = parse(content)

    def remove_hidden(match):
        element = parse(match.group(0).encode("utf-8"))
        return "" if element.hidden else match.group(0)

    html = re.sub(r"<input\b[^>]*>", remove_hidden, content.decode("utf-8"), flags=re.IGNORECASE)
    retained = parse(html.encode("utf-8"))
    if (retained.hidden or retained.headers != original.headers or retained.rows != original.rows
            or retained.notice != original.notice or retained.values != original.values
            or retained.selected != original.selected):
        raise ValueError("Removing hidden inputs changed retained source content.")
    data = json.dumps({"format": "html-without-hidden-inputs-v1", "html": html},
                      ensure_ascii=True).encode("utf-8")
    target = root / (name + ".json")
    temporary = root / (name + ".json.tmp")
    if target.exists():
        if target.read_bytes() != data:
            raise ValueError("Existing compact evidence differs; refusing to overwrite.")
    else:
        with temporary.open("wb") as stream:
            stream.write(data)
        temporary.replace(target)
    return dict(entry, file=target.name, evidenceFormat="html-without-hidden-inputs-v1",
                compactBytes=len(data), compactSha256=hashlib.sha256(data).hexdigest())


def read_evidence(root, entry, expected_name, require_fresh=True):
    acquired = datetime.fromisoformat(entry["retrievedAtUtc"])
    now = datetime.now(timezone.utc)
    if (acquired.tzinfo is None or acquired > now + timedelta(minutes=5)
            or (require_fresh and now - acquired > timedelta(hours=24))):
        raise ValueError("Checkpoint evidence is older than 24 hours or has an invalid timestamp.")
    if entry.get("evidenceFormat") is None:
        if entry["file"] != expected_name + ".html.gz":
            raise ValueError("Invalid checkpoint evidence filename.")
        return parse(read_raw(root, entry, entry["file"]))
    if entry["file"] != expected_name + ".json" or entry["evidenceFormat"] != "html-without-hidden-inputs-v1":
        raise ValueError("Invalid compact checkpoint evidence filename or format.")
    with (root / entry["file"]).open("rb") as stream:
        data = stream.read(MAX_RESPONSE + 1)
    if (len(data) > MAX_RESPONSE or len(data) != entry["compactBytes"]
            or hashlib.sha256(data).hexdigest() != entry["compactSha256"]):
        raise ValueError("Compact checkpoint evidence hash or byte count is invalid.")
    document = json.loads(data)
    if document["format"] != entry["evidenceFormat"]:
        raise ValueError("Compact evidence format is inconsistent.")
    result = parse(document["html"].encode("utf-8"))
    if result.hidden:
        raise ValueError("Compact evidence still contains hidden session inputs.")
    return result


def compact_existing(root, kind):
    pages, details, _, _ = load_checkpoint(root, kind)
    compact_pages, compact_details = [], []
    for entries, converted in ((pages, compact_pages), (details, compact_details)):
        for entry in entries:
            name = ("page-{:04d}".format(entry["page"]) if entries is pages
                    else "detail-{:04d}-{:02d}".format(entry["page"], entry["row"]))
            if entry.get("evidenceFormat") is None:
                converted.append(write_compact(root, name, read_raw(root, entry, entry["file"]),
                                               dict(entry, rawFile=entry["file"])))
            else:
                converted.append(entry)
    save_checkpoint(root, kind, compact_pages, compact_details, False)
    load_checkpoint(root, kind)
    reclaimed = 0
    for entries in (compact_pages, compact_details):
        for entry in entries:
            filename = entry.get("rawFile")
            if filename is None:
                continue
            expected = ("page-{:04d}".format(entry["page"]) if entries is compact_pages
                        else "detail-{:04d}-{:02d}".format(entry["page"], entry["row"])) + ".html.gz"
            if filename != expected:
                raise ValueError("Invalid raw evidence cleanup filename.")
            target = root / filename
            if target.is_symlink():
                raise ValueError("Refusing to delete linked evidence.")
            if target.exists():
                read_raw(root, entry, filename)
                reclaimed += target.stat().st_size
                target.unlink()
    print("Verified compact JSON in place: {} details; freed {:.1f} MiB.".format(
        len(details), reclaimed / (1024 * 1024)), flush=True)


def load_checkpoint(root, kind, allow_complete=False):
    manifest = json.loads((root / "manifest.json").read_text(encoding="utf-8"))
    scope = scope_for(kind)
    if manifest["source"] != source_url(kind) or manifest["scope"] != scope or (manifest["complete"] and not allow_complete):
        raise ValueError("Checkpoint scope is incorrect or the capture is already complete.")
    require_fresh = not manifest["complete"]
    pages = manifest["pages"]
    details = manifest["details"]
    if not pages or len(pages) > 200 or len(details) > 10000:
        raise ValueError("Checkpoint has invalid page or detail counts.")
    parsed_pages = {}
    seen = set()
    for index, entry in enumerate(pages, 1):
        source = read_evidence(root, entry, "page-{:04d}".format(index), require_fresh)
        if (entry["page"] != index or source.headers != (HEADERS if kind in ("S", "B") else BUSINESS_HEADERS)
                or source.notice != (entry["total"], index, entry["pageCount"])
                or len(source.rows) != entry["rows"]
                or len(source.rows) != min(50, max(0, entry["total"] - (index - 1) * 50))
                or (entry["total"], entry["pageCount"]) != (pages[0]["total"], pages[0]["pageCount"])):
            raise ValueError("Checkpoint page evidence is inconsistent.")
        parsed_pages[index] = source
    for entry in details:
        page, row = entry["page"], entry["row"]
        if page not in parsed_pages or not 1 <= row <= len(parsed_pages[page].rows):
            raise ValueError("Checkpoint detail points outside its source page.")
        fields, target = parsed_pages[page].rows[row - 1]
        identity = fields[2].strip().upper()
        if entry.get("excluded"):
            if kind != "C" or identity or entry.get("fields") != fields or entry.get("reason") != "Missing license number":
                raise ValueError("Invalid excluded company source evidence.")
            continue
        if not target or identity in seen or identity != entry["license"]:
            raise ValueError("Checkpoint detail identity or source row is inconsistent.")
        seen.add(identity)
        detail = read_evidence(root, entry, "detail-{:04d}-{:02d}".format(page, row), require_fresh)
        if "lookup" in entry:
            lookup = read_evidence(root, entry["lookup"], "lookup-{:04d}-{:02d}".format(page, row), require_fresh)
            matching_lookup(kind, fields, lookup)
            if entry["lookup"]["queryNumber"] != identity.removeprefix(kind + "-"):
                raise ValueError("Exact-license evidence disagrees with statewide row.")
        verified = detail_fields(kind, fields, detail)
        if any(entry[key] != value for key, value in verified.items()):
            raise ValueError("Checkpoint detail response disagrees with its recorded values.")
    positions = [(entry["page"], entry["row"]) for entry in details]
    if positions != sorted(set(positions)):
        raise ValueError("Checkpoint detail positions are out of sequence or duplicated.")
    if manifest["complete"] and (len(pages) != pages[0]["pageCount"] or len(details) != pages[0]["total"]):
        raise ValueError("Completed checkpoint does not contain every source record.")
    return pages, details, parsed_pages, seen


def save_checkpoint(root, kind, pages, details, completed):
    manifest = {"source": source_url(kind), "scope": scope_for(kind),
                "complete": completed, "pages": pages, "details": details,
                "notice": "Lookup capture only. Compact JSON omits hidden session inputs; original response hashes "
                          "are provenance metadata, not independently recheckable after raw deletion. "
                          "No import or publication; incomplete runs are not statewide rosters."}
    temporary = root / "manifest.json.tmp"
    temporary.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    temporary.replace(root / "manifest.json")


def retry_detail(opener, form, kind, fields, url, gap, deadline):
    for attempt in range(1, 4):
        if deadline is not None and time.monotonic() >= deadline:
            raise TimeoutError("Total collection time budget exhausted; checkpoint retained.")
        try:
            return exact_detail(opener, form, kind, fields, url)
        except RejectedDetail as error:
            if attempt < 3:
                delay = attempt
                if deadline is not None and time.monotonic() + delay >= deadline:
                    raise TimeoutError("Total collection time budget exhausted; checkpoint retained.") from error
                print("Detail {} rejected; retrying in {}s.".format(fields[2], delay), flush=True)
                time.sleep(delay)
                continue
            gap.parent.mkdir(exist_ok=True)
            temporary = gap.with_suffix(".tmp")
            temporary.write_text(json.dumps({"License": fields[2], "Reason": str(error), "Attempts": attempt,
                                             "CheckedAtUtc": datetime.now(timezone.utc).isoformat()}), encoding="utf-8")
            temporary.replace(gap)
            print("Unresolved detail {}; continuing collection without it.".format(fields[2]), flush=True)
            return None


def run(root, kind, page_limit, detail_limit, resume=False, deadline=None):
    if resume:
        pages, details, old_pages, unique = load_checkpoint(root, kind)
        if page_limit < len(pages) or detail_limit <= len(details):
            raise ValueError("Resume requires limits beyond the saved checkpoint.")
    else:
        root.mkdir(parents=False, exist_ok=False)
        pages, details, old_pages, unique = [], [], {}, set()
    opener = urllib.request.build_opener(NoRedirect(), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    url = source_url(kind)
    initial = parse(fetch(opener, url=url))
    form = dict(initial.hidden)
    form.update(initial.selected)
    form.update({"ctl00$Main$ddlLicenseStatus": "ACTIVE", "ctl00$Main$ddlState": "",
                 "ctl00$Main$ddlCity": "", "ctl00$Main$ddlCounty": "", "ctl00$Main$btnSearch": "Search"})
    if kind in ("S", "B"):
        form.update({"ctl00$Main$ddlLicenseType": kind, "ctl00$Main$ddlResidentType": ""})
    captured = {(entry["page"], entry["row"]) for entry in details}
    observed = set()
    completed = False
    try:
        content = fetch(opener, form, url=url)
        for page in range(1, page_limit + 1):
            result = parse(content)
            if (not result.notice or result.notice[1] != page
                    or result.headers != (HEADERS if kind in ("S", "B") else BUSINESS_HEADERS)):
                raise ValueError("Search page or expected headers changed; capture is incomplete.")
            total, _, page_count = result.notice
            if pages and (total, page_count) != (pages[0]["total"], pages[0]["pageCount"]):
                raise ValueError("Source result count changed during acquisition.")
            expected = min(50, max(0, total - (page - 1) * 50))
            if len(result.rows) != expected:
                raise ValueError("Source page row count does not match advertised total.")
            if page in old_pages:
                old = old_pages[page]
                if result.rows != old.rows or result.notice != old.notice:
                    raise ValueError("Source results changed since checkpoint; start a fresh capture.")
            else:
                page_evidence = archive(root, "page-{:04d}".format(page), content)
                page_evidence.update({"page": page, "total": total, "pageCount": page_count, "rows": expected})
                pages.append(page_evidence)
                save_checkpoint(root, kind, pages, details, False)
            base = dict(result.hidden)
            base.update(result.selected)
            for index, (fields, target) in enumerate(result.rows):
                if deadline is not None and time.monotonic() >= deadline:
                    raise TimeoutError("Total collection time budget exhausted; checkpoint retained.")
                if len(fields) != (9 if kind in ("S", "B") else 5) or not target:
                    raise ValueError("Invalid source search row.")
                identity = fields[2].strip().upper()
                if identity:
                    if identity in observed:
                        raise ValueError("Repeated source license identity.")
                    observed.add(identity)
                gap = root / "unresolved" / (hashlib.sha256(identity.encode("utf-8")).hexdigest() + ".json")
                if (page, index + 1) in captured:
                    gap.unlink(missing_ok=True)
                    continue
                if len(details) >= detail_limit:
                    break
                if not identity and kind == "C":
                    details.append({"page": page, "row": index + 1, "excluded": True,
                                    "fields": fields, "reason": "Missing license number"})
                    details.sort(key=lambda entry: (entry["page"], entry["row"]))
                    captured.add((page, index + 1))
                    save_checkpoint(root, kind, pages, details, False)
                    print("C page {} row {}: excluded company with missing license number; source retained".format(
                        page, index + 1), flush=True)
                    continue
                if not identity or identity in unique:
                    raise ValueError("Missing or repeated source license identity.")
                fetched = retry_detail(opener, form, kind, fields, url, gap, deadline)
                if fetched is None:
                    continue
                lookup_content, detail_content, numeric = fetched
                detail = parse(detail_content)
                verified = detail_fields(kind, fields, detail)
                lookup_entry = archive(root, "lookup-{:04d}-{:02d}".format(page, index + 1), lookup_content)
                lookup_entry["queryNumber"] = numeric
                entry = archive(root, "detail-{:04d}-{:02d}".format(page, index + 1), detail_content)
                entry["lookup"] = lookup_entry
                entry.update(verified)
                entry.update({"page": page, "row": index + 1})
                details.append(entry)
                details.sort(key=lambda entry: (entry["page"], entry["row"]))
                unique.add(identity)
                captured.add((page, index + 1))
                save_checkpoint(root, kind, pages, details, False)
                gap.unlink(missing_ok=True)
                print("{} page {}/{}: {} verified details".format(kind, page, page_count, len(details)), flush=True)
                time.sleep(0.25)
            if len(details) >= detail_limit or page == page_count:
                completed = page == page_count and len(details) == total
                break
            base.update({"__EVENTTARGET": "ctl00$Main$lnkNextPage", "__EVENTARGUMENT": ""})
            content = fetch(opener, base, url=url)
    finally:
        save_checkpoint(root, kind, pages, details, completed)
        print("Evidence saved: {} (complete={}; details={})".format(root, completed, len(details)), flush=True)


def run_all(root):
    if root.is_symlink() or not root.is_dir():
        raise ValueError("Full collection requires an existing ordinary capture parent directory.")
    lock = root / "full-collection.lock"
    with lock.open("x") as stream:
        import os
        stream.write(str(os.getpid()))
    try:
        deadline = time.monotonic() + 23 * 60 * 60
        incomplete = []
        for kind, directory in (("S", "roster-20261107-page1"), ("B", "brokers"),
                                ("C", "companies"), ("BR", "branches")):
            target = root / directory
            if target.exists():
                manifest = json.loads((target / "manifest.json").read_text(encoding="utf-8"))
                if manifest["complete"]:
                    load_checkpoint(target, kind, allow_complete=True)
                    print("{} already complete and revalidated.".format(kind), flush=True)
                    continue
                resume = True
            else:
                resume = False
            print("Starting full {} collection: {}".format(kind, target), flush=True)
            recovery = 0
            while True:
                try:
                    run(target, kind, 200, 10000, resume=resume, deadline=deadline)
                    break
                except (urllib.error.URLError, TimeoutError, socket.timeout, ConnectionError,
                        http.client.IncompleteRead) as error:
                    if not transient_failure(error):
                        raise
                    if not (target / "manifest.json").exists():
                        raise
                    delay = max(min(120 * (2 ** min(recovery, 3)), 900), retry_after_seconds(error))
                    if time.monotonic() + delay >= deadline:
                        raise
                    print("{} connection failure: {}; reopening from checkpoint in {} seconds "
                         "(scheduled recovery {}; collection incomplete, Ctrl+C cancels).".format(
                             kind, error, delay, recovery + 1), flush=True)
                    time.sleep(delay)
                    recovery += 1
                    resume = True
            pages, details, _, _ = load_checkpoint(target, kind, allow_complete=True)
            manifest = json.loads((target / "manifest.json").read_text(encoding="utf-8"))
            if not manifest["complete"]:
                if len(pages) != pages[0]["pageCount"] or not any((target / "unresolved").glob("*.json")):
                    raise ValueError("{} capture stopped before traversing the full scope.".format(kind))
                incomplete.append(kind)
                print("{} finished with unresolved details; moving to the next scope.".format(kind), flush=True)
                continue
            print("{} COMPLETE: {} pages, {} verified details.".format(kind, len(pages), len(details)), flush=True)
        if incomplete:
            raise ValueError("Campaign finished with unresolved details in {}; no complete roster.".format(
                ", ".join(incomplete)))
        print("ALL FOUR ACTIVE LICENSE SCOPES COMPLETE. No LMS import performed.", flush=True)
    finally:
        lock.unlink()


def package_capture(root, output):
    if output.exists():
        raise FileExistsError("Mississippi package already exists; refusing to overwrite.")
    temporary = output.with_name(output.name + ".tmp")
    keys = ("file", "bytes", "sha256", "retrievedAtUtc", "evidenceFormat", "compactBytes", "compactSha256")
    manifests = []
    for kind, directory in (("S", "roster-20261107-page1"), ("B", "brokers"),
                            ("C", "companies"), ("BR", "branches")):
        target = root / directory
        pages, details, _, _ = load_checkpoint(target, kind, allow_complete=True)
        manifest = json.loads((target / "manifest.json").read_text(encoding="utf-8"))
        if not manifest["complete"]:
            raise ValueError("Cannot package incomplete Mississippi scope " + kind)
        def evidence(entry):
            if entry.get("evidenceFormat") != "html-without-hidden-inputs-v1":
                raise ValueError("Package requires compact JSON; compact legacy raw evidence first.")
            return {key: entry[key] for key in keys}
        normalized_pages = [dict(evidence=evidence(page), **{key: page[key] for key in
                            ("page", "total", "pageCount", "rows")}) for page in pages]
        normalized_details = []
        files = [page["file"] for page in pages]
        for detail in details:
            if detail.get("excluded"):
                continue
            converted = dict(evidence=evidence(detail), **{key: detail[key] for key in
                             ("page", "row", "license", "type", "status", "effective", "expiration", "originalIssue")})
            files.append(detail["file"])
            if "lookup" in detail:
                converted["lookup"] = evidence(detail["lookup"])
                converted["queryNumber"] = detail["lookup"]["queryNumber"]
                files.append(detail["lookup"]["file"])
            normalized_details.append(converted)
        manifests.append((kind, target, files, dict(source=manifest["source"], scope=manifest["scope"],
                          complete=True, pages=normalized_pages, details=normalized_details,
                          excluded=[{key: detail[key] for key in ("page", "row", "fields", "reason")}
                                    for detail in details if detail.get("excluded")])))
    owned = False
    try:
        with temporary.open("xb") as stream:
            owned = True
            with zipfile.ZipFile(stream, "w", compression=zipfile.ZIP_DEFLATED) as archive:
                for kind, target, files, manifest in manifests:
                    archive.writestr(kind + "/manifest.json", json.dumps(manifest))
                    for filename in files:
                        archive.write(target / filename, kind + "/" + filename)
        if temporary.stat().st_size > 512 * 1024 * 1024:
            raise ValueError("Mississippi package exceeds 512 MiB.")
        temporary.rename(output)
    finally:
        if owned and temporary.exists():
            temporary.unlink()
    print("Complete Mississippi import package saved: " + str(output), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="New evidence directory; existing directories are never overwritten.")
    parser.add_argument("--type", choices=("S", "B", "C", "BR"), default="S")
    parser.add_argument("--pages", type=int, default=1)
    parser.add_argument("--details", type=int, default=50)
    parser.add_argument("--resume", action="store_true", help="Revalidate and resume a capture less than 24 hours old.")
    parser.add_argument("--compact-existing", action="store_true",
                        help="Verify existing evidence, save compact JSON in place, then delete matching raw HTML.")
    parser.add_argument("--all", action="store_true",
                        help="Resume salespersons, then collect brokers, companies and branches under this parent.")
    parser.add_argument("--package", type=Path, help="Package all four completed scopes into a new LMS import ZIP.")
    args = parser.parse_args()
    if not 1 <= args.pages <= 200 or not 1 <= args.details <= 10000:
        parser.error("Use 1-200 pages and 1-10000 details.")
    if args.package:
        if args.all or args.resume or args.compact_existing:
            parser.error("Use --package separately after all scopes are complete.")
        package_capture(args.output, args.package)
    elif args.all:
        if args.resume or args.compact_existing:
            parser.error("Use --all separately from --resume and --compact-existing.")
        run_all(args.output)
    elif args.compact_existing:
        if args.resume:
            parser.error("Use --compact-existing separately from --resume.")
        compact_existing(args.output, args.type)
    else:
        run(args.output, args.type, args.pages, args.details, args.resume)


if __name__ == "__main__":
    main()
