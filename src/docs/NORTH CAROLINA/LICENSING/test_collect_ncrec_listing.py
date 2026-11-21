import errno
import unittest
import urllib.error
from urllib.parse import parse_qs
from unittest.mock import MagicMock, patch

from collect_ncrec_listing import acquire, acquire_with_recovery, validate_partition
from test_validate_ncrec_listing import response, row


class PartitionTests(unittest.TestCase):
    def test_partition_must_match_requested_prefix_and_limit(self):
        data = response(row("123", "ZANE, A") + row("456", "ZELLER, B"), 2).encode()
        self.assertEqual(len(validate_partition(data, "Z", 2)), 2)
        self.assertEqual(len(validate_partition(data, "Z", 0)), 2)
        with self.assertRaises(ValueError):
            validate_partition(data, "ZA", 2)
        with self.assertRaises(ValueError):
            validate_partition(data, "Z", 1)

    @patch("collect_ncrec_listing.urllib.request.build_opener")
    def test_city_query_does_not_add_name_or_result_limit(self, build_opener):
        form = MagicMock()
        form.__enter__.return_value.read.return_value = b'o4wuniqueID="session"'
        result = MagicMock()
        result.__enter__.return_value.read.return_value = b"response"
        opener = build_opener.return_value
        opener.open.side_effect = [form, result]
        self.assertEqual(acquire("", 0, "Raleigh"), b"response")
        request = opener.open.call_args_list[1].args[0]
        submitted = parse_qs(request.data.decode("ascii"), keep_blank_values=True)
        self.assertEqual(submitted["CITY"], ["Raleigh"])
        self.assertEqual(submitted["Name"], [""])
        self.assertEqual(submitted["NO"], [""])

    @patch("collect_ncrec_listing.time.sleep")
    @patch("collect_ncrec_listing.urllib.request.build_opener")
    def test_listing_retries_wrapped_handshake_file_error(self, build_opener, sleep):
        form = MagicMock()
        form.__enter__.return_value.read.return_value = b'o4wuniqueID="session"'
        result = MagicMock()
        result.__enter__.return_value.read.return_value = b"response"
        opener = build_opener.return_value
        opener.open.side_effect = [
            urllib.error.URLError(FileNotFoundError(errno.ENOENT, "handshake failed")), form, result
        ]
        self.assertEqual(acquire("A", 0), b"response")
        self.assertEqual(build_opener.call_count, 2)
        sleep.assert_called_once_with(5)

    @patch("collect_ncrec_listing.urllib.request.build_opener")
    def test_firm_query_uses_firm_form_and_dispatch(self, build_opener):
        form = MagicMock()
        form.__enter__.return_value.read.return_value = b'o4wuniqueID="session"'
        result = MagicMock()
        result.__enter__.return_value.read.return_value = b"response"
        opener = build_opener.return_value
        opener.open.side_effect = [form, result]
        self.assertEqual(acquire("Z", 2, kind="firm"), b"response")
        request = opener.open.call_args_list[1].args[0]
        submitted = parse_qs(request.data.decode("ascii"), keep_blank_values=True)
        self.assertTrue(request.full_url.endswith("O4W_FIRM_SEARCH_NEW"))
        self.assertEqual(submitted["O4WDispatch"], ["O4W_FIRM_SEARCH_NEW"])
        self.assertEqual(submitted["Name"], ["Z*"])
        self.assertEqual(submitted["FIRM_NO"], [""])
        self.assertNotIn("LIC_NO", submitted)

    @patch("collect_ncrec_listing.time.sleep")
    @patch("collect_ncrec_listing.acquire")
    def test_listing_recovery_is_bounded_and_permanent_errors_stop(self, acquire, sleep):
        acquire.side_effect = TimeoutError()
        with self.assertRaises(TimeoutError):
            acquire_with_recovery("A", 0)
        self.assertEqual(acquire.call_count, 7)
        self.assertEqual(sleep.call_count, 6)
        acquire.side_effect = urllib.error.HTTPError("https://example.invalid", 403, "", {}, None)
        with self.assertRaises(urllib.error.HTTPError):
            acquire_with_recovery("A", 0)


if __name__ == "__main__":
    unittest.main()
