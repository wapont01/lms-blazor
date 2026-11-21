import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from collect_ncrec_ascii_partitions import collect_partition
from test_validate_ncrec_listing import response, row


class PartitionCheckpointTests(unittest.TestCase):
    @patch("collect_ncrec_ascii_partitions.acquire_with_recovery")
    def test_resume_revalidates_saved_response_without_refetching(self, acquire):
        acquire.return_value = response(row("123", "ABLE, A"), 1).encode()
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.assertEqual(collect_partition(root, "A"), (1, True))
            self.assertEqual(collect_partition(root, "A"), (1, False))
            self.assertEqual(acquire.call_count, 1)
            (root / "A.response").write_bytes(b"corrupted")
            with self.assertRaises(ValueError):
                collect_partition(root, "A")

    def test_orphan_response_is_not_treated_as_complete(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "A.response").write_bytes(b"partial")
            with self.assertRaises(ValueError):
                collect_partition(root, "A")

    @patch("collect_ncrec_ascii_partitions.acquire_with_recovery")
    def test_firm_partition_resumes_and_cannot_be_used_as_broker(self, acquire):
        firm = ('<tr><td><a href="O4W_WRAPPER?ID=O4W_FIRM_SHOW_DETAIL_NEW&amp;CID=C123">'
                'C123</a></td><td>ABLE REALTY</td></tr>')
        acquire.return_value = response(firm, 1).encode()
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.assertEqual(collect_partition(root, "A", "firm"), (1, True))
            self.assertEqual(collect_partition(root, "A", "firm"), (1, False))
            acquire.assert_called_once_with("A", 0, kind="firm")
            with self.assertRaises(ValueError):
                collect_partition(root, "A")

    @patch("collect_ncrec_ascii_partitions.acquire_with_recovery")
    def test_numeric_firm_prefix_is_supported(self, acquire):
        firm = ('<tr><td><a href="O4W_WRAPPER?ID=O4W_FIRM_SHOW_DETAIL_NEW&amp;CID=C123">'
                'C123</a></td><td>123 REALTY</td></tr>')
        acquire.return_value = response(firm, 1).encode()
        with tempfile.TemporaryDirectory() as directory:
            self.assertEqual(collect_partition(Path(directory), "1", "firm"), (1, True))
            acquire.assert_called_once_with("1", 0, kind="firm")


if __name__ == "__main__":
    unittest.main()
