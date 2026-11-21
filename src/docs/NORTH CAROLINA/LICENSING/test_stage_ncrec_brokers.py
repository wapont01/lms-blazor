import csv
import json
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import patch

from collect_ncrec_broker_details import parse_detail, response_evidence
from stage_ncrec_brokers import stage
from test_collect_ncrec_broker_details import detail


def saved(root, record):
    root.mkdir(parents=True, exist_ok=True)
    content = detail(record["licenseNumber"], record["name"]).replace(
        b"</div>", b'<span class="BLD">BIC Eligible:</span>No<br /></div>')
    data = dict(response_evidence(content), licenseNumber=record["licenseNumber"],
                fields=parse_detail(content, record))
    (root / (record["licenseNumber"] + ".json")).write_text(json.dumps(data), encoding="utf-8")


class StageTests(unittest.TestCase):
    @patch("stage_ncrec_brokers.load_listings")
    @patch("stage_ncrec_brokers.reconcile")
    def test_stages_valid_details_and_holds_missing_and_absent(self, compare, load):
        old = {number: {"licenseNumber": number, "name": name, "prefix": prefix}
               for number, name, prefix in [("1", "ABLE", "A"), ("2", "BEFORE", "B"),
                                             ("3", "MISSING", "M"), ("5", "ZED", "Z")]}
        new = {number: {"licenseNumber": number, "name": name, "prefix": prefix}
               for number, name, prefix in [("1", "ABLE", "A"), ("2", "AFTER", "A"),
                                             ("4", "NEW", "N"), ("5", "ZED", "Z")]}
        comparison = {"missingForReview": [old["3"]]}
        compare.return_value = comparison
        times = {"A": datetime(2026, 11, 19, tzinfo=timezone.utc)}
        load.side_effect = [(old, times, {}), (new, times, {})]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            details, z, changes, output = root / "details", root / "z", root / "changes", root / "staging"
            changes.mkdir()
            (changes / "listing-reconciliation.json").write_text(json.dumps(comparison), encoding="utf-8")
            saved(details / "A", old["1"])
            saved(z, old["5"])
            saved(changes / "details-by-prefix" / "A", new["2"])
            stage(root / "old", details, z, root / "current", changes, output)
            capture = output / "north-carolina" / "2026-11-19"
            with (capture / "prepared" / "staging" / "north-carolina-brokers.csv").open(
                    encoding="utf-8", newline="") as stream:
                rows = list(csv.DictReader(stream))
            self.assertEqual([row["LicenseNumber"] for row in rows], ["1", "2", "5"])
            self.assertEqual(rows[1]["PublishedName"], "AFTER")
            manifest = json.loads((capture / "manifest.json").read_text(encoding="utf-8"))
            self.assertEqual([row["licenseNumber"] for row in manifest["Held"]], ["4", "3"])
            self.assertIn("not a deletion", manifest["Held"][1]["reason"])
            self.assertIn("INCOMPLETE", manifest["Approval"])

    @patch("stage_ncrec_brokers.load_listings")
    @patch("stage_ncrec_brokers.reconcile")
    def test_bad_date_is_held_without_blocking_other_records(self, compare, load):
        record = {"licenseNumber": "1", "name": "ABLE", "prefix": "A"}
        comparison = {"missingForReview": []}
        compare.return_value = comparison
        times = {"A": datetime(2026, 11, 19, tzinfo=timezone.utc)}
        load.side_effect = [({"1": record}, times, {}), ({"1": record}, times, {})]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            changes = root / "changes"
            changes.mkdir()
            (changes / "listing-reconciliation.json").write_text(json.dumps(comparison), encoding="utf-8")
            folder = root / "details" / "A"
            folder.mkdir(parents=True)
            content = detail("1", "ABLE").replace(b"01/02/2020", b"unavailable")
            data = dict(response_evidence(content), licenseNumber="1", fields=parse_detail(content, record))
            (folder / "1.json").write_text(json.dumps(data), encoding="utf-8")
            stage(root / "old", root / "details", root / "z", root / "current", changes, root / "staging")
            manifest = json.loads((root / "staging" / "north-carolina" / "2026-11-19" /
                                   "manifest.json").read_text(encoding="utf-8"))
            self.assertEqual(manifest["Held"][0]["reason"], "Unrecognized published issue date")

    @patch("stage_ncrec_brokers.load_listings")
    @patch("stage_ncrec_brokers.reconcile")
    def test_corrupt_checkpoint_is_not_silently_held(self, compare, load):
        record = {"licenseNumber": "1", "name": "ABLE", "prefix": "A"}
        comparison = {"missingForReview": []}
        compare.return_value = comparison
        times = {"A": datetime(2026, 11, 19, tzinfo=timezone.utc)}
        load.side_effect = [({"1": record}, times, {}), ({"1": record}, times, {})]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            changes = root / "changes"
            changes.mkdir()
            (changes / "listing-reconciliation.json").write_text(json.dumps(comparison), encoding="utf-8")
            saved(root / "details" / "A", record)
            path = root / "details" / "A" / "1.json"
            data = json.loads(path.read_text(encoding="utf-8"))
            data["sha256"] = "0" * 64
            path.write_text(json.dumps(data), encoding="utf-8")
            with self.assertRaises(ValueError):
                stage(root / "old", root / "details", root / "z", root / "current",
                      changes, root / "staging")


if __name__ == "__main__":
    unittest.main()
