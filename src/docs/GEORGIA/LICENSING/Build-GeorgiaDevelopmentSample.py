"""Build Georgia Atlanta firm/broker development sample CSVs from the captured GREC portal JSON.

Sources (already captured 2026-09-20 from the free GREC "Find a Real Estate Agent" /
"Account/Search" and "Account/ViewHistoryCertification" public portal, no login/bypass):
  TXTs/GA GREC Atlanta Company Broker Capture 01.json   (status, renewalDue, phone, email, DBA, activeAgents, brokerLicense)
  TXTs/GA GREC Atlanta Certification Details 01.json    (address of record, organization type, original license date)

Output (mirrors the North Carolina / Massachusetts / New Hampshire campaign-cohort pattern):
  XLXS/Georgia_Atlanta_Firm_Development_Sample_20261013.csv
  XLXS/Georgia_Atlanta_Broker_Development_Sample_20261013.csv
"""
import csv
import json
from pathlib import Path

root = Path(__file__).resolve().parent
txts = root / "TXTs"
xlxs = root / "XLXS"
xlxs.mkdir(exist_ok=True)

with open(txts / "GA GREC Atlanta Company Broker Capture 01.json", encoding="utf-8") as f:
    capture = json.load(f)
with open(txts / "GA GREC Atlanta Certification Details 01.json", encoding="utf-8") as f:
    cert = json.load(f)

cert_firms = {row["license"]: row for row in cert["firms"]}
cert_brokers = {row["license"]: row for row in cert["brokers"]}

firm_path = xlxs / "Georgia_Atlanta_Firm_Development_Sample_20261013.csv"
with open(firm_path, "w", newline="", encoding="utf-8") as f:
    w = csv.writer(f)
    w.writerow([
        "LicenseNumber", "EntityName", "DBA", "Status", "QueryCity", "RenewalDue",
        "BusinessPhone", "BusinessEmail", "ActiveAgents", "QualifyingBrokerLicense",
        "OrganizationType", "OriginalLicenseDate", "AddressOfRecord", "SourceAsOfDate", "OfficialSourceUrl",
    ])
    for row in capture["firms"]:
        c = cert_firms.get(row["license"], {})
        w.writerow([
            row["license"], row["name"], row.get("dba", ""), row["status"], row["city"],
            row.get("renewalDue", ""), row.get("phone", ""), row.get("email", ""),
            row.get("activeAgents", ""), row.get("brokerLicense") or "",
            c.get("organizationType", ""), c.get("originalLicenseDate", ""),
            c.get("addressOfRecord", ""), capture.get("capturedAt") or cert.get("capturedAt", "2026-09-20"),
            capture["source"],
        ])

broker_path = xlxs / "Georgia_Atlanta_Broker_Development_Sample_20261013.csv"
with open(broker_path, "w", newline="", encoding="utf-8") as f:
    w = csv.writer(f)
    w.writerow([
        "LicenseNumber", "Name", "Type", "Status", "RenewalDue",
        "OriginalLicenseDate", "QualifyingFirms", "SourceAsOfDate", "OfficialSourceUrl",
    ])
    for row in capture["brokers"]:
        c = cert_brokers.get(row["license"], {})
        firms = "; ".join(f"{ff['name']} ({ff['role']})" for ff in row.get("firms", []))
        w.writerow([
            row["license"], row["name"], row["type"], row["status"], row.get("renewalDue", ""),
            c.get("originalLicenseDate", ""), firms, cert.get("capturedAt", "2026-09-20"), cert["source"],
        ])

print(f"Wrote {firm_path} and {broker_path}")
print(f"Firms: {len(capture['firms'])}, Brokers: {len(capture['brokers'])}")
