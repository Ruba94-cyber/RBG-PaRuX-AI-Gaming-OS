#!/usr/bin/env python3
"""Check owner-supplied PaRuX discovery snapshots; never refresh or contact Core.

In one isolated native Windows test session, note the UTC start. Manually perform
the consented broad refresh and make a local copy of model-discovery-candidates.json.
Using an already-authorized local acceptance client, manually call
POST /api/v1/models/discovery/refresh-explicit with {"repositoryIds":["owner/repo"]}
for a DIFFERENT public repository. Save only the response JSON body from that
successful request (not headers, authentication or transport logs), then copy the
catalog again. Do not retry an uncertain request merely to obtain a receipt.
Use the actual candidate keys from the two selections; do not edit the evidence.
Example (one line in PowerShell, replacing all placeholders):

  python tools/validation-runs/verify-trending-retention-evidence.py --configured-for-test --before before.json --after after.json --lookup-receipt lookup.json --trending-key <64-hex-key> --lookup-key <64-hex-key> --started-utc <UTC-time-ending-Z>

Run locally with copies on a fixed disk. Output reveals only hashes and timestamps.
PASS is for saved metadata correspondence only: it is not native provenance,
publisher file verification, measured performance, inference, or AUTO authority.
"""

import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
import unicodedata
from urllib.parse import quote

MAX_CATALOG = 8 * 1024 * 1024
HEX64 = re.compile(r"[0-9a-f]{64}")
REVISION = re.compile(r"[0-9a-f]{40}")
STAMP = re.compile(r"(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.(\d{1,7}))?Z")
PART = re.compile(r"[a-zA-Z0-9](?:[a-zA-Z0-9._-]{0,94}[a-zA-Z0-9])?")


class EvidenceError(ValueError):
    """Fixed diagnostic code only; never output paths or raw evidence."""


def need(condition, reason):
    if not condition:
        raise EvidenceError(reason)


def no_duplicates(pairs):
    result = {}
    seen = set()
    for key, value in pairs:
        folded = key.casefold()
        need(folded not in seen, "duplicate_evidence_field")
        seen.add(folded)
        result[key] = value
    return result


def read_copy(path, maximum):
    # Explicit private copies only, not mapped shares, links, or cloud placeholders.
    p = Path(os.path.abspath(path))
    if os.name == "nt":
        import ctypes
        need(bool(re.fullmatch(r"[a-zA-Z]:\\", p.anchor))
             and ctypes.windll.kernel32.GetDriveTypeW(p.anchor) == 3,
             "fixed_local_evidence_required")
    for item in (p, *p.parents):
        state = item.lstat()
        flags = getattr(state, "st_file_attributes", 0)
        need(not stat.S_ISLNK(state.st_mode) and not flags & 0x00441400,
             "linked_or_offline_evidence")
    need(stat.S_ISREG(p.lstat().st_mode), "regular_evidence_required")
    with p.open("rb") as stream:
        first = os.fstat(stream.fileno())
        need(stat.S_ISREG(first.st_mode) and not getattr(first, "st_file_attributes", 0) & 0x00441400
             and 0 < first.st_size <= maximum, "evidence_size_or_type_refused")
        body = stream.read(maximum + 1)
        last = os.fstat(stream.fileno())
    need(len(body) == first.st_size == last.st_size and first.st_mtime_ns == last.st_mtime_ns,
         "evidence_changed_during_read")
    doc = json.loads(body.decode("utf-8-sig"), object_pairs_hook=no_duplicates,
                     parse_constant=lambda _: need(False, "invalid_evidence_number"))
    need(type(doc) is dict, "invalid_evidence_document")
    return doc, hashlib.sha256(body).hexdigest()


def ticks(value):
    match = STAMP.fullmatch(value) if type(value) is str else None
    need(match is not None, "invalid_evidence_utc")
    base = datetime.fromisoformat(match[1]).replace(tzinfo=timezone.utc)
    relative = base - datetime(1970, 1, 1, tzinfo=timezone.utc)
    return (relative.days * 86400 + relative.seconds) * 10_000_000 + int((match[2] or "").ljust(7, "0"))


def utf16_length(value):
    # Core measures paths with .NET string.Length, not Unicode scalar count.
    return len(value) + sum(ord(character) > 0xFFFF for character in value)


def exact_candidate(catalog, key):
    rows = catalog.get("candidates")
    need(type(rows) is list and 0 < len(rows) <= 1000, "invalid_candidate_set")
    keys = set()
    selected = None
    for row in rows:
        other = row.get("key") if type(row) is dict else None
        need(type(other) is str and HEX64.fullmatch(other) and other not in keys, "duplicate_or_invalid_candidate_key")
        keys.add(other)
        if other == key:
            selected = row
    need(selected is not None, "exact_candidate_not_found")
    repo, rev, file = (selected.get(field) for field in ("repoId", "revision", "repoFilePath"))
    parts = repo.split("/") if type(repo) is str else []
    need(len(parts) == 2 and all(PART.fullmatch(part) and ".." not in part for part in parts)
         and type(rev) is str and REVISION.fullmatch(rev) and type(file) is str
         and 0 < utf16_length(file) <= 512 and file.lower().endswith(".gguf"), "invalid_exact_candidate_identity")
    segments = file.split("/")
    need(len(segments) <= 16 and all(0 < utf16_length(part) <= 240 and part == part.strip() and not part.endswith(".")
         and not any(unicodedata.category(c) in ("Cc", "Cs") or c in '\\:<>"|?*#%' for c in part) for part in segments),
         "invalid_exact_candidate_path")
    expected = hashlib.sha256(f"huggingface\n{repo}\n{rev}\n{file}".encode()).hexdigest()
    pinned_url = f"https://huggingface.co/{repo}/resolve/{rev}/{quote(file)}"
    digest = selected.get("declaredSha256")
    size = selected.get("declaredSizeBytes")
    need(expected == key and selected.get("provider") == "huggingface"
         and type(selected.get("providerAdapterVersion")) is int and selected["providerAdapterVersion"] == 1
         and selected.get("pinnedUrl") == pinned_url
         and selected.get("lifecycle") == "Candidate" and selected.get("disposition") == "active"
         and selected.get("integrityStatus") == "unverified" and selected.get("publicUngatedVerified") is True
         and type(size) is int and 0 < size < (1 << 63)
         and type(digest) is str and HEX64.fullmatch(digest), "candidate_missing_exact_public_pin")
    return selected


