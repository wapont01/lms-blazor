#!/usr/bin/env python3
"""
Rhode Island Real Estate Licensing Data Extractor
Extracts all Real Estate Corporations (Brokerage Entities), Brokers, and Salespersons
directly from the Rhode Island Department of Business Regulation (DBR) e-licensing portal
hosted on Tyler Technologies Eastern Cloud.
"""

import urllib.request
import urllib.error
import json
import ssl
import time
import os
import csv
import socket
from datetime import datetime, timezone
from concurrent.futures import ThreadPoolExecutor, as_completed

BASE_SEARCH_URL = "https://ridbrprod.state-reg-eastern.tylerapp.com/licensing/api/endpoints/v1/portal/search"
TOKEN_URL = "https://ridbrprod-search.state-reg-eastern.tylerapp.com/api/auth/token"

OUTPUT_DIR = r"C:\Users\LENOVO\lms-blazor\src\docs\RHODE_ISLAND\XLXS"
os.makedirs(OUTPUT_DIR, exist_ok=True)

ctx = ssl.create_default_context()

def get_auth_token():
    req = urllib.request.Request(
        TOKEN_URL,
        data=b"",
        headers={
            "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64)",
            "Accept": "application/json, text/plain, */*"
        },
        method="POST"
    )
    with urllib.request.urlopen(req, context=ctx) as r:
        return json.loads(r.read().decode("utf-8"))["access_token"]

def build_search_payload(license_type, rows=1000, start=0):
    return {
        "appliedFilters": None,
        "highlight": "true",
        "formRequest": {
            "metadata": {
                "group-1": {
                    "lastName": {"disabled": False, "errorText": "", "helperText": "Last Name", "hidden": False, "required": False, "inputPattern": None, "id": "lastName", "label": "Last Name", "type": "text", "options": [], "mask": None, "maxLength": 255, "value": None, "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "half", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": False, "autoComplete": None},
                    "firstName": {"disabled": False, "errorText": "", "helperText": "First Name", "hidden": False, "required": False, "inputPattern": None, "id": "firstName", "label": "First Name", "type": "text", "options": [], "mask": None, "maxLength": 255, "value": None, "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "half", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": False, "autoComplete": None}
                },
                "group-2": {
                    "organizationName": {"disabled": False, "errorText": "", "helperText": "Organization Name", "hidden": False, "required": False, "inputPattern": None, "id": "organizationName", "label": "Organization Name", "type": "text", "options": [], "mask": None, "maxLength": 255, "value": None, "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "full", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": False, "autoComplete": None}
                },
                "group-3": {
                    "board": {"disabled": False, "errorText": "", "helperText": "Select the Board", "hidden": False, "required": False, "inputPattern": None, "id": "board", "label": "Board", "type": "select", "options": [], "mask": None, "maxLength": 255, "value": "REAL ESTATE", "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "half", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": True, "autoComplete": None},
                    "licenseType": {"disabled": False, "errorText": "", "helperText": "Credential Type", "hidden": False, "required": False, "inputPattern": None, "id": "licenseType", "label": "Credential Type", "type": "select", "options": [], "mask": None, "maxLength": 255, "value": license_type, "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "half", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": True, "autoComplete": None}
                },
                "group-4": {
                    "licenseNumber": {"disabled": False, "errorText": "", "helperText": "Credential Number", "hidden": False, "required": False, "inputPattern": None, "id": "licenseNumber", "label": "Credential Number", "type": "text", "options": [], "mask": None, "maxLength": 255, "value": None, "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "half", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": False, "autoComplete": None},
                    "licenseStatus": {"disabled": False, "errorText": "", "helperText": "Credential Status", "hidden": False, "required": False, "inputPattern": None, "id": "licenseStatus", "label": "Credential Status", "type": "select", "options": [], "mask": None, "maxLength": 255, "value": None, "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "half", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": True, "autoComplete": None}
                },
                "group-5": {
                    "city": {"disabled": False, "errorText": "", "helperText": "Credential City", "hidden": False, "required": False, "inputPattern": None, "id": "city", "label": "City", "type": "text", "options": [], "mask": None, "maxLength": 255, "value": None, "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "third", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": False, "autoComplete": None},
                    "state": {"disabled": False, "errorText": "", "helperText": "State", "hidden": False, "required": False, "inputPattern": None, "id": "state", "label": "State", "type": "select", "options": [], "mask": None, "maxLength": 255, "value": None, "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "third", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": True, "autoComplete": None},
                    "zipCode": {"disabled": False, "errorText": "", "helperText": "Zip Code", "hidden": False, "required": False, "inputPattern": None, "id": "zipCode", "label": "Zip Code", "type": "text", "options": [], "mask": None, "maxLength": 255, "value": None, "liveSearch": False, "properties": None, "readOnly": False, "minDate": None, "width": "third", "blockCopy": False, "disableFutureDate": False, "disablePastDate": False, "multiple": False, "autoComplete": None}
                }
            },
            "values": {
                "board": "REAL ESTATE",
                "licenseType": license_type
            }
        },
        "rows": rows,
        "start": start,
        "type": "credential"
    }

