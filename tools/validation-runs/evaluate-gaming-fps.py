#!/usr/bin/env python3
"""Evaluate one owner-declared matched PresentMon application-present FPS experiment offline.

Invocation: python tools/validation-runs/evaluate-gaming-fps.py PATH/manifest.json
For a reviewed candidate, supply both --expected-source-commit and
--expected-artifact-sha256 from independent evidence, not from the manifest.
A match checks declarations only; it does not identify what actually ran.
For the physical acceptance procedure, add --physical-acceptance to require
a version-3 manifest with receipt-bound attempts, expected candidate identifiers,
and at least 30 measured seconds in every selected chain, corroborated by
the chain's PresentMon v1 TimeInSeconds column. This is an offline
evidence check, not physical capture or machine/build attestation.
Physical review and draft preparation require an ordinary manifest path
without redirected ancestors so the selected directory owns the evidence.
Use --prepare-manifest with a version-3 draft and both expected identifiers
to fill omitted CSV digests from original receipt-matched captures. The output
is a manifest, not a verdict; keep it next to the draft and run evaluation separately.
Exit (evaluation): 0 all qualifying pairs strictly <2% loss; 1 at least one valid pair fails;
2 invalid or incomplete evidence.
The tool emits JSON on stdout and never captures, uploads, edits, or attests the source files.

Manifest version 1 (every capture repeats its exact declared context; 5–20 pair objects):
{
  "version": 1,
  "source_commit": "<40 hex digits>",
  "parux_artifact_sha256": "<64 hex digits>",
  "pairs": [{
    "id": "run-01",
    "baseline": {
      "path": "runs/base-01.csv", "sha256": "<64 hex digits>", "swap_chain": "0x1234",
      "context": {"scenario": "Game build X, benchmark Y", "hardware": "Exact PC/GPU/OS",
                  "driver": "GPU driver version", "preset": "Ultra", "resolution": "3840x2160",
                  "application": "game.exe", "capture_profile": "presentmon-v1-all-presents"}
    },
    "parux": {"path": "runs/parux-01.csv", "sha256": "<64 hex digits>", "context": {...}}
  }]
}
Manifest version 2 additionally requires presentmon_sha256 and duration_seconds
at the top level, matches each capture to its adjacent original receipt.json,
and checks the selected chain's measured span against the requested duration.
Version 1 remains usable for diagnostics but supplies no capture receipt evidence.
Version 3 adds an owner-declared ordered attempts list. It records uncaptured
pairs and requires alternating run order, without attesting to actual order.

Paths are manifest-relative regular .csv files, not aliases; hashes and file identities cannot
repeat. Receipt-bound comparisons also require distinct original capture run IDs.
Optional swap_chain is per capture, because addresses are not stable across processes.
Use the official PresentMon console's --v1_metrics output with a single target process and
without --exclude_dropped. Capture matching timed benchmark windows after the same warm-up;
baseline means PaRuX absent, parux means PaRuX in the intended Gaming Mode configuration.
Those and other collection conditions are owner declarations, not facts provable by this CSV.

Schema: https://github.com/GameTechDev/PresentMon/blob/main/README-ConsoleApplication.md
Only application-present intervals are counted, not displayed or generated-frame FPS.
P95/P99 present intervals and the longest interval are diagnostic, not part of the FPS gate.
Early/late capture drift uses the selected chain in recorded CSV order, not an attested clock.
The numeric loss is a convenience approximation; each pair also reports its exact loss
ratio (in percent) and how that loss compares with the exclusive limit.
"""
from __future__ import annotations

import argparse
import csv
from decimal import Context, Decimal, localcontext
from fractions import Fraction
import hashlib
import io
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
from statistics import median
import sys


