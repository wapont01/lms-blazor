import json
import string
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from collect_ncrec_ascii_partitions import collect_partition
from reconcile_ncrec_listings import reconcile
from test_validate_ncrec_listing import response, row


def listings(root, entries, timestamp):
    root.mkdir()
    for prefix in string.ascii_uppercase:
        matches = [(number, name) for number, name in entries if name.startswith(prefix)]
        if matches:
            raw = response("".join(row(number, name) for number, name in matches), len(matches)).encode()
        else:
            fragment = ('<div id="MainPage"><h1><span>Search Licensee Database<br /></span></h1>'
                        'No Records found<br /><br /><br /><br /><a href="O4W_LIC_SEARCH_NEW">'
                        'New Search</a></div>')
            raw = ('$("#MainPage").html($(\'' + fragment.replace("/", "\\/") + '\').html());').encode()
        with patch("collect_ncrec_ascii_partitions.acquire_with_recovery", return_value=raw):
            collect_partition(root, prefix)
        manifest = root / (prefix + ".response.json")
        metadata = json.loads(manifest.read_text(encoding="utf-8"))
        metadata["capturedAtUtc"] = timestamp
        manifest.write_text(json.dumps(metadata), encoding="utf-8")


class ReconcileListingsTests(unittest.TestCase):
    def test_new_changed_moved_and_missing_are_separate(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            old, new = root / "old", root / "new"
            listings(old, [("1", "ABLE"), ("2", "BAKER"), ("3", "CHARLIE")], "2026-01-01T00:00:00+00:00")
            listings(new, [("1", "ZABLE"), ("2", "BAKER"), ("4", "DAVID")], "2026-01-02T00:00:00+00:00")
            result = reconcile(old, new)
            self.assertEqual([x["licenseNumber"] for x in result["new"]], ["4"])
            self.assertEqual(result["changedNames"][0]["current"]["licenseNumber"], "1")
            self.assertEqual([x["licenseNumber"] for x in result["missingForReview"]], ["3"])

    def test_missing_corrupt_or_stale_listing_fails(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            old, new = root / "old", root / "new"
            listings(old, [("1", "ABLE")], "2026-01-01T00:00:00+00:00")
            listings(new, [("1", "ABLE")], "2026-01-02T00:00:00+00:00")
            path = new / "A.response"
            data = path.read_bytes()
            path.unlink()
            with self.assertRaises(FileNotFoundError):
                reconcile(old, new)
            path.write_bytes(data + b"bad")
            with self.assertRaises(ValueError):
                reconcile(old, new)
            path.write_bytes(data)
            manifest = new / "A.response.json"
            metadata = json.loads(manifest.read_text(encoding="utf-8"))
            metadata["capturedAtUtc"] = "2026-01-01T00:00:00+00:00"
            manifest.write_text(json.dumps(metadata), encoding="utf-8")
            with self.assertRaises(ValueError):
                reconcile(old, new)

    def test_duplicate_identity_across_prefixes_fails(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            old, new = root / "old", root / "new"
            listings(old, [("1", "ABLE")], "2026-01-01T00:00:00+00:00")
            listings(new, [("1", "ABLE"), ("1", "BAKER")], "2026-01-02T00:00:00+00:00")
            with self.assertRaisesRegex(ValueError, "Duplicate license"):
                reconcile(old, new)


if __name__ == "__main__":
    unittest.main()