def fetch_search_page(token, license_type, rows, start):
    payload = build_search_payload(license_type, rows, start)
    req = urllib.request.Request(
        BASE_SEARCH_URL,
        data=json.dumps(payload).encode("utf-8"),
        headers={
            "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64)",
            "Content-Type": "application/json",
            "Authorization": f"Bearer {token}"
        },
        method="POST"
    )
    with urllib.request.urlopen(req, context=ctx) as r:
        return json.loads(r.read().decode("utf-8"))

def fetch_all_for_type(token_holder, license_type):
    print(f"Fetching count for {license_type}...")
    token = token_holder["token"]
    first_page = fetch_search_page(token, license_type, rows=1000, start=0)
    total_count = first_page.get("resultCount", 0)
    results = first_page.get("results", [])
    print(f"{license_type}: Total count is {total_count}. First page retrieved {len(results)}.")

    start = 1000
    while len(results) < total_count and start < total_count:
        print(f"  Fetching {license_type} start={start}...")
        try:
            page = fetch_search_page(token_holder["token"], license_type, rows=1000, start=start)
        except urllib.error.HTTPError as e:
            if e.code == 401:
                print("  Token expired, refreshing...")
                token_holder["token"] = get_auth_token()
                page = fetch_search_page(token_holder["token"], license_type, rows=1000, start=start)
            else:
                raise
        items = page.get("results", [])
        if not items:
            break
        results.extend(items)
        start += 1000
        time.sleep(0.2)

    print(f"Completed {license_type}: {len(results)} total records retrieved.")
    return results

class InvalidEntityDetail(ValueError):
    pass


def validate_entity_detail(detail):
    def children(node, key):
        if not isinstance(node, dict) or not isinstance(node.get(key, []), list):
            raise InvalidEntityDetail("Malformed corporation detail structure.")
        return node.get(key, [])

    fields = [field for tile in children(detail, "tiles")
              for step in children(tile, "steps") for content in children(step, "contents")
              for field in children(content, "data")]
    if not fields or any(not isinstance(field, dict)
                         or field.get("label") is not None and not isinstance(field["label"], str)
                         or isinstance(field.get("value"), list) and any(
                             value is not None and not isinstance(value, str) for value in field["value"])
                         for field in fields):
        raise InvalidEntityDetail("Corporation detail contained no usable fields.")
    if not any(isinstance(field.get("label"), str) and field["label"].strip() for field in fields):
        raise InvalidEntityDetail("Corporation detail contained no labeled fields.")