SCHEMA_COLUMNS = ("application", "processid", "swapchainaddress", "msbetweenpresents")
CONTEXT_KEYS = {"scenario", "hardware", "driver", "preset", "resolution", "application", "capture_profile"}
MAX_MANIFEST = 128 * 1024
MAX_CSV = 16 * 1024 * 1024
MAX_RECEIPT = 16 * 1024
MAX_ROWS = 300_000
MAX_COLUMNS = 128
MIN_INTERVALS = 120
MIN_DURATION_MS = 30_000
MIN_DRIFT_INTERVALS_PER_THIRD = 30
MAX_DURATION_RELATIVE_DELTA = Decimal("0.05")
# A separate corroboration allowance for timestamp conversion/printing only;
# it never relaxes the duration minimum or the FPS loss threshold.
V1_TIMESTAMP_TOLERANCE_MS = Decimal("0.01")
LOSS_LIMIT = Decimal("2")
HEX64 = re.compile(r"[a-fA-F0-9]{64}\Z")
HEX40 = re.compile(r"[a-fA-F0-9]{40}\Z")
CHAIN = re.compile(r"(?:0x)?[a-fA-F0-9]{1,16}\Z", re.IGNORECASE)
# PresentMon v1 CsvOutput writes MsBetweenPresents as DBL_DIG - 1
# fractional places (14 for the Windows console's double).
INTERVAL = re.compile(r"[0-9]{1,8}(?:\.[0-9]{1,14})?\Z")
PAIR_ID = re.compile(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}\Z")
PID = re.compile(r"[0-9]{1,10}\Z")
RUN_FOLDER = re.compile(r"presentmon-[a-f0-9]{32}\Z")
RESOLUTION = re.compile(r"[1-9][0-9]{1,4}x[1-9][0-9]{1,4}\Z")


class InvalidEvidence(ValueError):
    pass


def require(condition, message):
    if not condition:
        raise InvalidEvidence(message)


def strict_object(items):
    result = {}
    for key, value in items:
        require(key not in result, "duplicate manifest property")
        result[key] = value
    return result


def plain_file(metadata):
    return (stat.S_ISREG(metadata.st_mode)
            and not bool(getattr(metadata, "st_file_attributes", 0) & 0x400))


def file_stamp(metadata):
    created_ns = getattr(metadata, "st_birthtime_ns", metadata.st_ctime_ns) if os.name == "nt" else metadata.st_ctime_ns
    return (metadata.st_dev, metadata.st_ino, metadata.st_size,
            metadata.st_mtime_ns, created_ns)


def file_bytes(path, limit):
    before = path.lstat()
    require(plain_file(before) and before.st_size <= limit, "linked, nonregular or oversized input file")
    # Ask the host not to follow a final symlink or block on a replaced FIFO where supported.
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
    stamp = file_stamp(before)
    with os.fdopen(os.open(path, flags), "rb") as source:
        metadata = os.fstat(source.fileno())
        require(plain_file(metadata) and file_stamp(metadata) == stamp, "input changed while opening")
        data = source.read(limit + 1)
        require(len(data) <= limit, "input exceeds byte limit")
        require(len(data) == before.st_size and file_stamp(os.fstat(source.fileno())) == stamp,
                "input changed while reading")
    after = path.lstat()
    require(plain_file(after) and file_stamp(after) == stamp, "input changed while reading")
    return data, (before.st_dev, before.st_ino)


def read_campaign_manifest(manifest, *, require_ordinary):
    if not require_ordinary:
        # Keep the optional historical diagnostic lane unchanged.
        source = manifest.resolve(strict=True)
        require(stat.S_ISREG(source.stat().st_mode), "manifest must be a regular file")
        data, _ = file_bytes(source, MAX_MANIFEST)
        return source, data

    selected = manifest.absolute()

    def ordinary_ancestry():
        identity = []
        for parent in reversed(selected.parents):
            current = parent.lstat()
            require(stat.S_ISDIR(current.st_mode)
                    and not bool(getattr(current, "st_file_attributes", 0) & 0x400),
                    "campaign manifest ancestor is linked, redirected or not a directory")
            identity.append((current.st_dev, current.st_ino))
        return identity

    # Inspect the supplied spelling before canonicalizing any part of it.
    # Otherwise a link can silently select a different receipt directory.
    expected_ancestry = ordinary_ancestry()
    picked = selected.lstat()
    require(plain_file(picked), "campaign manifest must be an ordinary, nonlinked file")
    data, identity = file_bytes(selected, MAX_MANIFEST)
    source = Path(os.path.normpath(selected))
    observed = source.lstat()
    require(ordinary_ancestry() == expected_ancestry and plain_file(observed)
            and (observed.st_dev, observed.st_ino) == identity and file_stamp(observed) == file_stamp(picked),
            "campaign manifest or its directory changed while reading")
    return source, data


