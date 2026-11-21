"""Resume validated NCREC prefix detail captures; never import or publish."""

import argparse
import contextlib
import http.client
import os
import socket
import string
import time
import traceback
import urllib.error
from pathlib import Path

from collect_ncrec_ascii_partitions import collect_partition
from collect_ncrec_broker_details import is_transient_url_error, main as collect_details


@contextlib.contextmanager
def queue_lease(path):
    with path.open("a+b") as lock:
        lock.seek(0, os.SEEK_END)
        if lock.tell() == 0:
            lock.write(b"0")
            lock.flush()
        lock.seek(0)
        if os.name == "nt":
            import msvcrt
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            try:
                yield
            finally:
                lock.seek(0)
                msvcrt.locking(lock.fileno(), msvcrt.LK_UNLCK, 1)
        else:
            import fcntl
            fcntl.flock(lock.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
            try:
                yield
            finally:
                fcntl.flock(lock.fileno(), fcntl.LOCK_UN)


def collect_with_recovery(arguments):
    recovery = 0
    while True:
        try:
            return collect_details(arguments)
        except urllib.error.HTTPError as error:
            retry_after = error.headers.get("Retry-After")
            if (error.code not in (408, 429, 500, 502, 503, 504)
                    or (retry_after is not None and
                        (not retry_after.isdigit() or int(retry_after) > 3600))):
                raise
            minimum_delay = int(retry_after) if retry_after is not None else 0
        except urllib.error.URLError as error:
            if not is_transient_url_error(error):
                raise
            print(f"Detail queue connection recovery after: {error.reason}", flush=True)
            minimum_delay = 0
        except (ConnectionError, TimeoutError, socket.timeout, http.client.IncompleteRead) as error:
            print(f"Detail queue network recovery after: {error}", flush=True)
            minimum_delay = 0
        delay = max(minimum_delay, min(120 * (2 ** min(recovery, 3)), 900))
        recovery += 1
        print(f"Transient detail queue failure; retry {recovery} scheduled in {delay}s.", flush=True)
        time.sleep(delay)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("listings", type=Path)
    parser.add_argument("details", type=Path)
    parser.add_argument("--kind", choices=("broker", "firm"), default="broker")
    parser.add_argument("--prior-z", type=Path, help="Reuse a previously captured Z detail archive")
    args = parser.parse_args(argv)
    if args.prior_z and args.kind != "broker":
        parser.error("--prior-z is only for the existing broker capture")
    args.details.mkdir(parents=True, exist_ok=True)
    with queue_lease(args.details / "queue.lock"):
        with (args.details / "detail-queue.log").open("a", encoding="utf-8", buffering=1) as log:
            with contextlib.redirect_stdout(log), contextlib.redirect_stderr(log):
                try:
                    prefixes = string.ascii_uppercase + (string.digits if args.kind == "firm" else "")
                    unresolved = 0
                    for prefix in prefixes:
                        listing = args.listings / (prefix + ".response")
                        manifest = listing.with_name(listing.name + ".json")
                        if not listing.is_file() or not manifest.is_file():
                            raise FileNotFoundError(f"Missing listing evidence for {prefix}")
                        collect_partition(args.listings, prefix, args.kind)
                        archive = args.prior_z if prefix == "Z" and args.prior_z else args.details / prefix
                        print(f"Starting {args.kind} {prefix} details; listing coverage unverified.", flush=True)
                        gaps = collect_with_recovery([str(listing), str(archive), "--kind", args.kind]) or 0
                        unresolved += gaps
                        print(f"Finished {args.kind} {prefix} pass; unresolved={gaps}.", flush=True)
                    if unresolved:
                        print(f"INCOMPLETE: {unresolved} unresolved discrepancies; not a complete capture.",
                              flush=True)
                        return 2
                    print("Detail queue complete; fresh reconciliation and coverage verification remain required.",
                          flush=True)
                except Exception:
                    traceback.print_exc()
                    raise


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except urllib.error.HTTPError as error:
        retry_after = error.headers.get("Retry-After")
        if (error.code in (408, 429, 500, 502, 503, 504)
                and (retry_after is None or retry_after.isdigit() and int(retry_after) <= 3600)):
            raise SystemExit(75)
        raise
    except urllib.error.URLError as error:
        if is_transient_url_error(error):
            raise SystemExit(75)
        raise
    except (ConnectionError, TimeoutError, socket.timeout, http.client.IncompleteRead):
        raise SystemExit(75)