def fetch_entity_detail(token_holder, item):
    cid = item["id"]
    url = f"https://ridbrprod.state-reg-eastern.tylerapp.com/licensing/api/endpoints/v1/portal/search/{cid}/details"

    for attempt in range(3):
        try:
            req = urllib.request.Request(
                url,
                headers={
                    "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64)",
                    "Authorization": f"Bearer {token_holder['token']}"
                }
            )
            with urllib.request.urlopen(req, context=ctx, timeout=60) as r:
                if r.geturl() != url:
                    raise ValueError("Corporation detail redirected; source requires intervention.")
                payload = r.read(2 * 1024 * 1024 + 1)
            if len(payload) > 2 * 1024 * 1024:
                raise ValueError("Corporation detail exceeded 2 MiB.")
            if payload.lstrip().startswith(b"<"):
                raise ValueError("Corporation details returned HTML instead of the API response.")
            det = json.loads(payload.decode("utf-8"))
            validate_entity_detail(det)
            return item, det, None
        except urllib.error.HTTPError as e:
            if e.code == 401 and attempt == 0:
                token_holder["token"] = get_auth_token()
            else:
                raise
        except (json.JSONDecodeError, UnicodeDecodeError, InvalidEntityDetail):
            if attempt == 2:
                return item, None, {"InternalId": cid, "Reason": "Empty or malformed corporation detail.",
                                    "Attempts": 3, "CheckedAtUtc": datetime.now(timezone.utc).isoformat()}
        except (urllib.error.URLError, socket.timeout, ConnectionError) as error:
            cause = error.reason if isinstance(error, urllib.error.URLError) else error
            if not isinstance(cause, (socket.timeout, socket.gaierror, ConnectionError)) or attempt == 2:
                raise
        time.sleep(0.5)

def parse_entity_record(item, det):
    cid = item.get("id") or ""
    qualifier_name = (item.get("title") or "").strip()
    entity_type = (item.get("subtitle") or "").strip()

    # Credential details from search result
    cred_type = "Real Estate Corporation"
    license_num = ""
    status = ""
    expiration_date = ""
    record_num = ""

    for d in item.get("details", []):
        vals = d.get("values", [])
        if vals and len(vals) >= 4 and "REC." in vals[1]:
            cred_type = vals[0]
            license_num = vals[1]
            status = vals[2]
            expiration_date = vals[3]
            if len(vals) >= 5:
                record_num = vals[4]

    business_name = ""
    addr1 = ""
    addr2 = ""
    city_state_zip = ""
    country_county = ""
    city = ""
    state = ""
    zip_code = ""
    initial_date = ""

    if det:
        for tile in det.get("tiles", []):
            for step in tile.get("steps", []):
                for content in step.get("contents", []):
                    for d in content.get("data", []):
                        lbl = (d.get("label") or "").strip()
                        val = d.get("value")
                        if "Address" in lbl and isinstance(val, list):
                            if len(val) >= 1: business_name = val[0] or ""
                            if len(val) >= 2: addr1 = val[1] or ""
                            if len(val) >= 3: addr2 = val[2] or ""
                            if len(val) >= 4: city_state_zip = val[3] or ""
                            if len(val) >= 5: country_county = val[4] or ""
                        elif lbl == "Initial Credential Date" and isinstance(val, list):
                            initial_date = val[0] if val else ""
                        elif lbl == "Expiration Date" and isinstance(val, list) and not expiration_date:
                            expiration_date = val[0] if val else ""
                        elif lbl == "Status" and isinstance(val, list) and not status:
                            status = val[0] if val else ""
                        elif lbl == "Credential" and isinstance(val, list):
                            if len(val) >= 1 and not license_num: license_num = val[0]
                            if len(val) >= 2: cred_type = val[1]

    # Parse city_state_zip e.g. "Lynn, Massachusetts 01902" or "Providence, Rhode Island 02903"
    if city_state_zip:
        parts = city_state_zip.split(",")
        if len(parts) >= 2:
            city = parts[0].strip()
            rest = parts[1].strip().split()
            if len(rest) >= 2:
                zip_code = rest[-1]
                state = " ".join(rest[:-1])
            elif len(rest) == 1:
                state = rest[0]
        else:
            city = city_state_zip

    # If business_name is empty, fall back to qualifier_name or title
    if not business_name:
        business_name = qualifier_name

    return {
        "InternalId": cid,
        "RecordNumber": record_num,
        "LicenseNumber": license_num,
        "CredentialType": cred_type,
        "Board": "REAL ESTATE",
        "BusinessName": business_name,
        "BrokerQualifierName": qualifier_name,
        "Status": status,
        "InitialCredentialDate": initial_date,
        "ExpirationDate": expiration_date,
        "AddressLine1": addr1,
        "AddressLine2": addr2,
        "City": city,
        "State": state,
        "ZipCode": zip_code,
        "CityStateZipRaw": city_state_zip,
        "CountyCountryRaw": country_county,
        "RawEntityType": entity_type
    }

