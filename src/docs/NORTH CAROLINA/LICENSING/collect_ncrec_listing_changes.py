"""Capture details for newly listed or renamed brokers without modifying an existing campaign."""

import argparse
import http.client
import json
import math
import shutil
import socket
import time
import urllib.error
import urllib.request
from pathlib import Path

from collect_ncrec_broker_details import (
    MIN_FREE, SourceOnlyRedirect, fetch_validated_detail, is_transient_url_error, validate_saved, write_atomic,
)
from collect_ncrec_detail_queue import queue_lease
from reconcile_ncrec_listings import reconcile


def capture_with_recovery(opener, record, folder):
    for recovery in range(7):
        minimum_delay = 0
        try:
            return fetch_validated_detail(opener, record, folder, "broker")
        except urllib.error.HTTPError as error:
            retry_after = error.headers.get("Retry-After")
            if (error.code not in (408, 429, 500, 502, 503, 504)
                    or (retry_after is not None and
                        (not retry_after.isdigit() or int(retry_after) > 3600))
                    or recovery == 6):
                raise
            minimum_delay = int(retry_after) if retry_after is not None else 0
        except urllib.error.URLError as error:
            if not is_transient_url_error(error) or recovery == 6:
                raise
        except (ConnectionError, TimeoutError, socket.timeout, http.client.IncompleteRead):
            if recovery == 6:
                raise
        delay = max(minimum_delay, min(120 * (2 ** recovery), 900))
        print(f"Transient listing-change detail failure for {record['licenseNumber']}; "
              f"retrying in {delay}s.", flush=True)
        time.sleep(delay)
    raise RuntimeError("Listing-change detail recovery unexpectedly exhausted")


def collect_changes(baseline, current, archive, delay=5):
    if not math.isfinite(delay) or delay < 5:
        raise ValueError("A delay of at least five seconds is required")
    archive.mkdir(parents=True, exist_ok=True)
    with queue_lease(archive / "queue.lock"):
        report_path = archive / "listing-reconciliation.json"
        if not report_path.exists() and any(path.name != "queue.lock" for path in archive.iterdir()):
            raise ValueError("A new change archive must be empty")
        result = reconcile(baseline, current)
        if report_path.exists():
            if json.loads(report_path.read_text(encoding="utf-8")) != result:
                raise ValueError("Archive belongs to a different listing comparison")
        else:
            write_atomic(report_path, result)
        targets = result["new"] + [entry["current"] for entry in result["changedNames"]]
        opener = urllib.request.build_opener(SourceOnlyRedirect())
        unresolved = 0
        consecutive_unresolved = 0
        for record in targets:
            folder = archive / "details-by-prefix" / record["prefix"]
            folder.mkdir(parents=True, exist_ok=True)
            path = folder / (record["licenseNumber"] + ".json")
            if path.exists():
                validate_saved(path, record)
                continue
            if shutil.disk_usage(folder).free < MIN_FREE:
                raise OSError("Less than 5 GiB free; retained checkpoints and stopped")
            saved = capture_with_recovery(opener, record, folder)
            if saved is None:
                unresolved += 1
                consecutive_unresolved += 1
                if consecutive_unresolved >= 3:
                    cooldown = min(120 * (2 ** min(consecutive_unresolved - 3, 3)), 900)
                    print(f"{consecutive_unresolved} consecutive unresolved details; "
                          f"cooling down for {cooldown}s.", flush=True)
                    time.sleep(cooldown)
            else:
                consecutive_unresolved = 0
                write_atomic(path, saved)
                validate_saved(path, record)
                print(f"Captured listing change {record['licenseNumber']}.", flush=True)
            time.sleep(delay)
        print(f"Listing change pass: {len(targets)} targets, {unresolved} unresolved. "
              "Unchanged names may still have changed details; statewide coverage is unverified.", flush=True)
        return unresolved


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("current", type=Path)
    parser.add_argument("archive", type=Path)
    parser.add_argument("--delay", type=float, default=5)
    args = parser.parse_args()
    return 2 if collect_changes(args.baseline, args.current, args.archive, args.delay) else 0


if __name__ == "__main__":
    raise SystemExit(main())
