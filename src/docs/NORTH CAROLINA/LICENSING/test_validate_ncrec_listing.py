import unittest

from validate_ncrec_listing import decode_source_response, validate_response


def response(rows, count):
    fragment = (
        f'<div id="MainPage">Showing {count} Matches<table id="MAIN"><tbody>'
        f"{rows}</tbody></table></div>"
    )
    fragment = fragment.replace("\\", "\\\\").replace("'", "\\'").replace("/", "\\/")
    return f'$("#MainPage").html($(\'{fragment}\').html());'


def row(number, name, link_number=None):
    link_number = link_number or number
    return (
        f'<tr><td><a href="O4W_WRAPPER?ID=O4W_LIC_SHOW_DETAIL_CMP&amp;LIC_NO={link_number}">'
        f"{number}</a></td><td>{name}<br /></td></tr>"
    )


class ListingTests(unittest.TestCase):
    def test_mixed_utf8_and_legacy_bytes_preserve_both(self):
        decoded, encoding = decode_source_response(b"caf\xc3\xa9 \xd3")
        self.assertEqual(decoded, "caf\u00e9 \u00d3")
        self.assertEqual(encoding, "utf-8-with-cp1252-invalid-bytes")
        with self.assertRaises(UnicodeDecodeError):
            decode_source_response(b"\x81")

    def test_only_exact_no_records_response_is_empty(self):
        fragment = ('<div id="MainPage"><h1><span>Search Licensee Database<br /></span></h1>'
                    'No Records found<br /><br /><br /><br /><a href="O4W_LIC_SEARCH_NEW">'
                    'New Search</a></div>')
        data = '$("#MainPage").html($(\'' + fragment.replace("/", "\\/") + '\').html());'
        self.assertEqual(validate_response(data, allow_empty=True), [])
        with self.assertRaises(ValueError):
            validate_response(data)
        with self.assertRaises(ValueError):
            validate_response(data.replace("No Records found", "No Records found: challenge"), allow_empty=True)

    def test_valid_rows_preserve_names_and_identity(self):
        records = validate_response(response(row("123", "O&#39;NEILL, A") + row("456", "LEE, B"), 2))
        self.assertEqual([(r["licenseNumber"], r["name"]) for r in records],
                         [("123", "O'NEILL, A"), ("456", "LEE, B")])

    def test_firm_listing_requires_matching_firm_detail_identity(self):
        firm = ('<tr><td><a href="O4W_WRAPPER?ID=O4W_FIRM_SHOW_DETAIL_NEW&amp;CID=C123">'
                'C123</a></td><td>EXAMPLE REALTY</td></tr>')
        records = validate_response(response(firm, 1), kind="firm")
        self.assertEqual(records[0]["licenseNumber"], "C123")
        for invalid in (firm.replace("CID=C123", "CID=C124"),
                        firm.replace("O4W_FIRM_SHOW_DETAIL_NEW", "O4W_LIC_SHOW_DETAIL_CMP"),
                        firm + firm):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                validate_response(response(invalid, 2 if invalid == firm + firm else 1), kind="firm")
        with self.assertRaises(ValueError):
            validate_response(response(firm, 1))

    def test_only_exact_firm_empty_response_is_accepted(self):
        fragment = ('<div id="MainPage"><h1><span><br />Search Firm Database<br /></span></h1>'
                    'No Records found<br /><br /><a href="O4W_FIRM_SEARCH_NEW">New Search</a></div>')
        data = '$("#MainPage").html($(\'' + fragment.replace("/", "\\/") + '\').html());'
        self.assertEqual(validate_response(data, allow_empty=True, kind="firm"), [])
        with self.assertRaises(ValueError):
            validate_response(data.replace("No Records found", "No Records found: challenge"),
                              allow_empty=True, kind="firm")

    def test_count_mismatch_and_empty_result_are_rejected(self):
        for data in (response(row("123", "LEE, A"), 2), response("<tr><td></td></tr>", 2)):
            with self.subTest(data=data), self.assertRaises(ValueError):
                validate_response(data)

    def test_conflicting_or_duplicate_license_numbers_are_rejected(self):
        for data in (row("123", "LEE, A", "999"), row("123", "LEE, A") + row("123", "LEE, B")):
            with self.subTest(data=data), self.assertRaises(ValueError):
                validate_response(response(data, 2 if data.count("<tr>") == 2 else 1))

    def test_rejects_non_search_response_and_unsupported_escape(self):
        for data in ("challenge", response(row("123", r"LEE, \q"), 1).replace(r"\\q", r"\q")):
            with self.subTest(data=data), self.assertRaises(ValueError):
                validate_response(data)


if __name__ == "__main__":
    unittest.main()