def fields(obj, required, optional=()):
    require(isinstance(obj, dict) and required <= obj.keys()
            and obj.keys() <= required.union(optional), "missing or unknown manifest properties")


def label(text):
    return isinstance(text, str) and 0 < len(text) <= 512 and text == text.strip() and text.isprintable()


def chain_value(value):
    require(isinstance(value, str) and CHAIN.fullmatch(value), "invalid swap chain address")
    number = int(value, 16)
    require(number > 0, "missing swap chain address")
    return number


def capture_path(root, value):
    require(label(value) and "\\" not in value and ":" not in value, "invalid manifest-relative CSV path")
    path = PurePosixPath(value)
    require(not path.is_absolute() and path.as_posix() == value and ".." not in path.parts
            and path.suffix.casefold() == ".csv", "invalid manifest-relative CSV path")
    require(all(part not in {".", ".."} and part == part.strip() and not part.endswith(".")
                for part in path.parts), "invalid or ambiguous capture path")
    local = root.joinpath(*path.parts)
    resolved = local.resolve(strict=True)
    require(str(local) == str(resolved) and resolved.is_relative_to(root) and stat.S_ISREG(resolved.stat().st_mode),
            "capture must be a regular file at its exact relative path (no links or aliases)")
    return resolved


def within_capture_drift(samples, elapsed):
    # Compare equal elapsed-time thirds, not equal row counts. Admit only
    # whole intervals in each third and do not apportion a long stall over
    # artificial frames at either boundary. Everything is diagnostic.
    def measure_edge(intervals):
        measured = Decimal(0)
        count = 0
        for interval in intervals:
            if 3 * (measured + interval) > elapsed:
                break
            measured += interval
            count += 1
        return count, measured

    early_count, early_ms = measure_edge(samples)
    late_count, late_ms = measure_edge(reversed(samples))
    early = {"intervals": early_count, "covered_ms": float(early_ms)}
    late = {"intervals": late_count, "covered_ms": float(late_ms)}
    # 80% of a third = 4/15 of total observed time; no rounded boundary.
    if (min(early_count, late_count) < MIN_DRIFT_INTERVALS_PER_THIRD
            or 15 * min(early_ms, late_ms) < 4 * elapsed):
        return {"status": "INSUFFICIENT WINDOW", "early": early, "late": late}
    early["application_present_fps"] = float(1000 * early_count / early_ms)
    late["application_present_fps"] = float(1000 * late_count / late_ms)
    # Compare exact products before division; all reported rates are approximate.
    spread = 100 * (late_count * early_ms - early_count * late_ms) / (early_count * late_ms)
    return {"status": "MEASURED", "early": early, "late": late,
            "late_vs_early_fps_change_percent": float(spread)}


