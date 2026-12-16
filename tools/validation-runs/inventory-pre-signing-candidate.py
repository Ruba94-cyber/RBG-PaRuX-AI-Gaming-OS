#!/usr/bin/env python3
"""Inventory exactly the Windows MSI, Corporate Portable ZIP and Android APK before signing.

Run with an input plan JSON path. Files are relative to the plan's directory. Writes JSON to
stdout only. Exit 0 means matching supplied receipt tuples, 1 means inventory blocked, and 2
means the plan was invalid. This checks neither artifact format nor the truth of producer claims.
Use --rehash-artifacts for a full second read before handoff; even that is not an atomic snapshot.
Use --compare-rebuild with a second plan to check matching bytes from distinct local inputs
claiming the same source commit; it does not prove that the inputs came from independent builds.
Use --expected-source-commit to require the exact declared commit reviewed separately.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
from typing import NamedTuple


KINDS = {"windows-msi": ".msi", "corporate-portable": ".zip", "android-apk": ".apk"}
HEX40 = re.compile(r"[0-9a-f]{40}\Z")
HEX64 = re.compile(r"[0-9a-f]{64}\Z")
PART = re.compile(r"[A-Za-z0-9_. -]+\Z")
DEVICE = re.compile(r"(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?\Z", re.I)
MAX_JSON = 128 * 1024
MAX_ARTIFACT = 64 * 1024**3
UNVERIFIED = "NOT VERIFIED"


class InvalidInput(ValueError):
    pass


class SourceCommitMismatch(InvalidInput):
    pass


def require(condition, message):
    if not condition:
        raise InvalidInput(message)


def strict_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "duplicate JSON property")
        result[key] = value
    return result


def linked(metadata):
    return stat.S_ISLNK(metadata.st_mode) or bool(getattr(metadata, "st_file_attributes", 0) & 0x400)


# Windows may mark a placeholder Offline or Recall-on-access without a reparse point.
# Observing flags does not prove a directory is unsynced or lease a filesystem identity.
DEFERRED_ATTRIBUTES = 0x1000 | 0x40000 | 0x400000


def deferred(metadata):
    return bool(getattr(metadata, "st_file_attributes", 0) & DEFERRED_ATTRIBUTES)


def inspect_plan_path(path):
    absolute = path.absolute()
    for parent in reversed(absolute.parents):
        metadata = parent.lstat()
        require(not linked(metadata) and stat.S_ISDIR(metadata.st_mode), "nonlocal input plan directory is not allowed")
        require(not deferred(metadata), "deferred input plan directory is not allowed")
    metadata = absolute.lstat()
    require(not linked(metadata), "linked input plan is not allowed")
    require(not deferred(metadata), "deferred input plan is not allowed")
    return metadata


def relative_file(root, name, suffix):
    require(isinstance(name, str) and 0 < len(name) <= 512, "invalid relative path")
    path = PurePosixPath(name)
    require(not path.is_absolute() and path.as_posix() == name and path.suffix.casefold() == suffix,
            "invalid relative path or distribution extension")
    require(all(PART.fullmatch(part) and part not in {".", ".."} and part == part.strip()
                and not part.endswith(".") and not DEVICE.fullmatch(part) for part in path.parts),
            "invalid relative path segment")
    current = root
    for index, part in enumerate(path.parts, 1):
        current /= part
        metadata = current.lstat()
        require(not linked(metadata), "linked input is not allowed")
        require(not deferred(metadata), "deferred input is not allowed")
        expected_type = stat.S_ISREG if index == len(path.parts) else stat.S_ISDIR
        require(expected_type(metadata.st_mode), "unexpected input file type")
    require(str(current.resolve(strict=True)) == str(current), "input is not at its exact relative path")
    return current


def fingerprint(info):
    created_ns = getattr(info, "st_birthtime_ns", info.st_ctime_ns) if os.name == "nt" else info.st_ctime_ns
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, created_ns


def measure(path, limit, collect=False):
    before = path.lstat()
    require(stat.S_ISREG(before.st_mode) and not linked(before) and 0 < before.st_size <= limit,
            "empty, linked or oversized input file")
    require(not deferred(before), "deferred input is not allowed")
    digest = hashlib.sha256()
    data = bytearray() if collect else None
    size = 0
    with path.open("rb") as stream:
        opened = os.fstat(stream.fileno())
        require(not deferred(opened) and fingerprint(opened) == fingerprint(before), "input changed while opening")
        while block := stream.read(1024 * 1024):
            size += len(block)
            require(size <= before.st_size, "input changed while reading")
            digest.update(block)
            if data is not None:
                data.extend(block)
        readback = os.fstat(stream.fileno())
        require(size == before.st_size and not deferred(readback) and fingerprint(readback) == fingerprint(before),
                "input changed while reading")
    after = path.lstat()
    require(not linked(after) and not deferred(after) and fingerprint(after) == fingerprint(before), "input changed while reading")
    return size, digest.hexdigest(), fingerprint(before), data


def _reject_json_constant(_):
    raise InvalidInput("unsupported JSON numeric constant")


def decode_json(data):
    return json.loads(data.decode("utf-8-sig"), object_pairs_hook=strict_object,
                      parse_constant=_reject_json_constant)


def file_binding(document, kind):
    require(isinstance(document, dict), "receipt is not an object")
    if kind == "android-apk" and document.get("scope") == "unsigned technical APK only":
        # Directly consume the local unsigned-APK inspector's current receipt shape. The
        # signature field selects the receipt type; this code never inspects a signature.
        require(document.get("signature") == "unsigned", "receipt is not from the unsigned Android inspection lane")
        name = document.get("apk")
    else:
        require(document.keys() == {"schemaVersion", "kind", "fileName", "sourceCommit", "sizeBytes", "sha256"}
                and type(document.get("schemaVersion")) is int and document["schemaVersion"] == 1
                and document.get("kind") == kind, "unsupported receipt schema or distribution")
        name = document.get("fileName")
    size, digest, commit = (document.get(key) for key in ("sizeBytes", "sha256", "sourceCommit"))
    require(isinstance(name, str) and type(size) is int and size > 0
            and isinstance(digest, str) and HEX64.fullmatch(digest)
            and isinstance(commit, str) and HEX40.fullmatch(commit), "invalid receipt binding fields")
    return name, size, digest, commit


class _InputObservation(NamedTuple):
    kind: str
    name: str
    suffix: str
    stamp: tuple
    digest: str
    is_receipt: bool


class _InventoryWitness(NamedTuple):
    requested_plan: Path
    canonical_plan: Path
    plan_stamp: tuple
    plan_digest: str
    inputs: tuple[_InputObservation, ...]


def _same_regular_file(path, stamp):
    current = path.lstat()
    return stat.S_ISREG(current.st_mode) and not linked(current) and not deferred(current) and fingerprint(current) == stamp


def _same_plan_path(requested_path, canonical_path, stamp):
    metadata = inspect_plan_path(requested_path)
    return (stat.S_ISREG(metadata.st_mode) and fingerprint(metadata) == stamp
            and requested_path.resolve(strict=True) == canonical_path)


def _reobserve_inventory(witness, distributions, *, stage="collection", rehash_small_inputs=True,
                         rehash_artifacts=False):
    """Recheck a private witness after the other input reads; this is not an atomic snapshot.

    By default, large artifacts are only observed by stat; timestamp-preserving
    in-place changes can evade this. An explicit artifact rehash observes their
    bytes again. No witness fields are returned publicly.
    """
    changed = {}
    observations = [item for item in witness.inputs if item.kind in distributions]

    def observe(observation, rehash):
        try:
            path = relative_file(witness.canonical_plan.parent, observation.name, observation.suffix)
            if not _same_regular_file(path, observation.stamp):
                return False
            if rehash:
                _, digest, stamp, _ = measure(path, MAX_JSON if observation.is_receipt else MAX_ARTIFACT)
                return stamp == observation.stamp and digest == observation.digest
            return True
        except (OSError, ValueError, RuntimeError):
            return False

    def mark_changed(observation):
        reasons = changed.setdefault(observation.kind, [])
        reason = "candidate producer receipt" if observation.is_receipt else "candidate artifact"
        if reason not in reasons:
            reasons.append(reason)

    # Rehash only the requested inputs, then finish the plan observation before
    # the final metadata sweep. Reads performed later in the round can otherwise
    # leave previously checked producer receipts or artifacts looking current.
    for observation in sorted(observations, key=lambda item: not item.is_receipt):
        rehash = rehash_small_inputs if observation.is_receipt else rehash_artifacts
        if rehash and not observe(observation, rehash=True):
            mark_changed(observation)

    require(_same_plan_path(witness.requested_plan, witness.canonical_plan, witness.plan_stamp),
            f"input plan changed before {stage} completed")
    if rehash_small_inputs:
        _, digest, stamp, _ = measure(witness.canonical_plan, MAX_JSON)
        require(stamp == witness.plan_stamp and digest == witness.plan_digest,
                f"input plan changed before {stage} completed")

    # This sweep checks only metadata and path identity; no later rehash can
    # hide an observable change to an earlier input. It is not atomic.
    for observation in sorted(observations, key=lambda item: not item.is_receipt):
        if not observe(observation, rehash=False):
            mark_changed(observation)
    require(_same_plan_path(witness.requested_plan, witness.canonical_plan, witness.plan_stamp),
            f"input plan changed before {stage} completed")
    return changed


def inventory(plan_path, *, rehash_artifacts=False, expected_source_commit=None):
    result, _ = _inventory_with_observations(plan_path, rehash_small_inputs=True,
        rehash_artifacts=rehash_artifacts, expected_source_commit=expected_source_commit)
    if expected_source_commit is not None:
        result["expectedSourceCommit"] = expected_source_commit
    return result


def _inventory_with_observations(plan_path, *, rehash_small_inputs=False, rehash_artifacts=False,
                                expected_source_commit=None):
    require(expected_source_commit is None or
            isinstance(expected_source_commit, str) and HEX40.fullmatch(expected_source_commit),
            "expected source commit must be a lowercase 40-hex commit")
    inspect_plan_path(plan_path)
    path = plan_path.resolve(strict=True)
    _, plan_digest, plan_stamp, data = measure(path, MAX_JSON, collect=True)
    plan = decode_json(data)
    require(isinstance(plan, dict) and plan.keys() == {"schemaVersion", "sourceCommit", "artifacts"}
            and type(plan.get("schemaVersion")) is int and plan["schemaVersion"] == 1, "unsupported plan schema")
    revision = plan["sourceCommit"]
    require(isinstance(revision, str) and HEX40.fullmatch(revision), "expected a lowercase 40-hex source commit")
    inputs = plan["artifacts"]
    require(isinstance(inputs, dict) and inputs.keys() <= KINDS.keys(), "unsupported distribution in plan")
    if expected_source_commit is not None and revision != expected_source_commit:
        raise SourceCommitMismatch("a declared source commit does not match the reviewed commit")
    path_claims = {}
    file_claims = {plan_stamp[:2]: {None}}
    artifact_claims = {}
    collisions = {}
    observations = []

    def claim(claims, identity, kind, reason):
        owners = claims.setdefault(identity, set())
        reused = bool(owners)
        if reused:
            # Both sides of an observed collision lose receipt eligibility.
            # None represents the input plan, not an artifact distribution.
            for owner in (owners | {kind}) - {None}:
                reasons = collisions.setdefault(owner, [])
                if reason not in reasons:
                    reasons.append(reason)
        owners.add(kind)
        return not reused

    def read(name, suffix, is_receipt, record):
        candidate = relative_file(path.parent, name, suffix)
        kind = record["distribution"]
        require(claim(path_claims, name.casefold(), kind, "reused input path"), "reused input path")
        size, digest, stamp, raw = measure(candidate, MAX_JSON if is_receipt else MAX_ARTIFACT, is_receipt)
        distinct_file = claim(file_claims, stamp[:2], kind, "reused physical input file")
        # A later independent copy must not escape just because this measured
        # artifact first collided with a receipt inode.
        distinct_bytes = is_receipt or claim(artifact_claims, digest, kind, "reused artifact bytes")
        require(distinct_file, "reused physical input file")
        require(distinct_bytes, "reused artifact bytes")
        observations.append(_InputObservation(kind, name, suffix, stamp, digest, is_receipt))
        return candidate, size, digest, raw

    entries = []
    for kind, suffix in KINDS.items():
        record = {"distribution": kind, "receiptBinding": UNVERIFIED, "blockers": []}
        entries.append(record)
        blockers = record["blockers"]
        item = inputs.get(kind)
        if item is None:
            blockers.append("artifact input missing")
            continue
        if not isinstance(item, dict) or item.keys() - {"path", "receipt"}:
            blockers.append("invalid artifact input fields")
            continue
        name, receipt = item.get("path"), item.get("receipt")
        if name is None:
            blockers.append("artifact input missing")
            continue
        try:
            candidate, size, digest, _ = read(name, suffix, False, record)
            record.update(path=name, sizeBytes=size, sha256=digest)
        except (OSError, InvalidInput, RuntimeError) as error:
            blockers.append(str(error) if isinstance(error, InvalidInput) else "artifact missing or unreadable")
            continue
        if receipt is None:
            blockers.append("receipt missing")
            continue
        try:
            _, _, receipt_digest, raw = read(receipt, ".json", True, record)
            record.update(receiptPath=receipt, receiptSha256=receipt_digest)
            binding = file_binding(decode_json(raw), kind)
            if binding != (candidate.name, size, digest, revision):
                blockers.append("receipt filename, length, digest or source revision does not match")
            else:
                record["receiptBinding"] = "MATCHED SUPPLIED RECEIPT"
        except (OSError, ValueError, RuntimeError) as error:
            blockers.append(str(error) if isinstance(error, InvalidInput) else "receipt missing, unreadable or malformed")

    # Standalone inventory rehashes the bounded plan and receipts before
    # returning. Collection does that once after reading its lane reports.
    witness = _InventoryWitness(plan_path, path, plan_stamp, plan_digest, tuple(observations))
    entries_by_kind = {record["distribution"]: record for record in entries}
    for kind, reasons in collisions.items():
        record = entries_by_kind[kind]
        record["receiptBinding"] = UNVERIFIED
        for reason in reasons:
            if reason not in record["blockers"]:
                record["blockers"].append(reason)
    changed = _reobserve_inventory(witness, entries_by_kind, stage="inventory",
                                   rehash_small_inputs=rehash_small_inputs, rehash_artifacts=rehash_artifacts)
    for kind, changes in changed.items():
        record = entries_by_kind[kind]
        for change in changes:
            is_receipt = change == "candidate producer receipt"
            current_input = "receipt" if is_receipt else "artifact"
            record["blockers"].append(current_input + " changed before inventory completed")
            record["receiptBinding"] = UNVERIFIED
            if is_receipt:
                record.pop("receiptSha256", None)
            else:
                record.pop("sizeBytes", None)
                record.pop("sha256", None)

    status = "BLOCKED" if any(item["blockers"] for item in entries) else "RECEIPTS MATCHED"
    report = {"schemaVersion": 1, "sourceCommit": revision, "inventoryStatus": status,
              "scope": "raw checksums and supplied receipt tuple binding only; receipts and source claims are not authenticated",
              "artifactRecheck": "CONTENT HASH" if rehash_artifacts else "METADATA ONLY",
              "signatures": UNVERIFIED, "artifactFormats": UNVERIFIED, "nativeAcceptance": UNVERIFIED,
              "releaseReadiness": UNVERIFIED, "artifacts": entries}
    return report, witness


def compare_rebuilds(candidate_plan, rebuild_plan, *, rehash_artifacts=False, expected_source_commit=None):
    """Compare two valid input inventories without running either build or a package."""
    candidate, first = _inventory_with_observations(candidate_plan, expected_source_commit=expected_source_commit)
    rebuild, second = _inventory_with_observations(rebuild_plan, expected_source_commit=expected_source_commit)
    require(first.canonical_plan != second.canonical_plan and first.plan_stamp[:2] != second.plan_stamp[:2],
            "rebuild comparison requires two physically distinct plan files")

    # Read each bounded plan/receipt again after both initial inventories. Do
    # a final cheap sweep on both sides after the last content read so no
    # observable late replacement of an earlier candidate enters the result.
    drift_first = _reobserve_inventory(first, KINDS, stage="rebuild comparison", rehash_artifacts=rehash_artifacts)
    drift_second = _reobserve_inventory(second, KINDS, stage="rebuild comparison", rehash_artifacts=rehash_artifacts)
    drift_first.update(_reobserve_inventory(first, KINDS, stage="rebuild comparison", rehash_small_inputs=False))
    drift_second.update(_reobserve_inventory(second, KINDS, stage="rebuild comparison", rehash_small_inputs=False))

    def input_identities(witness):
        # None is the enclosing plan, not a distribution.
        seen = {witness.plan_stamp[:2]: {None}}
        for observation in witness.inputs:
            seen.setdefault(observation.stamp[:2], set()).add(observation.kind)
        return seen

    first_ids, second_ids = input_identities(first), input_identities(second)
    reused = set()
    for identity in first_ids.keys() & second_ids.keys():
        owners = first_ids[identity] | second_ids[identity]
        if None in owners:
            reused.update(KINDS)
        else:
            reused.update(owners)

    same_revision = candidate["sourceCommit"] == rebuild["sourceCommit"]
    entries = []
    for left, right in zip(candidate["artifacts"], rebuild["artifacts"]):
        kind = left["distribution"]
        record = {"distribution": kind, "comparison": "NOT COMPARED", "blockers": []}
        entries.append(record)
        blockers = record["blockers"]
        if not same_revision:
            blockers.append("declared source commits do not match")
        if kind in reused:
            blockers.append("candidate and rebuild reuse a physical input file")
        for label, item, drift in (("candidate", left, drift_first), ("rebuild", right, drift_second)):
            if item["receiptBinding"] != "MATCHED SUPPLIED RECEIPT" or item["blockers"]:
                blockers.append(label + " inventory did not match its supplied receipt")
            if kind in drift:
                blockers.append(label + " input changed before comparison completed")
        if blockers:
            continue
        equal = (left["sizeBytes"], left["sha256"]) == (right["sizeBytes"], right["sha256"])
        record.update(comparison="MATCHING BYTES" if equal else "DIFFERENT BYTES",
                      candidate={"sizeBytes": left["sizeBytes"], "sha256": left["sha256"]},
                      rebuild={"sizeBytes": right["sizeBytes"], "sha256": right["sha256"]})

    states = {entry["comparison"] for entry in entries}
    overall = ("BLOCKED" if "NOT COMPARED" in states else
               "MISMATCHED BYTES" if "DIFFERENT BYTES" in states else "MATCHED BYTES")
    return {"schemaVersion": 1, "sourceCommit": candidate["sourceCommit"] if same_revision else None,
            "comparisonStatus": overall,
            "scope": "exact lengths and SHA-256 from supplied local inputs and receipts; not an atomic snapshot",
            "artifactRecheck": "CONTENT HASH" if rehash_artifacts else "METADATA ONLY",
            "independentBuildOrigin": UNVERIFIED, "signatures": UNVERIFIED, "artifactFormats": UNVERIFIED,
            "nativeAcceptance": UNVERIFIED, "releaseReadiness": UNVERIFIED, "artifacts": entries} | (
                {"expectedSourceCommit": expected_source_commit} if expected_source_commit is not None else {})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("plan", type=Path)
    parser.add_argument("--compare-rebuild", type=Path,
                        help="compare a second supplied candidate plan without building or signing")
    parser.add_argument("--rehash-artifacts", action="store_true",
                        help="read candidate artifact bytes again at the end (slower, not atomic)")
    parser.add_argument("--expected-source-commit",
                        help="require an independently reviewed lowercase 40-hex commit in every supplied plan")
    args = parser.parse_args()
    key = "comparisonStatus" if args.compare_rebuild is not None else "inventoryStatus"
    try:
        options = {"rehash_artifacts": args.rehash_artifacts, "expected_source_commit": args.expected_source_commit}
        report = (compare_rebuilds(args.plan, args.compare_rebuild, **options)
                  if args.compare_rebuild is not None else inventory(args.plan, **options))
    except SourceCommitMismatch as error:
        print(json.dumps({key: "BLOCKED", "error": str(error),
                          "expectedSourceCommit": args.expected_source_commit, "releaseReadiness": UNVERIFIED},
                         sort_keys=True))
        return 1
    except (OSError, ValueError, RuntimeError) as error:
        print(json.dumps({key: "INVALID", "error": str(error) if isinstance(error, InvalidInput)
                          else "plan missing, unreadable or malformed"}, sort_keys=True))
        return 2
    print(json.dumps(report, indent=2, sort_keys=True))
    expected = ("comparisonStatus", "MATCHED BYTES") if args.compare_rebuild is not None else (
        "inventoryStatus", "RECEIPTS MATCHED")
    return 0 if report[expected[0]] == expected[1] else 1


if __name__ == "__main__":
    raise SystemExit(main())
