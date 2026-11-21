import errno
import runpy
import socket
import string
import tempfile
import unittest
import urllib.error
from pathlib import Path
from unittest.mock import patch

from collect_ncrec_detail_queue import collect_with_recovery, main, queue_lease


class DetailQueueTests(unittest.TestCase):
    @patch("collect_ncrec_detail_queue.collect_details", return_value=0)
    @patch("collect_ncrec_detail_queue.collect_partition")
    def test_queue_checks_listings_and_reuses_prior_z(self, partition, collect):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            listings = root / "listings"
            listings.mkdir()
            for prefix in string.ascii_uppercase:
                (listings / (prefix + ".response")).touch()
                (listings / (prefix + ".response.json")).touch()
            details = root / "details"
            prior_z = root / "old-z"
            main([str(listings), str(details), "--prior-z", str(prior_z)])
            self.assertEqual(partition.call_count, 26)
            self.assertEqual(collect.call_count, 26)
            self.assertEqual(collect.call_args_list[-1].args[0][1], str(prior_z))
            (listings / "B.response").unlink()
            with self.assertRaises(FileNotFoundError):
                main([str(listings), str(details)])
            self.assertIn("Missing listing evidence", (details / "detail-queue.log").read_text(encoding="utf-8"))

    @patch("collect_ncrec_detail_queue.collect_details")
    @patch("collect_ncrec_detail_queue.collect_partition")
    def test_unresolved_records_do_not_stop_later_prefixes_or_report_completion(self, partition, collect):
        collect.side_effect = [1] + [0] * 25
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            listings = root / "listings"
            listings.mkdir()
            for prefix in string.ascii_uppercase:
                (listings / (prefix + ".response")).touch()
                (listings / (prefix + ".response.json")).touch()
            details = root / "details"
            self.assertEqual(main([str(listings), str(details)]), 2)
            self.assertEqual(collect.call_count, 26)
            log = (details / "detail-queue.log").read_text(encoding="utf-8")
            self.assertIn("INCOMPLETE: 1 unresolved", log)
            self.assertNotIn("Detail queue complete;", log)

    def test_queue_lock_is_exclusive_and_released(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "queue.lock"
            with queue_lease(path):
                with self.assertRaises(OSError):
                    with queue_lease(path):
                        pass
            with queue_lease(path):
                pass

    @patch("collect_ncrec_ascii_partitions.collect_partition")
    def test_cli_classifies_only_transient_exits_as_restartable(self, partition):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            listings = root / "listings"
            listings.mkdir()
            (listings / "A.response").touch()
            (listings / "A.response.json").touch()
            errors = [
                (socket.timeout("read timed out"), 75),
                (urllib.error.URLError(socket.timeout("read timed out")), 75),
                (urllib.error.HTTPError("url", 503, "", {}, None), 75),
                (ValueError("schema mismatch"), None),
                (urllib.error.HTTPError("url", 403, "", {}, None), None),
                (urllib.error.HTTPError("url", 429, "", {"Retry-After": "7200"}, None), None),
            ]
            for error, exit_code in errors:
                partition.side_effect = error
                with self.subTest(error=error), patch(
                        "sys.argv", ["queue", str(listings), str(root / "details")]):
                    with self.assertRaises(SystemExit if exit_code else type(error)) as caught:
                        runpy.run_path(str(Path(__file__).with_name("collect_ncrec_detail_queue.py")),
                                       run_name="__main__")
                    if exit_code:
                        self.assertEqual(caught.exception.code, exit_code)

    @patch("collect_ncrec_detail_queue.time.sleep")
    @patch("collect_ncrec_detail_queue.collect_details")
    def test_queue_retries_transient_failures_but_not_permanent_errors(self, collect, sleep):
        collect.side_effect = [TimeoutError(), None]
        collect_with_recovery(["listing", "details"])
        self.assertEqual(collect.call_count, 2)
        sleep.assert_called_once_with(120)
        collect.reset_mock()
        collect.side_effect = urllib.error.HTTPError("https://example.invalid", 403, "", {}, None)
        with self.assertRaises(urllib.error.HTTPError):
            collect_with_recovery(["listing", "details"])
        self.assertEqual(collect.call_count, 1)
        collect.reset_mock()
        sleep.reset_mock()
        collect.side_effect = [socket.timeout("read timed out")] * 5 + [None]
        collect_with_recovery(["listing", "details"])
        self.assertEqual(collect.call_count, 6)
        self.assertEqual([call.args[0] for call in sleep.call_args_list], [120, 240, 480, 900, 900])
        collect.reset_mock()
        sleep.reset_mock()
        collect.side_effect = [
            urllib.error.HTTPError("https://example.invalid", 429, "", {"Retry-After": "120"}, None), None
        ]
        collect_with_recovery(["listing", "details"])
        self.assertEqual(collect.call_count, 2)
        sleep.assert_called_once_with(120)
        collect.reset_mock()
        collect.side_effect = urllib.error.HTTPError("https://example.invalid", 429, "", {"Retry-After": "7200"}, None)
        with self.assertRaises(urllib.error.HTTPError):
            collect_with_recovery(["listing", "details"])
        self.assertEqual(collect.call_count, 1)

    @patch("collect_ncrec_detail_queue.time.sleep")
    @patch("collect_ncrec_detail_queue.collect_details")
    def test_queue_recovers_wrapped_handshake_file_error(self, collect, sleep):
        collect.side_effect = [urllib.error.URLError(FileNotFoundError(errno.ENOENT, "handshake failed")), None]
        collect_with_recovery(["listing", "details"])
        self.assertEqual(collect.call_count, 2)
        sleep.assert_called_once_with(120)


if __name__ == "__main__":
    unittest.main()
