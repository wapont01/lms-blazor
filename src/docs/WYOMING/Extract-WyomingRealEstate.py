#!/usr/bin/env python3
"""
Wyoming Real Estate Licensing Data Extractor
Extracts all Real Estate Brokerage Entities (Firms), Individual Licensees
(Responsible Brokers, Associate Brokers, Salespersons, Appraisers), and Appraisal
Management Companies (AMCs) directly from the Wyoming Real Estate Commission (WREC)
REST API at ws.wyrec.org.
"""

import urllib.request
import json
import ssl
import time
import os
import csv
import hashlib

API_URL = "https://ws.wyrec.org/api/Provider/IndividualProviderVerifySearchWithPage"
OUTPUT_DIR = r"C:\Users\LENOVO\lms-blazor\src\docs\WYOMING\XLXS"
TXTS_DIR = r"C:\Users\LENOVO\lms-blazor\src\docs\WYOMING\TXTS"

os.makedirs(OUTPUT_DIR, exist_ok=True)
os.makedirs(TXTS_DIR, exist_ok=True)

ctx = ssl.create_default_context()
HEADERS = {
    "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64)",
    "Content-Type": "application/json",
    "Accept": "application/json, text/plain, */*"
}

def fetch_wyrec(search_payload, page_size=1000):
    url = f"{API_URL}?PageNumber=1&NoOfRecords={page_size}&ShowAllRecords=true&Source=WYREALESTATE"
    req = urllib.request.Request(
        url,
        data=json.dumps(search_payload).encode("utf-8"),
        headers=HEADERS,
        method="POST"
    )
    with urllib.request.urlopen(req, context=ctx, timeout=60) as r:
        data = json.loads(r.read().decode("utf-8"))
        return data.get("IndividualProviderVerifySearchList", [])

def compute_sha256(filepath):
    h = hashlib.sha256()
    with open(filepath, "rb") as f:
        while chunk := f.read(65536):
            h.update(chunk)
    return h.hexdigest().upper()

