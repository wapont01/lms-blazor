import base64
import errno
import gzip
import json
import ssl
import socket
import tempfile
import unittest
import urllib.error
from pathlib import Path
from unittest.mock import Mock, patch

from collect_ncrec_broker_details import (
    digest, fetch_detail, fetch_detail_with_recovery, fetch_validated_detail, main, parse_detail, validate_saved,
    write_atomic,
)
from test_validate_ncrec_listing import response


def detail(number="123", name="LEE, A", status="ACTIVE"):
    fields = {
        "License": number, "Issue Date": "01/02/2020", "Name": name,
        "Type": "BROKER", "Level": "PB", "Status": status,
    }
    return ('<div id="o4wOverallParent">' + "".join(
        f'<span class="BLD">{key}: </span>{value}<br />' for key, value in fields.items()
    ) + "</div>").encode()


class DetailTests(unittest.TestCase):
    def setUp(self):
        self.record = {"licenseNumber": "123", "name": "LEE, A"}

    def test_resource_exhausted_rename_reuses_the_same_checkpoint_then_succeeds(self):
        error = OSError("Insufficient system resources")
        error.winerror = 1450
        import os
        replace = os.replace
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "123.json"
            with patch("collect_ncrec_broker_details.os.replace", side_effect=[error, None]) as rename, patch(
                    "collect_ncrec_broker_details.time.sleep") as sleep:
                def retry(source, destination):
                    if rename.call_count == 1:
                        self.assertTrue(source.exists())
                        raise error
                    replace(source, destination)
                rename.side_effect = retry
                write_atomic(path, {"validated": True})
            self.assertEqual(json.loads(path.read_text()), {"validated": True})
            self.assertEqual(rename.call_args_list[0].args, rename.call_args_list[1].args)
            sleep.assert_called_once_with(30)
            self.assertEqual(list(Path(directory).iterdir()), [path])

    def test_rename_recovery_is_bounded_and_other_disk_errors_remain_fatal(self):
        for code, calls in ((1450, 7), (112, 1), (5, 1)):
            with self.subTest(code=code), tempfile.TemporaryDirectory() as directory:
                error = OSError("Storage failure")
                error.winerror = code
                path = Path(directory) / "123.json"
                path.write_text('{"original":true}')
                with patch("collect_ncrec_broker_details.os.replace", side_effect=error) as rename, patch(
                        "collect_ncrec_broker_details.time.sleep") as sleep:
                    with self.assertRaises(OSError):
                        write_atomic(path, {"replacement": True})
                self.assertEqual(rename.call_count, calls)
                self.assertEqual(sleep.call_count, calls - 1)
                self.assertEqual(json.loads(path.read_text()), {"original": True})
                self.assertEqual(list(Path(directory).iterdir()), [path])

    def test_detail_identity_and_status(self):
        self.assertEqual(parse_detail(detail(status="INACTIVE"), self.record)["Status"], "INACTIVE")
        for content in (detail(number="456"), detail(name="LEE, B"), b"<html>challenge</html>"):
            with self.subTest(content=content), self.assertRaises(ValueError):
                parse_detail(content, self.record)

    def test_firm_detail_requires_matching_number_name_and_status(self):
        record = {"licenseNumber": "C123", "name": "EXAMPLE REALTY"}
        content = (b'<div id="o4wOverallParent"><span class="BLD">EXAMPLE REALTY</span><br />'
                   b'<span class="BLD">License:</span>C123<br />'
                   b'<span class="BLD">Status:</span>ACTIVE<br />'
                   b'<span class="BLD">Qualifying Broker:</span>Example<br /></div>')
        self.assertEqual(parse_detail(content, record, "firm")["Status"], "ACTIVE")
        for invalid in (content.replace(b"C123", b"C124"),
                        content.replace(b"EXAMPLE REALTY", b"OTHER REALTY"),
                        content.replace(b"ACTIVE", b"")):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                parse_detail(invalid, record, "firm")

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail_with_recovery")
    def test_firm_detail_capture_resumes_verified_checkpoints(self, fetch, sleep):
        firm = ('<tr><td><a href="O4W_WRAPPER?ID=O4W_FIRM_SHOW_DETAIL_NEW&amp;CID=C123">'
                'C123</a></td><td>EXAMPLE REALTY</td></tr>')
        fetch.return_value = (b'<div id="o4wOverallParent"><span class="BLD">EXAMPLE REALTY</span><br />'
                              b'<span class="BLD">License:</span>C123<br />'
                              b'<span class="BLD">Status:</span>ACTIVE<br />'
                              b'<span class="BLD">Qualifying Broker:</span>Example<br /></div>')
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            listing = root / "firm.response"
            listing.write_text(response(firm, 1), encoding="utf-8")
            archive = root / "details"
            with patch("sys.argv", ["collector", str(listing), str(archive), "--kind", "firm"]):
                main()
                main()
            self.assertEqual(fetch.call_count, 1)
            validate_saved(archive / "C123.json", {"licenseNumber": "C123", "name": "EXAMPLE REALTY"}, "firm")

    def test_saved_evidence_must_match_hash_and_listing(self):
        content = detail()
        saved = {"licenseNumber": "123", "fields": parse_detail(content, self.record),
                 "capturedAtUtc": "2026-11-15T17:00:00+00:00",
                 "byteCount": len(content), "sha256": digest(content),
                 "gzipBase64": base64.b64encode(gzip.compress(content, mtime=0)).decode()}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "123.json"
            path.write_text(json.dumps(saved), encoding="utf-8")
            validate_saved(path, self.record)
            saved["sha256"] = "0" * 64
            path.write_text(json.dumps(saved), encoding="utf-8")
            with self.assertRaises(ValueError):
                validate_saved(path, self.record)

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail_with_recovery")
    def test_mismatch_retries_with_fresh_connection_and_preserves_rejected_response(self, fetch, sleep):
        wrong = detail(name="OTHER, PERSON")
        fetch.side_effect = [wrong, detail()]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            opener = Mock()
            saved = fetch_validated_detail(opener, self.record, root, "broker")
            self.assertEqual(saved["fields"]["Name"], self.record["name"])
            self.assertIsNot(fetch.call_args_list[1].args[0], opener)
            evidence = json.loads((root / "discrepancies" / "123.json").read_text(encoding="utf-8"))
            rejected = evidence["attempts"][0]
            self.assertEqual(gzip.decompress(base64.b64decode(rejected["gzipBase64"])), wrong)
            self.assertEqual(rejected["sha256"], digest(wrong))
            self.assertIn("resolvedAtUtc", evidence)
            sleep.assert_called_once_with(5)

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail_with_recovery")
    def test_persistent_mismatch_is_not_saved_as_valid_and_resume_revisits_it(self, fetch, sleep):
        rows = ('<tr><td><a href="O4W_WRAPPER?ID=O4W_LIC_SHOW_DETAIL_CMP&amp;LIC_NO=123">'
                '123</a></td><td>LEE, A</td></tr>'
                '<tr><td><a href="O4W_WRAPPER?ID=O4W_LIC_SHOW_DETAIL_CMP&amp;LIC_NO=456">'
                '456</a></td><td>LEE, B</td></tr>')
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            listing = root / "listing.response"
            listing.write_text(response(rows, 2), encoding="utf-8")
            archive = root / "details"
            fetch.side_effect = [detail(name="OTHER, PERSON")] * 3 + [detail(number="456", name="LEE, B")]
            self.assertEqual(main([str(listing), str(archive)]), 1)
            self.assertFalse((archive / "123.json").exists())
            validate_saved(archive / "456.json", {"licenseNumber": "456", "name": "LEE, B"})
            evidence_path = archive / "discrepancies" / "123.json"
            self.assertEqual(len(json.loads(evidence_path.read_text(encoding="utf-8"))["attempts"]), 3)
            fetch.reset_mock()
            fetch.side_effect = [detail()]
            self.assertEqual(main([str(listing), str(archive)]), 0)
            fetch.assert_called_once()
            validate_saved(archive / "123.json", self.record)
            self.assertIn("resolvedAtUtc", json.loads(evidence_path.read_text(encoding="utf-8")))

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail_with_recovery")
    def test_invalid_page_recovers_without_weakening_validation(self, fetch, sleep):
        wrong = b"<html>temporarily unavailable</html>"
        fetch.side_effect = [wrong, detail()]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            saved = fetch_validated_detail(Mock(), self.record, root, "broker")
            self.assertEqual(saved["fields"]["License"], "123")
            evidence = json.loads((root / "discrepancies" / "123.json").read_text(encoding="utf-8"))
            self.assertIn("resolvedAtUtc", evidence)
            self.assertEqual(evidence["attempts"][0]["sha256"], digest(wrong))
        self.assertEqual(fetch.call_count, 2)
        sleep.assert_called_once_with(30)

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail_with_recovery")
    def test_persistent_malformed_pages_are_preserved_for_review(self, fetch, sleep):
        invalid_pages = [
            b"<html>temporarily unavailable</html>",
            detail()[:-6],
            detail().replace(b'<span class="BLD">Status: </span>ACTIVE<br />', b""),
            detail().replace(b"</div>", b'<span class="BLD">License: </span>123<br /></div>'),
        ]
        for content in invalid_pages:
            with self.subTest(content=content), tempfile.TemporaryDirectory() as directory:
                fetch.reset_mock()
                sleep.reset_mock()
                fetch.side_effect = None
                fetch.return_value = content
                root = Path(directory)
                self.assertIsNone(fetch_validated_detail(Mock(), self.record, root, "broker"))
                evidence = json.loads((root / "discrepancies" / "123.json").read_text(encoding="utf-8"))
                self.assertEqual(len(evidence["attempts"]), 3)
                self.assertNotIn("resolvedAtUtc", evidence)
                for attempt in evidence["attempts"]:
                    self.assertEqual(gzip.decompress(base64.b64decode(attempt["gzipBase64"])), content)
                self.assertFalse((root / "123.json").exists())
                self.assertEqual([call.args[0] for call in sleep.call_args_list], [30, 60])

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail_with_recovery")
    def test_fetch_configuration_and_local_storage_errors_still_stop(self, fetch, sleep):
        for error in (ValueError("unexpected redirect"), OSError("disk failure")):
            fetch.side_effect = error
            with tempfile.TemporaryDirectory() as directory, self.assertRaises(type(error)):
                fetch_validated_detail(Mock(), self.record, Path(directory), "broker")
        sleep.assert_not_called()

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail_with_recovery")
    def test_source_wide_invalid_pages_cool_down_then_resume_valid_records(self, fetch, sleep):
        rows = "".join(
            f'<tr><td><a href="O4W_WRAPPER?ID=O4W_LIC_SHOW_DETAIL_CMP&amp;LIC_NO={number}">'
            f'{number}</a></td><td>LEE, A</td></tr>' for number in range(1, 6))
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            listing = root / "listing.response"
            listing.write_text(response(rows, 5), encoding="utf-8")
            archive = root / "details"
            fetch.side_effect = [b"<html>unavailable</html>"] * 12 + [detail(number="5")]
            self.assertEqual(main([str(listing), str(archive)]), 4)
            validate_saved(archive / "5.json", {"licenseNumber": "5", "name": "LEE, A"})
            self.assertEqual([call.args[0] for call in sleep.call_args_list],
                             [30, 60, 30, 60, 30, 60, 120, 30, 60, 240, 1.0])

    @patch("collect_ncrec_broker_details.time.sleep")
    def test_transient_errors_retry_but_extreme_retry_after_stops(self, sleep):
        response = Mock()
        response.status = 200
        response.read.return_value = b"response"
        response.__enter__ = Mock(return_value=response)
        response.__exit__ = Mock(return_value=False)
        opener = Mock()
        opener.open.side_effect = [TimeoutError(), response]
        self.assertEqual(fetch_detail(opener, "123"), b"response")
        sleep.assert_called_once_with(5)
        opener.open.side_effect = urllib.error.HTTPError("https://example.invalid", 429, "", {"Retry-After": "7200"}, None)
        with self.assertRaises(ValueError):
            fetch_detail(opener, "123")

    @patch("collect_ncrec_broker_details.time.sleep")
    def test_socket_read_timeout_is_retried(self, sleep):
        response = Mock()
        response.status = 200
        response.read.side_effect = [socket.timeout("read timed out"), b"response"]
        response.__enter__ = Mock(return_value=response)
        response.__exit__ = Mock(return_value=False)
        opener = Mock()
        opener.open.return_value = response
        self.assertEqual(fetch_detail(opener, "123"), b"response")
        self.assertEqual(opener.open.call_count, 2)
        sleep.assert_called_once_with(5)

    @patch("collect_ncrec_broker_details.time.sleep")
    def test_wrapped_handshake_file_error_retries_but_certificate_failure_does_not(self, sleep):
        response = Mock()
        response.status = 200
        response.read.return_value = b"response"
        response.__enter__ = Mock(return_value=response)
        response.__exit__ = Mock(return_value=False)
        opener = Mock()
        error = urllib.error.URLError(FileNotFoundError(errno.ENOENT, "No such file or directory"))
        opener.open.side_effect = [error, response]
        self.assertEqual(fetch_detail(opener, "123"), b"response")
        sleep.assert_called_once_with(5)
        opener.open.reset_mock()
        sleep.reset_mock()
        opener.open.side_effect = urllib.error.URLError(ssl.SSLCertVerificationError("invalid certificate"))
        with self.assertRaises(urllib.error.URLError):
            fetch_detail(opener, "123")
        self.assertEqual(opener.open.call_count, 1)
        sleep.assert_not_called()
        opener.open.side_effect = FileNotFoundError(errno.ENOENT, "local missing file")
        with self.assertRaises(FileNotFoundError):
            fetch_detail(opener, "123")

    @patch("collect_ncrec_broker_details.time.sleep")
    def test_wrapped_socket_timeout_is_transient(self, sleep):
        response = Mock()
        response.status = 200
        response.read.return_value = b"response"
        response.__enter__ = Mock(return_value=response)
        response.__exit__ = Mock(return_value=False)
        opener = Mock()
        opener.open.side_effect = [urllib.error.URLError(socket.timeout("read timed out")), response]
        self.assertEqual(fetch_detail(opener, "123"), b"response")
        sleep.assert_called_once_with(5)

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail")
    def test_wrapped_handshake_file_error_has_bounded_outer_recovery(self, fetch, sleep):
        fetch.side_effect = urllib.error.URLError(FileNotFoundError(errno.ENOENT, "handshake failed"))
        with self.assertRaises(urllib.error.URLError):
            fetch_detail_with_recovery(Mock(), "123")
        self.assertEqual(fetch.call_count, 7)
        self.assertEqual([call.args[0] for call in sleep.call_args_list], [30, 60, 60, 60, 60, 60])

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail")
    def test_exhausted_transient_request_recovers_but_permanent_error_stops(self, fetch, sleep):
        fetch.side_effect = [TimeoutError(), b"response"]
        self.assertEqual(fetch_detail_with_recovery(Mock(), "123"), b"response")
        sleep.assert_called_once_with(30)
        fetch.side_effect = urllib.error.HTTPError("https://example.invalid", 403, "", {}, None)
        with self.assertRaises(urllib.error.HTTPError):
            fetch_detail_with_recovery(Mock(), "123")

    @patch("collect_ncrec_broker_details.time.sleep")
    @patch("collect_ncrec_broker_details.fetch_detail", side_effect=TimeoutError())
    def test_recovery_is_bounded(self, fetch, sleep):
        with self.assertRaises(TimeoutError):
            fetch_detail_with_recovery(Mock(), "123")
        self.assertEqual(fetch.call_count, 7)
        self.assertEqual([call.args[0] for call in sleep.call_args_list], [30, 60, 60, 60, 60, 60])


if __name__ == "__main__":
    unittest.main()