def decode_csv(data, application, chosen, minimum_duration_ms=MIN_DURATION_MS, *, include_drift=True,
               require_timeline=False):
    stream = io.TextIOWrapper(io.BytesIO(data), encoding="utf-8-sig", errors="strict", newline="")
    rows = csv.reader(stream, strict=True)
    header = next(rows, [])
    require(0 < len(header) <= MAX_COLUMNS, "missing or excessive CSV columns")
    names = [name.casefold() for name in header]
    require(len(names) == len(set(names)) and all(key in names for key in SCHEMA_COLUMNS),
            "missing or ambiguous PresentMon v1 metric columns")
    ai, pi, si, mi = (names.index(col) for col in SCHEMA_COLUMNS)
    if require_timeline:
        require("timeinseconds" in names, "physical acceptance requires the PresentMon v1 TimeInSeconds column")
    ti = names.index("timeinseconds") if require_timeline else None
    first_time = previous_time = None
    pid = None
    chain = chosen
    selected_rows = 0
    other_chain_rows = 0
    elapsed = Decimal(0)
    samples = []
    for index, row in enumerate(rows, 1):
        require(index <= MAX_ROWS, "too many CSV rows")
        require(len(row) == len(header), "malformed CSV record")
        require(row[ai].casefold() == application.casefold() and PID.fullmatch(row[pi]),
                "unexpected application or invalid process ID")
        this_pid = int(row[pi])
        require(0 < this_pid <= 0xffffffff and (pid is None or pid == this_pid), "mixed or invalid process IDs")
        pid = this_pid
        observed_chain = chain_value(row[si])
        if chain is None:
            chain = observed_chain
        if observed_chain != chain:
            require(chosen is not None, "multiple swap chains; select the game chain explicitly")
            other_chain_rows += 1
            continue
        selected_rows += 1
        timestamp = None
        if ti is not None:
            # The v1 CSV writer records seconds with up to 14 fractional
            # digits, as for the corresponding between-present interval.
            require(INTERVAL.fullmatch(row[ti]), "invalid selected-chain present timestamp")
            timestamp = Decimal(row[ti])
            if previous_time is not None:
                require(timestamp > previous_time, "selected-chain present timestamps are not strictly increasing")
            else:
                first_time = previous_time = timestamp
        value = row[mi]
        # The previous present for the first retained row can be outside the captured window.
        if selected_rows == 1 and value.casefold() in {"", "na"}:
            continue
        require(INTERVAL.fullmatch(value), "invalid present interval")
        interval = Decimal(value)
        if selected_rows == 1:
            continue
        require(interval > 0, "non-positive interval inside selected chain")
        if timestamp is not None:
            require(abs(1000 * (timestamp - previous_time) - interval) <= V1_TIMESTAMP_TOLERANCE_MS,
                    "selected-chain present interval does not match its timestamp delta")
            previous_time = timestamp
        elapsed += interval
        samples.append(interval)
    intervals = len(samples)
    require(intervals >= MIN_INTERVALS and elapsed >= minimum_duration_ms, "selected chain capture is too short")
    if require_timeline:
        timestamp_span_ms = 1000 * (previous_time - first_time)
        require(abs(timestamp_span_ms - elapsed) <= V1_TIMESTAMP_TOLERANCE_MS,
                "selected-chain summed intervals do not match the timestamp span")
        # Corroboration tolerates representation differences, not a shorter
        # physical measurement. The independent timeline must meet the same minimum.
        require(timestamp_span_ms >= MIN_DURATION_MS,
                "selected chain has less than 30 measured seconds in its present timestamp span")
    drift = {"within_capture_drift": within_capture_drift(samples, elapsed)} if include_drift else {}
    samples.sort()

    def nearest_rank(percentile):
        return samples[(intervals * percentile + 99) // 100 - 1]

    return {"process_id": pid, "swap_chain": hex(chain), "intervals": intervals, "duration_ms": elapsed,
            "chain_selection": "EXPLICIT" if chosen is not None else "ONLY OBSERVED CHAIN",
            "selected_chain_rows": selected_rows, "other_chain_rows_excluded": other_chain_rows,
            "application_present_interval_p95_ms": nearest_rank(95),
            "application_present_interval_p99_ms": nearest_rank(99),
            "application_present_interval_max_ms": samples[-1], **drift}


def match_receipt(path, capture_digest, capture_size, process_id, expected_tool, expected_duration):
    # The receipt emitted by the capture helper is adjacent to capture.csv.
    # Matching the local declaration does not authenticate the evidence origin.
    require(path.name == "capture.csv" and RUN_FOLDER.fullmatch(path.parent.name),
            "version 2 requires original PresentMon run folder layout")
    try:
        data, _ = file_bytes(path.with_name("receipt.json"), MAX_RECEIPT)
        receipt = json.loads(data.decode("utf-8-sig"), object_pairs_hook=strict_object)
    except (OSError, UnicodeError, json.JSONDecodeError) as error:
        raise InvalidEvidence("capture receipt missing, unreadable or malformed") from error
    fields(receipt, {"schemaVersion", "status", "captureProfile", "metric", "targetProcessId",
                     "requestedDurationSeconds", "outputFolder", "capture", "presentMonSha256",
                     "performanceAcceptance"})
    require(type(receipt["schemaVersion"]) is int and receipt["schemaVersion"] == 1
            and receipt["status"] == "CAPTURED" and receipt["performanceAcceptance"] == "NOT RUN"
            and receipt["captureProfile"] == "presentmon-v1-all-presents"
            and receipt["metric"] == "application-present FPS input only, not displayed FPS"
            and receipt["outputFolder"] == path.parent.name, "invalid PresentMon capture receipt")
    require(receipt["presentMonSha256"] == expected_tool
            and type(receipt["requestedDurationSeconds"]) is int
            and receipt["requestedDurationSeconds"] == expected_duration, "capture receipt tool or requested duration differs")
    require(type(receipt["targetProcessId"]) is int and receipt["targetProcessId"] == process_id,
            "capture receipt process does not match CSV")
    capture = receipt["capture"]
    fields(capture, {"path", "sizeBytes", "sha256"})
    require(capture["path"] == path.name and type(capture["sizeBytes"]) is int
            and capture["sizeBytes"] == capture_size and capture["sha256"] == capture_digest,
            "capture receipt does not match exact CSV bytes")
    return hashlib.sha256(data).hexdigest()


def identify_capture(root, capture, used_paths, used_hashes, used_files, used_run_ids, receipt_context,
                     *, require_measured_window=False, prepare_manifest=False):
    allow_missing_digest = prepare_manifest and receipt_context is not None
    fields(capture, {"path", "context"} if allow_missing_digest else {"path", "sha256", "context"},
           {"swap_chain", "sha256"} if allow_missing_digest else {"swap_chain"})
    context = capture["context"]
    fields(context, CONTEXT_KEYS)
    require(all(label(value) for value in context.values()), "invalid capture context")
    require(RESOLUTION.fullmatch(context["resolution"])
            and context["application"].casefold().endswith(".exe")
            and not any(char in context["application"] for char in "\\/:")
            and context["capture_profile"] == "presentmon-v1-all-presents", "unsupported capture context")
    declared_digest = capture.get("sha256")
    if "sha256" in capture:
        require(isinstance(declared_digest, str) and HEX64.fullmatch(declared_digest), "invalid declared SHA-256")
    path = capture_path(root, capture["path"])
    path_key = str(path).casefold()
    require(path_key not in used_paths and (declared_digest is None or declared_digest.lower() not in used_hashes),
            "reused capture path or SHA-256")
    data, identity = file_bytes(path, MAX_CSV)
    digest = hashlib.sha256(data).hexdigest()
    require(digest not in used_hashes, "reused capture path or SHA-256")
    require(identity not in used_files, "reused physical capture file")
    require(declared_digest is None or digest == declared_digest.lower(), "capture SHA-256 mismatch")
    used_paths.add(path_key)
    used_hashes.add(digest)
    used_files.add(identity)
    chosen = chain_value(capture["swap_chain"]) if "swap_chain" in capture else None
    metrics = decode_csv(data, context["application"], chosen,
                         minimum_duration_ms=0 if receipt_context is not None else MIN_DURATION_MS,
                         include_drift=not prepare_manifest, require_timeline=require_measured_window)
    result = {"path": capture["path"], "sha256": digest, **metrics}
    if receipt_context is not None:
        result["receipt_sha256"] = match_receipt(path, digest, len(data), metrics["process_id"], *receipt_context)
        # The native helper creates exactly one capture and receipt for a run
        # GUID. Different relative locations or CSV digests do not make a
        # repeated, receipt-bound run an independent measurement.
        run_id = path.parent.name
        require(run_id not in used_run_ids, "reused PresentMon capture run ID")
        used_run_ids.add(run_id)
        requested_ms = 1000 * receipt_context[1]
        require(abs(metrics["duration_ms"] - requested_ms) <= requested_ms * MAX_DURATION_RELATIVE_DELTA,
                "measured capture window differs from requested duration by more than 5%")
    if require_measured_window:
        require(metrics["duration_ms"] >= MIN_DURATION_MS,
                "selected chain has less than 30 measured seconds required for physical acceptance")
    return result


def evaluate(manifest, *, expected_source_commit=None, expected_artifact_sha256=None,
             require_measured_window=False, prepare_manifest=False):
    # Each accepted interval has at most 8 integral and 14 fractional digits.
    # Even the sum of MAX_ROWS, multiplied by its paired row count and by 100,
    # stays under 40 significant digits. Keep these comparisons exact without
    # inheriting a caller's rounding, precision or traps. Only summary rates divide.
    with localcontext(Context(prec=64)):
        return evaluate_exact(manifest, expected_source_commit=expected_source_commit,
                              expected_artifact_sha256=expected_artifact_sha256,
                              require_measured_window=require_measured_window,
                              prepare_manifest=prepare_manifest)


def parse_attempts(attempts):
    require(isinstance(attempts, list) and 1 <= len(attempts) <= 40,
            "expected 1–40 declared pair attempts")
    seen = set()
    captured, uncaptured = [], []
    previous_first = None
    for attempt in attempts:
        fields(attempt, {"id", "first", "outcome"})
        name, first, outcome = attempt["id"], attempt["first"], attempt["outcome"]
        require(isinstance(name, str) and PAIR_ID.fullmatch(name) and name.casefold() not in seen,
                "invalid or duplicate attempt ID")
        require(first in ("baseline", "parux") and first != previous_first,
                "declared attempt order must alternate baseline and PaRuX")
        require(outcome in ("captured", "not-captured"), "invalid attempt outcome")
        (captured if outcome == "captured" else uncaptured).append(name)
        seen.add(name.casefold())
        previous_first = first
    return captured, uncaptured


def evaluate_exact(manifest, *, expected_source_commit=None, expected_artifact_sha256=None,
                   require_measured_window=False, prepare_manifest=False):
    require((expected_source_commit is None) == (expected_artifact_sha256 is None),
            "supply both expected candidate identifiers or neither")
    pinned = expected_source_commit is not None
    if pinned:
        require(isinstance(expected_source_commit, str) and HEX40.fullmatch(expected_source_commit)
                and expected_source_commit != "0" * 40, "invalid expected candidate source commit")
        require(isinstance(expected_artifact_sha256, str) and HEX64.fullmatch(expected_artifact_sha256)
                and expected_artifact_sha256 != "0" * 64, "invalid expected candidate artifact SHA-256")
    source, data = read_campaign_manifest(manifest, require_ordinary=require_measured_window or prepare_manifest)
    obj = json.loads(data.decode("utf-8-sig"), object_pairs_hook=strict_object)
    base_fields = {"version", "source_commit", "parux_artifact_sha256", "pairs"}
    version = obj.get("version") if isinstance(obj, dict) else None
    require(type(version) is int and version in (1, 2, 3), "unsupported manifest version")
    if require_measured_window:
        require(version == 3, "physical acceptance requires a version-3 manifest with capture receipts and an attempt ledger")
        require(pinned, "physical acceptance requires both independently reviewed expected candidate identifiers")
    if prepare_manifest:
        require(version == 3 and pinned, "manifest preparation requires a version-3 draft and both independently reviewed expected candidate identifiers")
    if version >= 2:
        base_fields |= {"presentmon_sha256", "duration_seconds"}
    if version == 3:
        base_fields |= {"attempts"}
    fields(obj, base_fields)
    receipt_context = None
    if version >= 2:
        tool, duration = obj["presentmon_sha256"], obj["duration_seconds"]
        require(isinstance(tool, str) and HEX64.fullmatch(tool)
                and type(duration) is int and 30 <= duration <= 180, "invalid PresentMon tool or requested duration")
        receipt_context = (tool.lower(), duration)
    commit, digest = obj["source_commit"], obj["parux_artifact_sha256"]
    require(isinstance(commit, str) and HEX40.fullmatch(commit), "invalid PaRuX source commit")
    require(isinstance(digest, str) and HEX64.fullmatch(digest), "invalid PaRuX candidate artifact digest")
    if pinned:
        require(commit.lower() == expected_source_commit.lower(),
                "declared source commit does not match the expected candidate")
        require(digest.lower() == expected_artifact_sha256.lower(),
                "declared artifact SHA-256 does not match the expected candidate")
    records = obj["pairs"]
    require(isinstance(records, list), "expected a matched pairs list")
    attempt_summary = None
    if version == 3:
        captured, uncaptured = parse_attempts(obj["attempts"])
        require(len(records) <= 20 and all(isinstance(pair, dict) for pair in records)
                and [pair.get("id") for pair in records] == captured,
                "matched pairs must follow the exact ordered captured attempt IDs")
        attempt_summary = {"declared_attempts": len(obj["attempts"]), "uncaptured_pair_ids": uncaptured,
                           "scope": "owner-declared order and attempts; omitted attempts cannot be detected"}
    else:
        require(5 <= len(records) <= 20, "expected 5–20 matched pairs")
    used_ids, used_paths, used_hashes, used_files, used_run_ids = set(), set(), set(), set(), set()
    context = None
    results = []
    for pair in records:
        fields(pair, {"id", "baseline", "parux"})
        name = pair["id"]
        require(isinstance(name, str) and PAIR_ID.fullmatch(name) and name.casefold() not in used_ids,
                "invalid or duplicate pair ID")
        used_ids.add(name.casefold())
        captures = []
        for role in ("baseline", "parux"):
            try:
                capture = pair[role]
                metrics = identify_capture(source.parent, capture, used_paths, used_hashes, used_files,
                                           used_run_ids, receipt_context,
                                           require_measured_window=require_measured_window,
                                           prepare_manifest=prepare_manifest)
                if prepare_manifest and "sha256" not in capture:
                    capture["sha256"] = metrics["sha256"]
                if context is None:
                    context = capture["context"]
                require(capture["context"] == context, "declared capture context does not match the experiment")
                captures.append(metrics)
            except (ValueError, OSError, UnicodeError, csv.Error, RuntimeError) as error:
                reason = str(error) if isinstance(error, InvalidEvidence) else "capture unreadable or malformed"
                raise InvalidEvidence(f"{name}: {reason} (capture: {role})") from error
        base, parux = captures
        elapsed_base, elapsed_parux = base["duration_ms"], parux["duration_ms"]
        require(abs(elapsed_base - elapsed_parux) <= max(elapsed_base, elapsed_parux) * MAX_DURATION_RELATIVE_DELTA,
                f"{name}: selected chain capture windows differ by more than 5%")
        if prepare_manifest:
            continue
        # Compare exact products before dividing or rounding, including exactly 2% as a failure.
        base_factor = base["intervals"] * elapsed_parux
        parux_factor = parux["intervals"] * elapsed_base
        passed = 100 * parux_factor > (100 - LOSS_LIMIT) * base_factor
        # Binary64 reporting can print 2.0 for either side of the strict boundary.
        # Keep the numeric field for existing consumers and include exact
        # decision evidence from the same measured intervals.
        comparison = "BELOW" if passed else "AT" if 100 * parux_factor == (100 - LOSS_LIMIT) * base_factor else "ABOVE"
        loss_numerator = 100 * (base_factor - parux_factor)
        exact_loss = Fraction(loss_numerator) / Fraction(base_factor)
        loss = loss_numerator / base_factor
        base_p99 = base["application_present_interval_p99_ms"]
        tail_change = 100 * (parux["application_present_interval_p99_ms"] - base_p99) / base_p99
        for capture in captures:
            for field in ("application_present_interval_p95_ms", "application_present_interval_p99_ms",
                          "application_present_interval_max_ms"):
                capture[field] = float(capture[field])
            capture["application_present_fps"] = float(1000 * capture["intervals"] / capture["duration_ms"])
            capture["duration_ms"] = float(capture["duration_ms"])
        results.append({"id": name, "baseline": base, "parux": parux, "loss_percent": float(loss),
                        "loss_percent_exact_ratio": f"{exact_loss.numerator}/{exact_loss.denominator}",
                        "loss_limit_comparison": comparison,
                        "application_present_interval_p99_change_percent": float(tail_change),
                        "status": "PASS" if passed else "FAIL"})
    if prepare_manifest:
        return obj
    failures = [item["id"] for item in results if item["status"] == "FAIL"]
    incomplete = attempt_summary is not None and (len(results) < 5 or bool(uncaptured))
    verdict = "FAIL" if failures else "INCOMPLETE" if incomplete else "PASS"

    def spread(key):
        values = [item[key] for item in results]
        return {"min": min(values), "median": median(values), "max": max(values)} if values else None

    return {"status": verdict,
            "paired_summary": {"valid_pairs": len(results), "passing_pairs": len(results) - len(failures),
                               "failed_pair_ids": failures, "fps_loss_percent": spread("loss_percent"),
                               "p99_interval_change_percent": spread("application_present_interval_p99_change_percent"),
                               "scope": "supplied valid pairs only; uncaptured or omitted attempts are not counted"},
            **({"attempt_summary": attempt_summary} if attempt_summary is not None else {}),
            **({"minimum_measured_window_seconds": MIN_DURATION_MS // 1000,
                "present_timeline": "SELECTED-CHAIN CSV TIMESTAMPS CORROBORATED"} if require_measured_window else {}),
            "loss_limit_percent_exclusive": 2, "metric": "application-present FPS (not displayed FPS)",
            "loss_reporting": "numeric loss and spread are approximate; each exact loss ratio is in percent, and the comparison is to the exclusive limit",
            "chain_diagnostics": "selected rows include the first present, which is not an interval; "
                                 "excluded rows were on other swap chains within the same process, not measured",
            "interval_diagnostics": "nearest-rank p95/p99 and maximum, same application-present chain; not displayed-frame time or an acceptance gate",
            "within_capture_drift_scope": "first and last elapsed-time thirds in selected CSV chain order; "
                                          "whole intervals only, at least 30 intervals and 80% coverage in each; "
                                          "not clock, temperature, causality or an acceptance gate",
            "scope": "provided digest-matched captures only; build identity, provenance and capture conditions are unverified owner declarations",
            "candidate_pin_binding": "MATCHED EXPECTED IDENTIFIERS" if pinned else "NOT SUPPLIED",
            "capture_receipt_binding": "MATCHED SUPPLIED RECEIPTS" if receipt_context else "NOT SUPPLIED",
            **({"declared_presentmon_sha256": receipt_context[0], "requested_duration_seconds": receipt_context[1]}
               if receipt_context else {}),
            "declared_source_commit": commit.lower(), "declared_parux_artifact_sha256": digest.lower(),
            "declared_matching_context": context, "pairs": results}


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--expected-source-commit", help="independently reviewed full candidate commit")
    parser.add_argument("--expected-artifact-sha256", help="independently reviewed candidate artifact SHA-256")
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--prepare-manifest", action="store_true",
                       help="fill omitted digests in a version-3 draft from intact original receipts; output a manifest, not a verdict")
    modes.add_argument("--physical-acceptance", action="store_true",
                        help="require version 3, expected candidate identifiers, and 30 measured seconds per chain (offline evidence check)")
    args = parser.parse_args()
    try:
        result = evaluate(args.manifest, expected_source_commit=args.expected_source_commit,
                          expected_artifact_sha256=args.expected_artifact_sha256,
                          require_measured_window=args.physical_acceptance,
                          prepare_manifest=args.prepare_manifest)
        if args.prepare_manifest:
            prepared_json = json.dumps(result, indent=2)
            require(len(prepared_json) + 2 <= MAX_MANIFEST, "prepared manifest exceeds the byte limit")
    except (OSError, ValueError, RuntimeError) as error:
        message = str(error) if isinstance(error, InvalidEvidence) else "manifest unreadable or malformed"
        print(json.dumps({"status": "INVALID", "error": message}),
              file=sys.stderr if args.prepare_manifest else sys.stdout)
        return 2
    if args.prepare_manifest:
        print(prepared_json)
        return 0
    print(json.dumps(result, indent=2))
    return {"PASS": 0, "FAIL": 1, "INCOMPLETE": 2}[result["status"]]


if __name__ == "__main__":
    sys.exit(main())
