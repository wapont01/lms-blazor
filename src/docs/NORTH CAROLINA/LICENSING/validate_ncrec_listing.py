"""Validate a saved NCREC broker-search response without asserting coverage."""

import argparse
import hashlib
import json
import re
from html.parser import HTMLParser
from pathlib import Path
from urllib.parse import parse_qs, urlsplit


_FRAGMENT = re.compile(
    r"""\$\("#MainPage"\)\.html\(\$\('((?:\\.|[^'\\])*)'\)\.html\(\)\);""",
    re.DOTALL,
)
_COUNT = re.compile(r"\bShowing\s+([\d,]+)\s+Matches\b")


def decode_source_response(data):
    try:
        return data.decode("utf-8-sig"), "utf-8"
    except UnicodeDecodeError:
        decoded = data.decode("utf-8-sig", errors="surrogateescape")
        characters = []
        for character in decoded:
            codepoint = ord(character)
            if 0xDC80 <= codepoint <= 0xDCFF:
                characters.append(bytes([codepoint - 0xDC00]).decode("cp1252"))
            else:
                characters.append(character)
        return "".join(characters), "utf-8-with-cp1252-invalid-bytes"


def decode_javascript_string(value):
    result = []
    i = 0
    escapes = {"\\": "\\", "'": "'", '"': '"', "/": "/", "n": "\n", "r": "\r", "t": "\t"}
    while i < len(value):
        if value[i] != "\\":
            result.append(value[i])
            i += 1
            continue
        if i + 1 == len(value):
            raise ValueError("Incomplete JavaScript escape")
        kind = value[i + 1]
        if kind in escapes:
            result.append(escapes[kind])
            i += 2
        elif kind in ("x", "u"):
            length = 2 if kind == "x" else 4
            digits = value[i + 2:i + 2 + length]
            if len(digits) != length or not re.fullmatch(r"[0-9a-fA-F]+", digits):
                raise ValueError("Invalid JavaScript hex escape")
            result.append(chr(int(digits, 16)))
            i += 2 + length
        else:
            raise ValueError("Unsupported JavaScript escape: " + kind)
    return "".join(result)


class ListingParser(HTMLParser):
    def __init__(self, kind="broker"):
        super().__init__(convert_charrefs=True)
        if kind not in ("broker", "firm"):
            raise ValueError("Unexpected listing kind")
        self.kind = kind
        self.table_seen = False
        self.in_table = False
        self.row = None
        self.cell = None
        self.link = None
        self.records = []

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == "table" and attrs.get("id") == "MAIN":
            if self.table_seen:
                raise ValueError("Multiple result tables")
            self.table_seen = self.in_table = True
        elif self.in_table and tag == "tr":
            if self.row is not None:
                raise ValueError("Nested result rows")
            self.row = []
        elif self.in_table and tag == "td":
            if self.row is None or self.cell is not None:
                raise ValueError("Unexpected result cell")
            self.cell = {"text": [], "links": []}
        elif self.cell is not None and tag == "a":
            if self.link is not None or not attrs.get("href"):
                raise ValueError("Invalid result link")
            self.link = {"href": attrs["href"], "text": []}

    def handle_data(self, data):
        if self.cell is not None:
            self.cell["text"].append(data)
        if self.link is not None:
            self.link["text"].append(data)

    def handle_endtag(self, tag):
        if self.in_table and tag == "a" and self.link is not None:
            self.cell["links"].append(self.link)
            self.link = None
        elif self.in_table and tag == "td":
            if self.cell is None or self.link is not None:
                raise ValueError("Unclosed result cell or link")
            self.row.append(self.cell)
            self.cell = None
        elif self.in_table and tag == "tr":
            if self.row is None or self.cell is not None:
                raise ValueError("Unclosed result row")
            if len(self.row) != 2 or len(self.row[0]["links"]) != 1 or self.row[1]["links"]:
                raise ValueError("Unexpected result row shape")
            link = self.row[0]["links"][0]
            url = urlsplit(link["href"])
            query = parse_qs(url.query, keep_blank_values=True, strict_parsing=True)
            id_field = "LIC_NO" if self.kind == "broker" else "CID"
            detail_type = "O4W_LIC_SHOW_DETAIL_CMP" if self.kind == "broker" else "O4W_FIRM_SHOW_DETAIL_NEW"
            if (url.scheme or url.netloc or url.path != "O4W_WRAPPER"
                    or query.keys() != {"ID", id_field}
                    or query["ID"] != [detail_type]
                    or len(query[id_field]) != 1):
                raise ValueError("Unexpected detail link")
            number = query[id_field][0]
            name = "".join(self.row[1]["text"]).strip()
            number_pattern = r"[0-9]+" if self.kind == "broker" else r"C[0-9]+"
            if (not re.fullmatch(number_pattern, number)
                    or "".join(link["text"]).strip() != number
                    or "".join(self.row[0]["text"]).strip() != number
                    or not name):
                raise ValueError("Invalid listing identity")
            self.records.append({"licenseNumber": number, "name": name, "detailHref": link["href"]})
            self.row = None
        elif tag == "table" and self.in_table:
            if self.row is not None:
                raise ValueError("Unclosed result row")
            self.in_table = False


def validate_response(response, allow_empty=False, kind="broker"):
    if kind not in ("broker", "firm"):
        raise ValueError("Unexpected listing kind")
    fragments = _FRAGMENT.findall(response)
    if len(fragments) != 1:
        raise ValueError("Expected exactly one result fragment")
    fragment = decode_javascript_string(fragments[0])
    empty_fragment = (
        '<div id="MainPage"><h1><span>Search Licensee Database<br /></span></h1>'
        'No Records found<br /><br /><br /><br /><a href="O4W_LIC_SEARCH_NEW">New Search</a></div>'
        if kind == "broker" else
        '<div id="MainPage"><h1><span><br />Search Firm Database<br /></span></h1>'
        'No Records found<br /><br /><a href="O4W_FIRM_SEARCH_NEW">New Search</a></div>'
    )
    if allow_empty and fragment == empty_fragment:
        return []
    counts = _COUNT.findall(fragment)
    if len(counts) != 1:
        raise ValueError("Expected exactly one displayed match count")
    count = int(counts[0].replace(",", ""))
    parser = ListingParser(kind)
    parser.feed(fragment)
    parser.close()
    if not parser.table_seen or parser.in_table or count == 0 or count != len(parser.records):
        raise ValueError("Displayed count does not reconcile to listing rows")
    numbers = [record["licenseNumber"] for record in parser.records]
    if len(numbers) != len(set(numbers)):
        raise ValueError("Duplicate license number")
    return parser.records


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("response", type=Path, help="Saved UTF-8 search response")
    parser.add_argument("output", type=Path, help="New JSON output path; never overwritten")
    args = parser.parse_args()
    raw = args.response.read_bytes()
    text, encoding = decode_source_response(raw)
    records = validate_response(text)
    result = {
        "source": "North Carolina Real Estate Commission public broker search",
        "responseSha256": hashlib.sha256(raw).hexdigest(),
        "responseEncoding": encoding,
        "displayedRows": len(records),
        "coverage": "Unverified; query scope and source limits require independent validation.",
        "status": "Not supplied by search results; detail capture required.",
        "records": records,
    }
    with args.output.open("x", encoding="utf-8", newline="\n") as output:
        json.dump(result, output, ensure_ascii=False, indent=2)
        output.write("\n")
    print(f"Validated {len(records)} result identities; coverage and status remain unverified.")


if __name__ == "__main__":
    main()
