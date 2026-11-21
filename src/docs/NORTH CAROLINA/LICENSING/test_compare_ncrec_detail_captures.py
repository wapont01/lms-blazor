import base64
import gzip
import json
import shutil
import string
import tempfile
import unittest
from pathlib import Path

from collect_ncrec_broker_details import digest, parse_detail
from collect_ncrec_listing import URL
from compare_ncrec_detail_captures import compare_all_prefixes, compare_captures
from test_collect_ncrec_broker_details import detail
from test_validate_ncrec_listing import response, row


def capture(root, label, entries, listing_time, detail_time, prefix="L"):
    root = root / label
    root.mkdir()
    listing = root / "listing.response"
    raw = response("".join(row(number, name) for number, name, _ in entries), len(entries)).encode()
    listing.write_bytes(raw)
    listing.with_name(listing.name + ".json").write_text(json.dumps({
        "sourceUrl": URL, "query": {"name": prefix + "*", "limit": 0},
        "capturedAtUtc": listing_time, "responseSha256": digest(raw),
        "responseEncoding": "utf-8", "displayedRows": len(entries), "possiblyTruncated": None,
    }), encoding="utf-8")
    archive = root / "details"
    archive.mkdir()
    (archive / "manifest.json").write_text(json.dumps({
        "listingSha256": digest(raw), "listingCount": len(entries),
        "coverage": "Unverified; detail crawl does not establish statewide completeness.",
    }), encoding="utf-8")
    for number, name, status in entries:
        content = detail(number, name, status)
        saved = {"licenseNumber": number, "fields": parse_detail(content, {"licenseNumber": number, "name": name}),
                 "capturedAtUtc": detail_time, "sha256": digest(content), "byteCount": len(content),
                 "gzipBase64": base64.b64encode(gzip.compress(content, mtime=0)).decode("ascii")}
        (archive / (number + ".json")).write_text(json.dumps(saved), encoding="utf-8")
    return listing, archive


class CompareCaptureTests(unittest.TestCase):
    def test_detects_status_changes_even_with_unchanged_listing_and_holds_missing(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            old = capture(root, "old", [("1", "LEE, A", "ACTIVE"), ("2", "LEE, B", "ACTIVE"),
                                       ("3", "LEE, C", "ACTIVE")],
                          "2026-01-02T00:00:00+00:00", "2026-01-01T00:00:00+00:00")
            new = capture(root, "new", [("1", "LEE, A", "INACTIVE"), ("2", "LEE, B", "ACTIVE"),
                                       ("4", "LEE, D", "ACTIVE")],
                          "2026-01-03T00:00:00+00:00", "2026-01-04T00:00:00+00:00")
            result = compare_captures(*old, *new, "broker")
            self.assertEqual(result["changed"], [{"licenseNumber": "1", "fields": ["Status"]}])
            self.assertEqual(result["new"], ["4"])
            self.assertEqual(result["unchanged"], 1)
            self.assertEqual(result["missingFromCurrentListing"], ["3"])

    def test_incomplete_corrupt_or_stale_current_details_fail(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            old = capture(root, "old", [("1", "LEE, A", "ACTIVE")],
                          "2026-01-01T00:00:00+00:00", "2026-01-02T00:00:00+00:00")
            new = capture(root, "new", [("1", "LEE, A", "ACTIVE")],
                          "2026-01-03T00:00:00+00:00", "2026-01-04T00:00:00+00:00")
            path = new[1] / "1.json"
            original = path.read_text(encoding="utf-8")
            path.unlink()
            with self.assertRaises(FileNotFoundError):
                compare_captures(*old, *new, "broker")
            saved = json.loads(original)
            saved["sha256"] = "0" * 64
            path.write_text(json.dumps(saved), encoding="utf-8")
            with self.assertRaises(ValueError):
                compare_captures(*old, *new, "broker")
            saved["sha256"] = json.loads(original)["sha256"]
            saved["capturedAtUtc"] = "2026-01-02T00:00:00+00:00"
            path.write_text(json.dumps(saved), encoding="utf-8")
            with self.assertRaises(ValueError):
                compare_captures(*old, *new, "broker")

    def test_all_prefixes_detects_moved_names_without_new_or_missing_records(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            old_listings, old_details = root / "old-listings", root / "old-details"
            new_listings, new_details = root / "new-listings", root / "new-details"
            for path in (old_listings, old_details, new_listings, new_details):
                path.mkdir()
            for index, prefix in enumerate(string.ascii_uppercase, 1):
                old_entries = [(str(index), prefix + "PERSON", "ACTIVE")]
                new_entries = [(str(index), prefix + "PERSON", "ACTIVE")]
                if prefix == "L":
                    old_entries.append(("112", "LKEEP", "ACTIVE"))
                    new_entries = [("112", "LKEEP", "ACTIVE")]
                if prefix == "M":
                    new_entries.append(("12", "MMOVED", "ACTIVE"))
                for label, entries, listings, details, listing_time, detail_time in (
                    ("old", old_entries, old_listings, old_details,
                     "2026-01-01T00:00:00+00:00", "2026-01-02T00:00:00+00:00"),
                    ("new", new_entries, new_listings, new_details,
                     "2026-01-03T00:00:00+00:00", "2026-01-04T00:00:00+00:00"),
                ):
                    listing, archive = capture(root, label + prefix, entries, listing_time, detail_time, prefix)
                    shutil.copyfile(listing, listings / (prefix + ".response"))
                    shutil.copyfile(listing.with_name(listing.name + ".json"),
                                    listings / (prefix + ".response.json"))
                    archive.rename(details / prefix)
            result = compare_all_prefixes(old_listings, old_details, new_listings, new_details, "broker")
            self.assertEqual(result["changed"], [{"licenseNumber": "12", "fields": ["Name"]}])
            self.assertEqual(result["new"], [])
            self.assertEqual(result["missingFromCurrentListing"], [])
            self.assertEqual(result["unchanged"], 26)
            (new_listings / "B.response").unlink()
            with self.assertRaises(FileNotFoundError):
                compare_all_prefixes(old_listings, old_details, new_listings, new_details, "broker")


if __name__ == "__main__":
    unittest.main()
