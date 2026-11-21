import importlib.util
import json
import tempfile
import unittest
import urllib.error
from pathlib import Path
from unittest.mock import patch


spec = importlib.util.spec_from_file_location("extractor", Path(__file__).with_name("Extract-RhodeIslandRealEstate.py"))
extractor = importlib.util.module_from_spec(spec)
with patch("os.makedirs"):
    spec.loader.exec_module(extractor)


class DetailCampaignTests(unittest.TestCase):
    def test_bad_detail_is_retried_and_not_treated_as_verified(self):
        corp = {"id": "test-license"}
        sample = {"tiles": [{"steps": [{"contents": [{"data": [{"label": "Address", "value": ["Example"]}]}]}]}]}
        with patch.object(extractor.urllib.request, "urlopen") as opener, patch.object(extractor.time, "sleep"):
            response = opener.return_value.__enter__.return_value
            response.geturl.return_value = extractor.BASE_SEARCH_URL + "/test-license/details"
            response.read.side_effect = [b"", b"{}", b"null", json.dumps(sample).encode()]
            _, detail, gap = extractor.fetch_entity_detail({"token": "test"}, corp)
            self.assertIsNone(detail)
            self.assertEqual("test-license", gap["InternalId"])
            self.assertEqual(3, opener.call_count)
            _, detail, gap = extractor.fetch_entity_detail({"token": "test"}, corp)
            self.assertEqual(sample, detail)
            self.assertIsNone(gap)

    def test_partial_corporation_results_do_not_overwrite_complete_output(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            full = root / "Rhode_Island_Full_Captured_Business_Entities_20261012.csv"
            full.write_text("prior complete")
            def detail(_token, item):
                if item["id"] == "bad":
                    return item, None, {"InternalId": "bad"}
                return item, {}, None
            with patch.object(extractor, "OUTPUT_DIR", directory), patch.object(extractor, "get_auth_token",
                    return_value="test"), patch.object(extractor, "fetch_all_for_type",
                    side_effect=[[{"id": "bad"}, {"id": "good"}], [], []]) as scopes, patch.object(
                    extractor, "fetch_entity_detail", side_effect=detail):
                extractor.main()
            self.assertEqual(3, scopes.call_count)
            self.assertEqual("prior complete", full.read_text())
            partial = root / "Rhode_Island_Partial_Captured_Business_Entities_20261012.csv"
            self.assertIn("good", partial.read_text())
            self.assertEqual([{"InternalId": "bad"}],
                             json.loads((root / "Rhode_Island_Corporations_Unresolved.json").read_text()))

    def test_access_denial_is_not_a_record_gap(self):
        error = urllib.error.HTTPError("https://example.invalid", 403, "denied", {}, None)
        with patch.object(extractor.urllib.request, "urlopen", side_effect=error) as opener:
            with self.assertRaises(urllib.error.HTTPError):
                extractor.fetch_entity_detail({"token": "test"}, {"id": "test"})
            self.assertEqual(1, opener.call_count)