def verify(before, after, receipt, trending_key, lookup_key, started, observed_now):
    for doc in before, after:
        need(type(doc.get("schemaVersion")) is int and doc["schemaVersion"] == 1
             and doc.get("broadRefreshFailed", False) is False and doc.get("lastErrorCode") is None,
             "invalid_or_failed_catalog_epoch")
    need(trending_key != lookup_key, "lookup_must_be_unrelated")
    broad = ticks(before.get("lastBroadSuccessUtc"))
    later = ticks(after.get("lastSuccessUtc"))
    need(broad == ticks(after.get("lastBroadSuccessUtc")) == ticks(before.get("lastSuccessUtc"))
         == ticks(before.get("lastAttemptUtc")) and later == ticks(after.get("lastAttemptUtc"))
         and started <= broad < later <= observed_now
         and observed_now - started <= 24 * 3600 * 10_000_000,
         "fresh_ordered_unchanged_broad_epoch_required")
    cap = before.get("capacityLimitedBroadRefreshUtc")
    need(cap == after.get("capacityLimitedBroadRefreshUtc")
         and (cap is None or ticks(cap) == broad), "broad_capacity_evidence_changed")
    after_rows = after.get("candidates")
    need(type(after_rows) is list and type(receipt.get("candidateCount")) is int
         and receipt["candidateCount"] == len(after_rows)
         and receipt.get("outcome") == "refreshed" and receipt.get("errorCode") is None
         and ticks(receipt.get("observedUtc")) == later, "matching_successful_lookup_receipt_required")
    trend_before = exact_candidate(before, trending_key)
    trend_after = exact_candidate(after, trending_key)
    cohorts = trend_before.get("discoveryCohorts")
    need(type(cohorts) is list and cohorts.count("trending") == 1
         and ticks(trend_before.get("lastSeenUtc")) == broad and trend_before == trend_after,
         "exact_trending_candidate_not_retained")
    lookup = exact_candidate(after, lookup_key)
    previous_lookup = next((row for row in before["candidates"] if row["key"] == lookup_key), None)
    need(lookup["repoId"].casefold() != trend_before["repoId"].casefold()
         and ticks(lookup.get("lastSeenUtc")) == later and lookup.get("discoveryCohorts") == []
         and (previous_lookup is None or ticks(previous_lookup.get("lastSeenUtc")) <= broad),
         "no_exact_unrelated_lookup_observation")
    return {
        "broadObservedUtc": before["lastBroadSuccessUtc"], "lookupObservedUtc": receipt["observedUtc"],
        "retainedTrendingCandidateKey": trending_key, "unrelatedLookupCandidateKey": lookup_key,
        "retainedDeclaredSha256": trend_before["declaredSha256"], "retainedDeclaredSizeBytes": trend_before["declaredSizeBytes"],
        "broadCapacityLimited": cap is not None,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--configured-for-test", action="store_true")
    for option in ("before", "after", "lookup-receipt", "trending-key", "lookup-key", "started-utc"):
        parser.add_argument("--" + option)
    args = parser.parse_args()
    result = {"scenario": "trending-retention-through-unrelated-exact-lookup",
              "scope": "owner-supplied-saved-metadata-only", "nativeAcceptance": "NOT RUN"}
    try:
        if not args.configured_for_test or not all((args.before, args.after, args.lookup_receipt,
                                                   args.trending_key, args.lookup_key, args.started_utc)):
            result.update(status="NOT RUN", reason="owner_evidence_not_supplied")
            code = 2
        else:
            need(HEX64.fullmatch(args.trending_key) and HEX64.fullmatch(args.lookup_key), "invalid_expected_candidate_key")
            before, before_hash = read_copy(args.before, MAX_CATALOG)
            after, after_hash = read_copy(args.after, MAX_CATALOG)
            receipt, receipt_hash = read_copy(args.lookup_receipt, 16 * 1024)
            now = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
            result["evidence"] = verify(before, after, receipt, args.trending_key, args.lookup_key,
                                        ticks(args.started_utc), ticks(now))
            result.update(status="PASS", snapshotSha256={"before": before_hash, "after": after_hash,
                                                        "lookupReceipt": receipt_hash})
            code = 0
    except (OSError, ValueError, RecursionError) as error:
        result.update(status="FAIL", reason=str(error) if type(error) is EvidenceError else "unreadable_or_invalid_evidence")
        code = 1
    print(json.dumps(result, indent=2))
    return code


if __name__ == "__main__":
    sys.exit(main())