def main():
    print("=" * 60)
    print("Wyoming Real Estate Commission Data Extraction")
    print("=" * 60)

    # 1. Extract Brokerage Firms (ProviderTypeId = 2)
    print("\n[1/3] Extracting Real Estate Brokerage Firms...")
    firms_payload = {
        "LastName": "", "FirstName": "", "LicenseNumber": "",
        "IsIndividualSearch": False, "IsFirmSearch": True,
        "State": "", "Zip": "", "LicenseTypeId": "",
        "CorporationName": "", "City": "", "StreetAddress": "",
        "ProviderTypeId": "2",
        "SortOrder": "asc", "SortType": "LicenseNumber",
        "RemoveRelationshipsForLicenseTypes": []
    }
    t0 = time.time()
    firms_raw = fetch_wyrec(firms_payload, page_size=1000)
    print(f"  Captured {len(firms_raw)} firm records in {time.time() - t0:.2f}s")

    raw_firms_file = os.path.join(OUTPUT_DIR, "Wyoming_Firms_Search_Raw_20261012.json")
    with open(raw_firms_file, "w", encoding="utf-8") as f:
        json.dump(firms_raw, f, indent=2)
    print(f"  Saved raw JSON: {raw_firms_file}")

    # 2. Extract Individual Licensees
    print("\n[2/3] Extracting Individual Licensees (Brokers, Salespersons, Appraisers)...")
    indiv_payload = {
        "LastName": "", "FirstName": "", "LicenseNumber": "",
        "IsIndividualSearch": True, "IsFirmSearch": False,
        "State": "", "Zip": "", "LicenseTypeId": "",
        "CorporationName": "", "City": "", "StreetAddress": "",
        "ProviderTypeId": "",
        "SortOrder": "asc", "SortType": "LicenseNumber",
        "RemoveRelationshipsForLicenseTypes": []
    }
    t0 = time.time()
    indiv_raw = fetch_wyrec(indiv_payload, page_size=6000)
    print(f"  Captured {len(indiv_raw)} individual licensee records in {time.time() - t0:.2f}s")

    raw_indiv_file = os.path.join(OUTPUT_DIR, "Wyoming_Individuals_Search_Raw_20261012.json")
    with open(raw_indiv_file, "w", encoding="utf-8") as f:
        json.dump(indiv_raw, f, indent=2)
    print(f"  Saved raw JSON: {raw_indiv_file}")

    # 3. Extract Appraisal Management Companies (AMCs)
    print("\n[3/3] Extracting Appraisal Management Companies (AMCs)...")
    amc_payload = {
        "LastName": "", "FirstName": "", "LicenseNumber": "",
        "IsIndividualSearch": False, "IsFirmSearch": True,
        "State": "", "Zip": "", "LicenseTypeId": "",
        "CorporationName": "", "City": "", "StreetAddress": "",
        "ProviderTypeId": "1",
        "SortOrder": "asc", "SortType": "LicenseNumber",
        "RemoveRelationshipsForLicenseTypes": []
    }
    t0 = time.time()
    amc_raw = fetch_wyrec(amc_payload, page_size=500)
    print(f"  Captured {len(amc_raw)} AMC records in {time.time() - t0:.2f}s")

    raw_amc_file = os.path.join(OUTPUT_DIR, "Wyoming_AMC_Search_Raw_20261012.json")
    with open(raw_amc_file, "w", encoding="utf-8") as f:
        json.dump(amc_raw, f, indent=2)
    print(f"  Saved raw JSON: {raw_amc_file}")

    # 4. Standardize Full Business Entities CSV
    print("\nStandardizing Business Entities CSV...")
    full_entities_file = os.path.join(OUTPUT_DIR, "Wyoming_Full_Captured_Business_Entities_20261012.csv")
    exact_active_file = os.path.join(OUTPUT_DIR, "Wyoming_Exact_Active_Entities_20261012.csv")
    sample_file = os.path.join(OUTPUT_DIR, "Wyoming_Active_Entity_Development_Sample_20261012.csv")

    entity_fieldnames = [
        "LicenseNumber", "EntityName", "TradeName", "LicenseType", "Status",
        "ResponsibleBrokerName", "ResponsibleBrokerLicenseNumber",
        "ResponsibleBrokerEmail", "ResponsibleBrokerPhone",
        "CompanyEmail", "CompanyPhone", "AddressLine1", "AddressLine2",
        "City", "State", "ZipCode", "EffectiveDate", "ExpirationDate",
        "OriginalLicenseDate", "ProviderId", "IndividualId",
        "AssociatedLicenseeCount"
    ]

    entity_rows = []
    active_rows = []
    relationships = []

    for firm in firms_raw:
        lic_num = (firm.get("LicenseNumber") or "").strip()
        name = (firm.get("CorporationName") or "").strip()
        status = (firm.get("LicenseStatusTypeName") or "").strip()
        lic_type = (firm.get("LicenseTypeName") or "").strip()
        email = (firm.get("ContactEmail") or "").strip()
        phone = (firm.get("Contact") or "").strip()
        addr1 = (firm.get("Address1") or "").strip()
        addr2 = (firm.get("Address2") or "").strip()
        city = (firm.get("City") or "").strip()
        state = (firm.get("State") or "").strip()
        zip_code = (firm.get("Zip") or "").strip()
        eff_date = (firm.get("LicenseEffectiveDate") or "").strip()
        exp_date = (firm.get("LicenseExpirationDate") or "").strip()
        orig_date = (firm.get("OriginalLicenseDate") or "").strip()
        prov_id = str(firm.get("ProviderId") or "")
        indiv_id = str(firm.get("IndividualId") or "")

        rel_list = firm.get("EntityRelationList") or []
        resp_broker_name = ""
        resp_broker_lic = ""
        resp_broker_email = ""
        resp_broker_phone = ""

        for rel in rel_list:
            is_resp = rel.get("Responsible") is True
            first = (rel.get("IndividualFirstName") or "").strip()
            last = (rel.get("IndividualLastName") or "").strip()
            indiv_lic = (rel.get("IndividualLicenseNumber") or "").strip()
            rel_email = (rel.get("EmailAddress") or "").strip()
            rel_phone = (rel.get("CellPhone") or rel.get("CompanyPhone") or "").strip()

            if is_resp and not resp_broker_name:
                resp_broker_name = f"{first} {last}".strip()
                resp_broker_lic = indiv_lic
                resp_broker_email = rel_email
                resp_broker_phone = rel_phone

            relationships.append({
                "FirmLicenseNumber": lic_num,
                "FirmName": name,
                "IndividualLicenseNumber": indiv_lic,
                "IndividualFirstName": first,
                "IndividualLastName": last,
                "IndividualFullName": f"{first} {last}".strip(),
                "IsResponsible": "True" if is_resp else "False",
                "EntityRelationTypeId": str(rel.get("EntityRelationTypeId") or ""),
                "FirmEmail": (rel.get("CompanyEmail") or email).strip(),
                "IndividualEmail": rel_email,
                "FirmPhone": (rel.get("CompanyPhone") or phone).strip(),
                "IndividualPhone": rel_phone,
                "StreetAddress": (rel.get("StreetLine1") or "").strip(),
                "City": (rel.get("City") or "").strip(),
                "State": (rel.get("StateCode") or "").strip(),
                "Zip": (rel.get("Zip") or "").strip()
            })

        row = {
            "LicenseNumber": lic_num,
            "EntityName": name,
            "TradeName": "",
            "LicenseType": lic_type,
            "Status": status,
            "ResponsibleBrokerName": resp_broker_name,
            "ResponsibleBrokerLicenseNumber": resp_broker_lic,
            "ResponsibleBrokerEmail": resp_broker_email,
            "ResponsibleBrokerPhone": resp_broker_phone,
            "CompanyEmail": email,
            "CompanyPhone": phone,
            "AddressLine1": addr1,
            "AddressLine2": addr2,
            "City": city,
            "State": state,
            "ZipCode": zip_code,
            "EffectiveDate": eff_date,
            "ExpirationDate": exp_date,
            "OriginalLicenseDate": orig_date,
            "ProviderId": prov_id,
            "IndividualId": indiv_id,
            "AssociatedLicenseeCount": len(rel_list)
        }
        entity_rows.append(row)
        if status.upper() == "ACTIVE":
            active_rows.append(row)

    with open(full_entities_file, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=entity_fieldnames)
        writer.writeheader()
        writer.writerows(entity_rows)
    print(f"  Saved full entities CSV: {full_entities_file} ({len(entity_rows)} rows)")

    with open(exact_active_file, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=entity_fieldnames)
        writer.writeheader()
        writer.writerows(active_rows)
    print(f"  Saved exact active entities CSV: {exact_active_file} ({len(active_rows)} rows)")

    # 20 Development Sample Rows
    step = len(active_rows) / 20.0
    sample_rows = [active_rows[int(i * step)] for i in range(20)]
    with open(sample_file, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=entity_fieldnames)
        writer.writeheader()
        writer.writerows(sample_rows)
    print(f"  Saved development sample CSV: {sample_file} ({len(sample_rows)} rows)")

    # 5. Standardize Full Individual Licensees CSV
    print("\nStandardizing Individual Licensees CSV...")
    indiv_file = os.path.join(OUTPUT_DIR, "Wyoming_Full_Captured_Licensees_20261012.csv")
    indiv_fieldnames = [
        "LicenseNumber", "FirstName", "MiddleName", "LastName", "FullName",
        "LicenseType", "Status", "ContactEmail", "ContactPhone",
        "EmployerName", "EmployerLicenseNumber", "EmployerEmail",
        "AddressLine1", "City", "State", "ZipCode",
        "EffectiveDate", "ExpirationDate", "OriginalLicenseDate",
        "IndividualId", "IsResponsibleBroker"
    ]

    indiv_rows = []
    for p in indiv_raw:
        lic_num = (p.get("LicenseNumber") or "").strip()
        first = (p.get("FirstName") or "").strip()
        middle = (p.get("MiddleName") or "").strip()
        last = (p.get("LastName") or "").strip()
        full_name = f"{first} {middle} {last}".replace("  ", " ").strip() if middle else f"{first} {last}".strip()
        lic_type = (p.get("LicenseTypeName") or "").strip()
        status = (p.get("LicenseStatusTypeName") or "").strip()
        email = (p.get("ContactEmail") or "").strip()
        phone = (p.get("Contact") or "").strip()
        addr1 = (p.get("Address1") or "").strip()
        city = (p.get("City") or "").strip()
        state = (p.get("State") or "").strip()
        zip_code = (p.get("Zip") or "").strip()
        eff_date = (p.get("LicenseEffectiveDate") or "").strip()
        exp_date = (p.get("LicenseExpirationDate") or "").strip()
        orig_date = (p.get("OriginalLicenseDate") or "").strip()
        indiv_id = str(p.get("IndividualId") or "")

        rel_list = p.get("EntityRelationList") or []
        emp_name = ""
        emp_lic = ""
        emp_email = ""
        is_resp = False
        if rel_list:
            emp_name = (rel_list[0].get("EmployerName") or "").strip()
            emp_lic = (rel_list[0].get("LicenseNumber") or "").strip()
            emp_email = (rel_list[0].get("CompanyEmail") or "").strip()
            is_resp = rel_list[0].get("Responsible") is True

        indiv_rows.append({
            "LicenseNumber": lic_num,
            "FirstName": first,
            "MiddleName": middle,
            "LastName": last,
            "FullName": full_name,
            "LicenseType": lic_type,
            "Status": status,
            "ContactEmail": email,
            "ContactPhone": phone,
            "EmployerName": emp_name,
            "EmployerLicenseNumber": emp_lic,
            "EmployerEmail": emp_email,
            "AddressLine1": addr1,
            "City": city,
            "State": state,
            "ZipCode": zip_code,
            "EffectiveDate": eff_date,
            "ExpirationDate": exp_date,
            "OriginalLicenseDate": orig_date,
            "IndividualId": indiv_id,
            "IsResponsibleBroker": "True" if is_resp else "False"
        })

    with open(indiv_file, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=indiv_fieldnames)
        writer.writeheader()
        writer.writerows(indiv_rows)
    print(f"  Saved individual licensees CSV: {indiv_file} ({len(indiv_rows)} rows)")

    # 6. Standardize Relationships CSV
    print("\nStandardizing Published Relationships CSV...")
    rel_file = os.path.join(OUTPUT_DIR, "Wyoming_Published_Broker_Relationships_20261012.csv")
    rel_fieldnames = [
        "FirmLicenseNumber", "FirmName", "IndividualLicenseNumber",
        "IndividualFirstName", "IndividualLastName", "IndividualFullName",
        "IsResponsible", "EntityRelationTypeId", "FirmEmail",
        "IndividualEmail", "FirmPhone", "IndividualPhone",
        "StreetAddress", "City", "State", "Zip"
    ]
    with open(rel_file, "w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=rel_fieldnames)
        writer.writeheader()
        writer.writerows(relationships)
    print(f"  Saved published relationships CSV: {rel_file} ({len(relationships)} rows)")

    # 7. Compute Hashes and Build Manifest
    print("\nComputing SHA-256 Hashes and Generating Manifest...")
    manifest_files = [
        ("Wyoming_Firms_Search_Raw_20261012.json", len(firms_raw)),
        ("Wyoming_Individuals_Search_Raw_20261012.json", len(indiv_raw)),
        ("Wyoming_AMC_Search_Raw_20261012.json", len(amc_raw)),
        ("Wyoming_Full_Captured_Business_Entities_20261012.csv", len(entity_rows)),
        ("Wyoming_Exact_Active_Entities_20261012.csv", len(active_rows)),
        ("Wyoming_Active_Entity_Development_Sample_20261012.csv", len(sample_rows)),
        ("Wyoming_Full_Captured_Licensees_20261012.csv", len(indiv_rows)),
        ("Wyoming_Published_Broker_Relationships_20261012.csv", len(relationships))
    ]

    manifest_entries = []
    for filename, count in manifest_files:
        filepath = os.path.join(OUTPUT_DIR, filename)
        sha = compute_sha256(filepath)
        size = os.path.getsize(filepath)
        manifest_entries.append({
            "name": filename,
            "recordCount": count,
            "byteLength": size,
            "sha256": sha
        })
        print(f"  {filename}: {count} records, {size:,} bytes, SHA256: {sha}")

    manifest = {
        "jurisdiction": "Wyoming",
        "stateCode": "WY",
        "agency": "Wyoming Real Estate Commission (WREC)",
        "sourcePortal": "https://online.wyrec.org/#/verifylicense",
        "apiEndpoint": "https://ws.wyrec.org/api/Provider/IndividualProviderVerifySearchWithPage",
        "asOfDate": "2026-10-12",
        "summary": {
            "totalCapturedFirms": len(firms_raw),
            "exactActiveFirms": len(active_rows),
            "totalCapturedIndividualLicensees": len(indiv_raw),
            "totalCapturedAMCs": len(amc_raw),
            "totalPublishedRelationships": len(relationships),
            "developmentSampleCount": len(sample_rows)
        },
        "artifacts": manifest_entries
    }

    manifest_path = os.path.join(OUTPUT_DIR, "Wyoming_Development_Data_20261012.json")
    with open(manifest_path, "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)
    print(f"\nManifest saved: {manifest_path}")

    print("\n" + "=" * 60)
    print("Wyoming Data Extraction and Standardization COMPLETE!")
    print("=" * 60)

if __name__ == "__main__":
    main()
