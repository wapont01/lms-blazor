import gzip
import hashlib
import importlib.util
import json
import tempfile
import unittest
from unittest.mock import MagicMock, patch
from datetime import datetime, timedelta, timezone
from pathlib import Path

spec = importlib.util.spec_from_file_location("mississippi_capture", Path(__file__).with_name("Collect-MississippiIndividuals.py"))
capture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(capture)


class CheckpointTests(unittest.TestCase):
    def test_campaign_retains_sparse_checkpoint_and_recovers_deferred_detail(self):
        page = gzip.decompress((self.root / self.page["file"]).read_bytes())
        detail = gzip.decompress((self.root / self.detail["file"]).read_bytes())
        row = page[page.index(b"<tr><td>"):page.rindex(b"</tr>") + len(b"</tr>")]
        second = row.replace(b"123", b"124")
        page = page.replace(b"1 records found", b"2 records found").replace(b"</table>", second + b"</table>")
        lookup1 = page.replace(second, b"").replace(b"2 records found", b"1 records found")
        lookup2 = lookup1.replace(b"123", b"124")
        target = self.root / "campaign"
        with patch.object(capture, "fetch", side_effect=[b"", page, lookup1, b"", lookup1, b"", lookup1, b"",
                                                        lookup2, detail.replace(b"123", b"124")]), patch.object(
                capture.time, "sleep"):
            capture.run(target, "S", 2, 10)
        _, details, _, _ = capture.load_checkpoint(target, "S")
        self.assertEqual([(2, "124")], [(item["row"], item["license"]) for item in details])
        gap, = (target / "unresolved").glob("*.json")
        self.assertEqual("123", json.loads(gap.read_text())["License"])
        with patch.object(capture, "fetch", side_effect=[b"", page, lookup1, detail]) as fetch, patch.object(
                capture.time, "sleep"):
            capture.run(target, "S", 2, 10, resume=True)
        self.assertEqual(fetch.call_count, 4)
        _, details, _, _ = capture.load_checkpoint(target, "S", allow_complete=True)
        self.assertEqual(["123", "124"], [item["license"] for item in details])
        self.assertFalse(gap.exists())
        self.assertTrue(json.loads((target / "manifest.json").read_text())["complete"])

    def test_response_read_failures_retry_and_surface_exhaustion(self):
        for error in (capture.socket.timeout("Read timeout"), ConnectionResetError("Connection reset"),
                      capture.http.client.IncompleteRead(b"partial", 20)):
            with self.subTest(error=type(error).__name__):
                opener = MagicMock()
                response = opener.open.return_value.__enter__.return_value
                response.url = capture.URL
                response.headers.get_content_type.return_value = "text/html"
                response.read.side_effect = [error, b"<html></html>"]
                with patch.object(capture.time, "sleep"):
                    self.assertEqual(capture.fetch(opener), b"<html></html>")
                self.assertEqual(opener.open.call_count, 2)
                opener.reset_mock()
                response.read.side_effect = [error, error, error]
                with patch.object(capture.time, "sleep"):
                    with self.assertRaises(type(error)):
                        capture.fetch(opener)
                self.assertEqual(opener.open.call_count, 3)

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)
        headers = "".join("<th>{}</th>".format(value) for value in capture.HEADERS)
        fields = ["View Details", "Example Person", "123", "Real Estate Salesperson", "Active",
                  "Resident", "Jackson", "Mississippi", "Hinds"]
        row = "<td><a href=\"javascript:__doPostBack('x$lnkBtnDetails','')\">View Details</a></td>"
        row += "".join("<td>{}</td>".format(value) for value in fields[1:])
        page = ('<input type="hidden" name="__VIEWSTATE" value="' + "x" * 100000
                + '"><span>1 records found - Page 1 of 1</span><table id="gvLicensees"><tr>'
                + headers + "</tr><tr>" + row + "</tr></table>").encode()
        prefix = "ctl00_Main_lblIndvLicense"
        detail = "".join('<span id="{}{}">{}</span>'.format(prefix, key, value) for key, value in
                         [("Type", "Real Estate Salesperson"), ("Number", "S-123"), ("Status", "Active"),
                          ("EffDate", "01/01/2026"), ("ExpDate", "12/31/2027"), ("OrgIssueDate", "01/01/2020")]).encode()
        self.page = self.write("page-0001", page)
        self.page.update({"page": 1, "total": 1, "pageCount": 1, "rows": 1})
        self.detail = self.write("detail-0001-01", detail)
        self.detail.update({"page": 1, "row": 1, "license": "123", "type": "Real Estate Salesperson",
                            "status": "Active", "effective": "01/01/2026",
                            "expiration": "12/31/2027", "originalIssue": "01/01/2020"})

    def tearDown(self):
        self.directory.cleanup()

    def write(self, name, data):
        filename = name + ".html.gz"
        with gzip.open(self.root / filename, "wb") as stream:
            stream.write(data)
        return {"file": filename, "bytes": len(data), "sha256": hashlib.sha256(data).hexdigest(),
                "retrievedAtUtc": datetime.now(timezone.utc).isoformat()}

    def save(self):
        capture.save_checkpoint(self.root, "S", [self.page], [self.detail], False)

    def test_valid_checkpoint_and_wrong_scope(self):
        self.save()
        pages, details, _, identities = capture.load_checkpoint(self.root, "S")
        self.assertEqual((len(pages), len(details), identities), (1, 1, {"123"}))
        with self.assertRaises(ValueError):
            capture.load_checkpoint(self.root, "B")

    def test_unnumbered_company_exclusion_retains_exact_source_and_sequence(self):
        headers = "".join("<th>{}</th>".format(v) for v in capture.BUSINESS_HEADERS)
        fields = ["View Details", "Unnumbered Office", "", "Active", "Jackson MS"]
        row = '<td><a href="javascript:__doPostBack(\'x$lnkBtnDetails\',\'\')">View Details</a></td>'
        row += "".join("<td>{}</td>".format(v) for v in fields[1:])
        page = self.write("page-0001", ("<span>1 records found - Page 1 of 1</span>"
            '<table id="gvLicensees"><tr>' + headers + "</tr><tr>" + row + "</tr></table>").encode())
        page.update(page=1, total=1, pageCount=1, rows=1)
        exclusion = dict(page=1, row=1, excluded=True, fields=fields, reason="Missing license number")
        capture.save_checkpoint(self.root, "C", [page], [exclusion], True)
        _, details, _, seen = capture.load_checkpoint(self.root, "C", allow_complete=True)
        self.assertEqual([exclusion], details)
        self.assertEqual(set(), seen)
        exclusion["fields"] = fields[:]
        exclusion["fields"][1] = "Concealed"
        capture.save_checkpoint(self.root, "C", [page], [exclusion], True)
        with self.assertRaisesRegex(ValueError, "excluded company"):
            capture.load_checkpoint(self.root, "C", allow_complete=True)

    def test_changed_hash_or_detail_cannot_resume(self):
        self.detail["sha256"] = "0" * 64
        self.save()
        with self.assertRaisesRegex(ValueError, "hash"):
            capture.load_checkpoint(self.root, "S")
        self.detail["sha256"] = hashlib.sha256(gzip.decompress(
            (self.root / self.detail["file"]).read_bytes())).hexdigest()
        self.detail["expiration"] = "01/01/2099"
        self.save()
        with self.assertRaisesRegex(ValueError, "detail response"):
            capture.load_checkpoint(self.root, "S")

    def test_expired_evidence_cannot_resume(self):
        self.page["retrievedAtUtc"] = (datetime.now(timezone.utc) - timedelta(hours=25)).isoformat()
        self.save()
        with self.assertRaisesRegex(ValueError, "24 hours"):
            capture.load_checkpoint(self.root, "S")

    def test_completed_evidence_remains_valid_after_resume_window(self):
        self.page["retrievedAtUtc"] = (datetime.now(timezone.utc) - timedelta(hours=25)).isoformat()
        capture.save_checkpoint(self.root, "S", [self.page], [self.detail], True)
        self.assertEqual(len(capture.load_checkpoint(self.root, "S", allow_complete=True)[1]), 1)
        self.detail["sha256"] = "0" * 64
        capture.save_checkpoint(self.root, "S", [self.page], [self.detail], True)
        with self.assertRaisesRegex(ValueError, "hash"):
            capture.load_checkpoint(self.root, "S", allow_complete=True)

    def test_compaction_preserves_content_and_resumes_without_recollecting(self):
        self.save()
        original = capture.load_checkpoint(self.root, "S")[2][1]
        raw_page = gzip.decompress((self.root / self.page["file"]).read_bytes())
        unrelated = self.root / "unprocessed.html.gz"
        unrelated.write_bytes(b"leave untouched")
        capture.compact_existing(self.root, "S")
        pages, details, parsed, identities = capture.load_checkpoint(self.root, "S")
        self.assertEqual(parsed[1].rows, original.rows)
        self.assertEqual(identities, {"123"})
        self.assertEqual(details[0]["expiration"], "12/31/2027")
        self.assertEqual(details[0]["sha256"], self.detail["sha256"])
        self.assertFalse((self.root / self.page["file"]).exists())
        self.assertFalse((self.root / self.detail["file"]).exists())
        self.assertEqual(unrelated.read_bytes(), b"leave untouched")
        self.assertLess(pages[0]["compactBytes"], self.page["bytes"] // 10)
        self.assertFalse(parsed[1].hidden)
        capture.compact_existing(self.root, "S")
        with patch.object(capture, "fetch", side_effect=[b"", raw_page]) as fetch:
            capture.run(self.root, "S", 2, 2, resume=True)
        self.assertEqual(fetch.call_count, 2)
        manifest = json.loads((self.root / "manifest.json").read_text())
        self.assertTrue(manifest["complete"])
        self.assertEqual(len(manifest["details"]), 1)

    def test_failed_compaction_does_not_delete_raw(self):
        self.save()
        with patch.object(capture, "save_checkpoint", side_effect=OSError("Disk failure")):
            with self.assertRaisesRegex(OSError, "Disk failure"):
                capture.compact_existing(self.root, "S")
        self.assertTrue((self.root / self.page["file"]).exists())
        self.assertTrue((self.root / self.detail["file"]).exists())
        capture.load_checkpoint(self.root, "S")
        capture.compact_existing(self.root, "S")
        self.assertFalse((self.root / self.page["file"]).exists())

    def test_tampered_compact_json_blocks_resume(self):
        self.save()
        capture.compact_existing(self.root, "S")
        path = self.root / "detail-0001-01.json"
        path.write_bytes(path.read_bytes().replace(b"12/31/2027", b"12/31/2099"))
        with self.assertRaisesRegex(ValueError, "hash"):
            capture.load_checkpoint(self.root, "S")

    def test_new_capture_writes_only_compact_json(self):
        page = gzip.decompress((self.root / self.page["file"]).read_bytes())
        entry = capture.archive(self.root, "new-page", page)
        self.assertEqual(entry["file"], "new-page.json")
        self.assertFalse((self.root / "new-page.html.gz").exists())
        self.assertEqual(capture.read_evidence(self.root, entry, "new-page").rows,
                         capture.parse(page).rows)

    def test_interrupted_cleanup_can_retry_from_compact_checkpoint(self):
        self.save()
        with patch.object(Path, "unlink", side_effect=OSError("Cleanup interrupted")):
            with self.assertRaisesRegex(OSError, "Cleanup interrupted"):
                capture.compact_existing(self.root, "S")
        self.assertEqual(capture.load_checkpoint(self.root, "S")[0][0]["file"], "page-0001.json")
        self.assertTrue((self.root / self.page["file"]).exists())
        capture.compact_existing(self.root, "S")
        self.assertFalse((self.root / self.page["file"]).exists())

    def test_compaction_preserves_timestamp_and_expiry(self):
        self.save()
        capture.compact_existing(self.root, "S")
        manifest = json.loads((self.root / "manifest.json").read_text())
        self.assertEqual(manifest["pages"][0]["retrievedAtUtc"], self.page["retrievedAtUtc"])
        manifest["pages"][0]["retrievedAtUtc"] = (
            datetime.now(timezone.utc) - timedelta(hours=25)).isoformat()
        (self.root / "manifest.json").write_text(json.dumps(manifest))
        with self.assertRaisesRegex(ValueError, "24 hours"):
            capture.load_checkpoint(self.root, "S")

    def test_full_business_details_and_completion(self):
        for kind, label, number in (("C", "Company", "C-123"), ("BR", "Branch", "BR-123")):
            with self.subTest(kind=kind):
                fields = ["View Details", "Example Office", "123", "Active", "Jackson MS"]
                header = "".join("<th>{}</th>".format(value) for value in capture.BUSINESS_HEADERS)
                row = "<td><a href=\"javascript:__doPostBack('x$lnkBtnDetails','')\">View Details</a></td>"
                row += "".join("<td>{}</td>".format(value) for value in fields[1:])
                page = ("<span>1 records found - Page 1 of 1</span><table id='gvLicensees'><tr>"
                        + header + "</tr><tr>" + row + "</tr></table>").encode()
                prefix = "ctl00_Main_lblRealEstate" + label + "License"
                detail = "".join('<span id="{}{}">{}</span>'.format(prefix, key, value) for key, value in
                                 [("Number", number), ("Status", "Active"), ("EffDate", "01/01/2026"),
                                  ("ExpDate", "12/31/2027"), ("OrgIssueDate", "01/01/2020")]).encode()
                target = self.root / kind
                with patch.object(capture, "fetch", side_effect=[b"", page, page, detail]), patch.object(capture.time, "sleep"):
                    capture.run(target, kind, 200, 10000)
                pages, details, _, identities = capture.load_checkpoint(target, kind, allow_complete=True)
                self.assertEqual((len(pages), len(details), identities), (1, 1, {"123"}))
                self.assertEqual(details[0]["type"], kind)
                self.assertEqual(details[0]["expiration"], "12/31/2027")
                manifest = json.loads((target / "manifest.json").read_text())
                self.assertTrue(manifest["complete"])
                self.assertEqual(manifest["source"], capture.source_url(kind))
                self.assertFalse(list(target.glob("*.html.gz")))

    def test_exact_lookup_mismatch_cannot_accept_detail(self):
        raw = gzip.decompress((self.root / self.page["file"]).read_bytes())
        fields = capture.parse(raw).rows[0][0]
        wrong = raw.replace(b"Example Person", b"Different Person")
        with patch.object(capture, "fetch", return_value=wrong) as fetch:
            with self.assertRaisesRegex(ValueError, "disagrees with statewide"):
                capture.exact_detail(None, {}, "S", fields, capture.URL)
        self.assertEqual(fetch.call_count, 1)

    def test_exact_lookup_uses_numeric_identity_and_small_responses(self):
        raw = gzip.decompress((self.root / self.page["file"]).read_bytes())
        detail = gzip.decompress((self.root / self.detail["file"]).read_bytes())
        fields = capture.parse(raw).rows[0][0]
        fields[2] = "S-123"
        lookup = raw.replace(b">123<", b">S-123<")
        with patch.object(capture, "fetch", side_effect=[lookup, detail]) as fetch:
            _, _, numeric = capture.exact_detail(None, {}, "S", fields, capture.URL)
        self.assertEqual(numeric, "123")
        self.assertEqual(fetch.call_args_list[0].args[1]["ctl00$Main$txtLicenseNumber"], "123")

    def test_substring_lookup_selects_only_unique_exact_identity(self):
        lookup = capture.FormParser()
        lookup.headers = capture.BUSINESS_HEADERS
        fields = ["View Details", "Exact Office", "C-4423", "Active", "Jackson MS"]
        lookup.rows = [
            (["View Details", "Other Office", "C-24423", "Active", "Meridian MS"], "other$lnkBtnDetails"),
            (fields, "exact$lnkBtnDetails")]
        lookup.notice = (2, 1, 1)
        self.assertEqual(capture.matching_lookup("C", fields, lookup)[1], "exact$lnkBtnDetails")
        lookup.notice = (51, 1, 2)
        with self.assertRaisesRegex(ValueError, "incomplete"):
            capture.matching_lookup("C", fields, lookup)
        lookup.notice = (2, 1, 1)
        lookup.rows = [(fields, "one$lnkBtnDetails"), (fields, "two$lnkBtnDetails")]
        with self.assertRaisesRegex(ValueError, "disagrees"):
            capture.matching_lookup("C", fields, lookup)

    def test_invalid_business_detail_is_not_saved(self):
        fields = ["View Details", "Office", "123", "Active", "Jackson"]
        prefix = "ctl00_Main_lblRealEstateCompanyLicense"
        detail = capture.parse("".join('<span id="{}{}">{}</span>'.format(prefix, key, value)
                                      for key, value in [("Number", "C-999"), ("Status", "Active"),
                                                         ("EffDate", ""), ("ExpDate", ""),
                                                         ("OrgIssueDate", "")]).encode())
        with self.assertRaisesRegex(ValueError, "does not match"):
            capture.detail_fields("C", fields, detail)

    def test_completed_checkpoint_requires_all_details(self):
        self.save()
        capture.compact_existing(self.root, "S")
        manifest = json.loads((self.root / "manifest.json").read_text())
        manifest["complete"] = True
        manifest["details"] = []
        (self.root / "manifest.json").write_text(json.dumps(manifest))
        with self.assertRaisesRegex(ValueError, "every source record"):
            capture.load_checkpoint(self.root, "S", allow_complete=True)

    def test_full_collection_orders_scopes_and_releases_lock(self):
        kinds = []

        def completed_run(target, kind, pages, details, **kwargs):
            kinds.append(kind)
            self.assertEqual((pages, details), (200, 10000))
            target.mkdir()
            (target / "manifest.json").write_text(json.dumps({"complete": True}))

        with patch.object(capture, "run", side_effect=completed_run), patch.object(
                capture, "load_checkpoint", return_value=([{}], [{}], {}, set())):
            capture.run_all(self.root)
        self.assertEqual(kinds, ["S", "B", "C", "BR"])
        self.assertFalse((self.root / "full-collection.lock").exists())

    def test_full_collection_stops_before_firms_on_individual_failure(self):
        with patch.object(capture, "run", side_effect=ValueError("Source changed")) as run:
            with self.assertRaisesRegex(ValueError, "Source changed"):
                capture.run_all(self.root)
        self.assertEqual(run.call_count, 1)
        self.assertFalse((self.root / "full-collection.lock").exists())

    def test_expired_total_budget_stops_with_checkpoint(self):
        raw = gzip.decompress((self.root / self.page["file"]).read_bytes())
        target = self.root / "budget"
        with patch.object(capture, "fetch", side_effect=[b"", raw]):
            with self.assertRaisesRegex(TimeoutError, "time budget"):
                capture.run(target, "S", 200, 10000, deadline=0)
        manifest = json.loads((target / "manifest.json").read_text())
        self.assertFalse(manifest["complete"])
        self.assertEqual(len(manifest["pages"]), 1)
        self.assertEqual(len(manifest["details"]), 0)

    def test_full_collection_recovers_dns_failure_from_checkpoint(self):
        target = self.root / "roster-20261107-page1"
        target.mkdir()
        (target / "manifest.json").write_text(json.dumps({"complete": False}))
        calls = []

        def run(target, kind, pages, details, **kwargs):
            calls.append((kind, kwargs["resume"]))
            if len(calls) == 1:
                raise capture.urllib.error.URLError(capture.socket.gaierror(11001, "DNS unavailable"))
            target.mkdir(exist_ok=True)
            (target / "manifest.json").write_text(json.dumps({"complete": True}))

        with patch.object(capture, "run", side_effect=run), patch.object(
                capture, "load_checkpoint", return_value=([{}], [{}], {}, set())), patch.object(
                capture.time, "sleep") as sleep:
            capture.run_all(self.root)
        self.assertEqual(calls, [("S", True), ("S", True), ("B", False), ("C", False), ("BR", False)])
        sleep.assert_called_once_with(120)
        self.assertFalse((self.root / "full-collection.lock").exists())

    def test_network_recovery_is_capped_and_stops_at_total_deadline(self):
        target = self.root / "roster-20261107-page1"
        target.mkdir()
        (target / "manifest.json").write_text(json.dumps({"complete": False}))
        error = capture.urllib.error.URLError(capture.socket.gaierror(11001, "DNS unavailable"))
        elapsed = [0]
        def wait(seconds):
            elapsed[0] += seconds
        with patch.object(capture, "run", side_effect=error) as run, patch.object(
                capture.time, "sleep", side_effect=wait) as sleep, patch.object(
                    capture.time, "monotonic", side_effect=lambda: elapsed[0]):
            with self.assertRaises(capture.urllib.error.URLError):
                capture.run_all(self.root)
        self.assertGreater(run.call_count, 7)
        self.assertEqual([call.args[0] for call in sleep.call_args_list[:5]], [120, 240, 480, 900, 900])
        self.assertTrue(all(call.args[0] <= 900 for call in sleep.call_args_list))
        self.assertLess(elapsed[0], 23 * 60 * 60)
        self.assertFalse((self.root / "full-collection.lock").exists())

    def test_certificate_and_local_failures_are_not_retried(self):
        for error in (capture.urllib.error.URLError(capture.ssl.SSLCertVerificationError("untrusted")),
                      OSError("disk failure"), ValueError("source changed")):
            with self.subTest(error=type(error).__name__):
                opener = MagicMock()
                opener.open.side_effect = error
                with patch.object(capture.time, "sleep") as sleep:
                    with self.assertRaises(type(error)):
                        capture.fetch(opener)
                self.assertEqual(opener.open.call_count, 1)
                sleep.assert_not_called()

    def test_retry_after_honors_supported_waits_and_rejects_long_or_invalid_waits(self):
        for value, expected in (("120", 120), ("3600", 3600), ("7200", None), ("bad-date", None)):
            with self.subTest(value=value):
                error = capture.urllib.error.HTTPError(capture.URL, 429, "rate", {"Retry-After": value}, None)
                if expected is None:
                    with self.assertRaises(ValueError):
                        capture.retry_after_seconds(error)
                else:
                    self.assertEqual(capture.retry_after_seconds(error), expected)

    def test_package_completed_scopes_retains_evidence_without_raw(self):
        for kind, directory in (("S", "roster-20261107-page1"), ("B", "brokers"),
                                ("C", "companies"), ("BR", "branches")):
            individual = kind in ("S", "B")
            license_type = "Real Estate Salesperson" if kind == "S" else "Real Estate Broker"
            headers = capture.HEADERS if individual else capture.BUSINESS_HEADERS
            fields = (["View Details", "Example", "123", license_type, "Active", "Resident", "Jackson", "MS", "Hinds"]
                      if individual else ["View Details", "Example", "123", "Active", "Jackson MS"])
            row = "<td><a href=\"javascript:__doPostBack('x$lnkBtnDetails','')\">View Details</a></td>"
            row += "".join("<td>{}</td>".format(v) for v in fields[1:])
            page = ("<span>1 records found - Page 1 of 1</span><table id='gvLicensees'><tr>"
                    + "".join("<th>{}</th>".format(v) for v in headers)
                    + "</tr><tr>" + row + "</tr></table>").encode()
            prefix = ("ctl00_Main_lblIndvLicense" if individual else
                      "ctl00_Main_lblRealEstateCompanyLicense" if kind == "C" else "ctl00_Main_lblRealEstateBranchLicense")
            detail = "".join("<span id='{}{}'>{}</span>".format(prefix, key, value) for key, value in
                             [("Type", license_type), ("Number", kind + "-123"), ("Status", "Active"),
                              ("EffDate", "01/01/2026"), ("ExpDate", "12/31/2028"),
                              ("OrgIssueDate", "01/01/2020")]).encode()
            with patch.object(capture, "fetch", side_effect=[b"", page, page, detail]), patch.object(capture.time, "sleep"):
                capture.run(self.root / directory, kind, 200, 10000)
        output = self.root / "complete.zip"
        capture.package_capture(self.root, output)
        with capture.zipfile.ZipFile(output) as archive:
            self.assertEqual(len(archive.namelist()), 16)
            manifest = json.loads(archive.read("S/manifest.json"))
            self.assertTrue(manifest["complete"])
            self.assertEqual(manifest["details"][0]["queryNumber"], "123")
            self.assertEqual(manifest["details"][0]["evidence"]["file"], "detail-0001-01.json")
            self.assertFalse(any(name.endswith(".html.gz") for name in archive.namelist()))
        with self.assertRaises(FileExistsError):
            capture.package_capture(self.root, output)


if __name__ == "__main__":
    unittest.main()