def main():
    token_holder = {"token": get_auth_token()}
    print(f"Auth token obtained: {token_holder['token'][:10]}...")

    # 1. Fetch all Real Estate Corporation search items (658 records)
    corp_items = fetch_all_for_type(token_holder, "Real Estate Corporation")

    # Save raw corporation search results JSON
    raw_corp_json = os.path.join(OUTPUT_DIR, "Rhode_Island_Corporations_Search_Raw_20261012.json")
    with open(raw_corp_json, "w", encoding="utf-8") as f:
        json.dump(corp_items, f, indent=2)
    print(f"Saved {len(corp_items)} raw corporation items to {raw_corp_json}")

    # 2. Fetch full details for all 658 corporations concurrently
    print(f"Fetching detailed address & business info for all {len(corp_items)} corporations...")
    detailed_entities = []
    unresolved = []
    gap_path = os.path.join(OUTPUT_DIR, "Rhode_Island_Corporations_Unresolved.json")
    with ThreadPoolExecutor(max_workers=12) as executor:
        futures = {executor.submit(fetch_entity_detail, token_holder, item): item for item in corp_items}
        count = 0
        for fut in as_completed(futures):
            item, det, gap = fut.result()
            if gap is None:
                detailed_entities.append(parse_entity_record(item, det))
            else:
                unresolved.append(gap)
                with open(gap_path + ".tmp", "w", encoding="utf-8") as f:
                    json.dump(unresolved, f, indent=2)
                os.replace(gap_path + ".tmp", gap_path)
                print(f"Corporation {gap['InternalId']} unresolved; collection continues.")
            count += 1
            if count % 100 == 0 or count == len(corp_items):
                print(f"  Processed {count}/{len(corp_items)} entity details...")

    # Sort deterministically by LicenseNumber
    detailed_entities.sort(key=lambda x: x["LicenseNumber"])

    # Save detailed JSON and CSV
    suffix = "_PARTIAL" if unresolved else ""
    if not unresolved and os.path.exists(gap_path):
        os.unlink(gap_path)
    det_json_path = os.path.join(OUTPUT_DIR, f"Rhode_Island_Real_Estate_Corporations_Detailed_20261012{suffix}.json")
    with open(det_json_path, "w", encoding="utf-8") as f:
        json.dump(detailed_entities, f, indent=2)

    det_csv_path = os.path.join(OUTPUT_DIR, f"Rhode_Island_{'Partial' if unresolved else 'Full'}_Captured_Business_Entities_20261012.csv")
    fieldnames = [
        "InternalId", "RecordNumber", "LicenseNumber", "CredentialType", "Board",
        "BusinessName", "BrokerQualifierName", "Status", "InitialCredentialDate",
        "ExpirationDate", "AddressLine1", "AddressLine2", "City", "State",
        "ZipCode", "CityStateZipRaw", "CountyCountryRaw", "RawEntityType"
    ]
    with open(det_csv_path, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=fieldnames)
        writer.writeheader()
        writer.writerows(detailed_entities)
    print(f"Saved {len(detailed_entities)} detailed business entities to {det_csv_path}")

    # Also save the exact Active subset CSV
    active_entities = [e for e in detailed_entities if e["Status"] == "ACTIVE"]
    active_csv_path = os.path.join(OUTPUT_DIR, f"Rhode_Island_Exact_Active_Entities_20261012{suffix}.csv")
    with open(active_csv_path, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=fieldnames)
        writer.writeheader()
        writer.writerows(active_entities)
    print(f"Saved {len(active_entities)} exact active business entities to {active_csv_path}")

    # 3. Fetch all Brokers (7,006) and Salespersons (22,009)
    print("\nExtracting all individual Real Estate Brokers (7,006)...")
    brokers = fetch_all_for_type(token_holder, "Real Estate Broker")

    print("\nExtracting all individual Real Estate Salespersons (22,009)...")
    salespersons = fetch_all_for_type(token_holder, "Real Estate Salesperson")

    # Standardize individual licensees
    all_licensees = []
    for item in brokers + salespersons:
        cid = item.get("id") or ""
        full_name = (item.get("title") or "").strip()
        cred_type = ""
        license_num = ""
        status = ""
        exp_date = ""
        record_num = ""
        firm_affiliation = ""
        addr_line = ""
        city_state_zip = ""

        for d in item.get("details", []):
            lbl = d.get("label") or ""
            vals = d.get("values", [])
            if "Credential Details" in lbl and vals:
                if len(vals) >= 1: cred_type = vals[0]
                if len(vals) >= 2: license_num = vals[1]
                if len(vals) >= 3: status = vals[2]
                if len(vals) >= 4: exp_date = vals[3]
                if len(vals) >= 5: record_num = vals[4]
            elif "Contact Information" in lbl and vals:
                if len(vals) >= 1: firm_affiliation = vals[0] or ""
                if len(vals) >= 2: addr_line = vals[1] or ""
                if len(vals) >= 4: city_state_zip = vals[3] or ""

        city = ""
        state = ""
        zip_code = ""
        if city_state_zip:
            parts = city_state_zip.split(",")
            if len(parts) >= 2:
                city = parts[0].strip()
                rest = parts[1].strip().split()
                if len(rest) >= 2:
                    zip_code = rest[-1]
                    state = " ".join(rest[:-1])
                elif len(rest) == 1:
                    state = rest[0]
            else:
                city = city_state_zip

        all_licensees.append({
            "InternalId": cid,
            "RecordNumber": record_num,
            "LicenseNumber": license_num,
            "CredentialType": cred_type,
            "Board": "REAL ESTATE",
            "FullName": full_name,
            "FirmAffiliation": firm_affiliation,
            "Status": status,
            "ExpirationDate": exp_date,
            "AddressLine": addr_line,
            "City": city,
            "State": state,
            "ZipCode": zip_code,
            "CityStateZipRaw": city_state_zip
        })

    all_licensees.sort(key=lambda x: (x["CredentialType"], x["LicenseNumber"]))

    lic_csv_path = os.path.join(OUTPUT_DIR, "Rhode_Island_Full_Captured_Licensees_20261012.csv")
    lic_fieldnames = [
        "InternalId", "RecordNumber", "LicenseNumber", "CredentialType", "Board",
        "FullName", "FirmAffiliation", "Status", "ExpirationDate", "AddressLine",
        "City", "State", "ZipCode", "CityStateZipRaw"
    ]
    with open(lic_csv_path, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=lic_fieldnames)
        writer.writeheader()
        writer.writerows(all_licensees)
    print(f"Saved {len(all_licensees)} individual licensees to {lic_csv_path}")

    # Create 20-sample development file
    sample_entities = []
    if len(active_entities) >= 20:
        step = len(active_entities) / 20.0
        for i in range(20):
            idx = int(i * step)
            sample_entities.append(active_entities[idx])
    else:
        sample_entities = active_entities

    sample_csv_path = os.path.join(OUTPUT_DIR, "Rhode_Island_Active_Entity_Development_Sample_20261012.csv")
    with open(sample_csv_path, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=fieldnames)
        writer.writeheader()
        writer.writerows(sample_entities)
    print(f"Saved {len(sample_entities)} development samples to {sample_csv_path}")

if __name__ == "__main__":
    main()
