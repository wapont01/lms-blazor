import json
import tempfile
import unittest
import urllib.error
from pathlib import Path
from unittest.mock import patch

from collect_ncrec_listing_changes import capture_with_recovery, collect_changes


class ListingChangeTests(unittest.TestCase):
    @patch("collect_ncrec_listing_changes.time.sleep")
    @patch("collect_ncrec_listing_changes.validate_saved")
    @patch("collect_ncrec_listing_changes.fetch_validated_detail")
    @patch("collect_ncrec_listing_changes.reconcile")
    def test_records_are_checkpointed_resumed_and_gaps_are_retried(self, reconcile, fetch, validate, sleep):
        first = {"prefix": "A", "licenseNumber": "1", "name": "ABLE"}
        second = {"prefix": "B", "licenseNumber": "2", "name": "BAKER"}
        reconcile.return_value = {"new": [first], "changedNames": [{"current": second}],
                                  "missingForReview": [{"licenseNumber": "3"}]}
        fetch.side_effect = [{"licenseNumber": "1"}, None, {"licenseNumber": "2"}]
        with tempfile.TemporaryDirectory() as directory:
            archive = Path(directory)
            self.assertEqual(collect_changes(Path("old"), Path("new"), archive), 1)
            self.assertEqual(collect_changes(Path("old"), Path("new"), archive), 0)
            self.assertEqual([call.args[1]["licenseNumber"] for call in fetch.call_args_list], ["1", "2", "2"])
            self.assertTrue((archive / "details-by-prefix" / "A" / "1.json").exists())
            self.assertTrue((archive / "details-by-prefix" / "B" / "2.json").exists())
            self.assertEqual(json.loads((archive / "listing-reconciliation.json").read_text(encoding="utf-8"))
                             ["missingForReview"], [{"licenseNumber": "3"}])
            reconcile.return_value = {"new": [], "changedNames": []}
            with self.assertRaisesRegex(ValueError, "different listing comparison"):
                collect_changes(Path("old"), Path("new"), archive)

    def test_delay_cannot_overload_source(self):
        with tempfile.TemporaryDirectory() as directory:
            for delay in (0, 4, float("nan")):
                with self.assertRaises(ValueError):
                    collect_changes(Path("old"), Path("new"), Path(directory), delay)

    def test_existing_campaign_cannot_be_used_as_a_new_change_archive(self):
        with tempfile.TemporaryDirectory() as directory:
            archive = Path(directory)
            (archive / "detail-queue.log").touch()
            with self.assertRaisesRegex(ValueError, "must be empty"):
                collect_changes(Path("old"), Path("new"), archive)

    @patch("collect_ncrec_listing_changes.time.sleep")
    @patch("collect_ncrec_listing_changes.fetch_validated_detail")
    def test_transient_detail_failure_recovers_but_access_denial_does_not(self, fetch, sleep):
        record = {"licenseNumber": "1"}
        fetch.side_effect = [TimeoutError("timeout"), {"licenseNumber": "1"}]
        self.assertEqual(capture_with_recovery(None, record, Path(".")), {"licenseNumber": "1"})
        sleep.assert_called_once_with(120)
        fetch.side_effect = urllib.error.HTTPError("https://example.invalid", 403, "", {}, None)
        with self.assertRaises(urllib.error.HTTPError):
            capture_with_recovery(None, record, Path("."))


if __name__ == "__main__":
    unittest.main()
