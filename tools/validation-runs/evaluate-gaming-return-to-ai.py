#!/usr/bin/env python3
"""Check a local Gaming Return-to-AI receipt's structure, not native execution.

V1 uses UTC Unix milliseconds and MiB. Phases are ordered baseline, loaded,
settled on one discrete NVIDIA adapter. Omit an entire unavailable observation.
Identifiers are full hexadecimal digests; adapterId is an opaque per-run hash
of a stable adapter identity, not a serial or path. Never store runtime paths,
credentials, prompt/response text, or machine identifiers in this receipt.
Inputs are assertions, not attestations. A zero exit means structural admission
only. Exit 1 means insufficient/failed evidence; 2 means rejected receipt.
"""

import argparse
from hashlib import sha256
import json
import os
import re
import stat

MAX_BYTES = 16 * 1024
MAX_TIME = 4_102_444_800_000  # 2100-01-01 UTC
MAX_MIB = 1_048_576
AVAILABLE = "CONSISTENT"
GPU_MODES = {"discrete", "uma", "cpu", "unknown"}
DRIVERS = {"nvidia-wddm", "nvidia-tcc"}
PHASES = ("baseline", "loaded", "settled")


class Rejected(ValueError):
    """Rejection whose text is a fixed, sanitized diagnostic."""


def require(condition, reason="invalid-field"):
    if not condition:
        raise Rejected(reason)


def shape(obj, required, optional=()):
    require(type(obj) is dict and set(required) <= obj.keys() <= set(required) | set(optional), "invalid-shape")


def integer(value, minimum, maximum):
    require(type(value) is int and minimum <= value <= maximum)
    return value


def timestamp(value):
    return integer(value, 1, MAX_TIME)


def digest(value, digits):
    require(type(value) is str and len(value) == digits and re.fullmatch(r"[0-9a-fA-F]+", value) is not None)
    return value.lower()


def member(value, values):
    require(type(value) is str and value in values)
    return value


def parse_vram(group):
    shape(group, ("settleMs", "toleranceMib", "samples"))
    integer(group["settleMs"], 1000, 300_000)
    integer(group["toleranceMib"], 0, 512)
    samples = group["samples"]
    require(type(samples) is list and len(samples) == len(PHASES))
    for reading in samples:
        shape(reading, ("phase", "adapterId", "driverClass", "at", "usedMib", "totalMib"))
        member(reading["phase"], PHASES)
        digest(reading["adapterId"], 64)
        member(reading["driverClass"], DRIVERS)
        timestamp(reading["at"])
        integer(reading["usedMib"], 0, MAX_MIB)
        integer(reading["totalMib"], 1, MAX_MIB)


def parse_runtime(obj, challenge=False):
    required = ("pid", "birthAt", "observedAt", "modelSha256")
    shape(obj, required + (("transport", "outcome") if challenge else ()))
    integer(obj["pid"], 1, 2**32 - 1)
    timestamp(obj["birthAt"])
    timestamp(obj["observedAt"])
    digest(obj["modelSha256"], 64)
    if challenge:
        member(obj["transport"], {"local", "nonlocal", "unknown"})
        member(obj["outcome"], {"success", "failed", "unknown"})


def parse_transition(group):
    shape(group, ("activeAt", "oldExit", "oldExitObservedAt", "returnAt", "stopBoundary", "clearedAt", "clearState"))
    for name in ("activeAt", "oldExitObservedAt", "returnAt", "clearedAt"):
        timestamp(group[name])
    member(group["oldExit"], {"exited", "running", "unknown"})
    member(group["stopBoundary"], {"confirmed", "failed", "unknown"})
    member(group["clearState"], {"cleared", "active", "unknown"})


def check(status, code):
    return {"status": status, "code": code}


def check_transition(data):
    if data is None:
        return check("BLOCKED", "transition-missing")
    if (data["oldExit"] == "running" or data["stopBoundary"] == "failed" or data["clearState"] == "active"
            or not (max(data["activeAt"], data["oldExitObservedAt"]) < data["returnAt"] < data["clearedAt"])):
        return check("FAIL", "transition-contradicted")
    if "unknown" in (data["oldExit"], data["stopBoundary"], data["clearState"]):
        return check("BLOCKED", "transition-unconfirmed")
    return check(AVAILABLE, "transition-evidence-consistent")


def check_vram(mode, group, transition):
    if mode != "discrete" or group is None:
        return check("BLOCKED", "discrete-vram-unavailable")
    baseline, loaded, settled = group["samples"]
    if tuple(sample["phase"] for sample in group["samples"]) != PHASES:
        return check("FAIL", "sample-phase-order")
    if len({(sample["adapterId"].lower(), sample["driverClass"], sample["totalMib"])
            for sample in group["samples"]}) != 1:
        return check("FAIL", "adapter-or-driver-mismatch")
    if any(sample["usedMib"] > sample["totalMib"] for sample in group["samples"]):
        return check("FAIL", "invalid-vram-reading")
    if not baseline["at"] < loaded["at"] < settled["at"]:
        return check("FAIL", "sample-time-order")
    if transition is not None:
        active, exit_seen, returned = (transition[key] for key in ("activeAt", "oldExitObservedAt", "returnAt"))
        if not (loaded["at"] < min(active, exit_seen)
                and max(active, exit_seen) + group["settleMs"] <= settled["at"] < returned):
            return check("FAIL", "settling-window-contradicted")
    tolerance = group["toleranceMib"]
    if abs(settled["usedMib"] - baseline["usedMib"]) > tolerance:
        return check("FAIL", "settled-vram-outside-tolerance")
    if loaded["usedMib"] - baseline["usedMib"] <= tolerance:
        return check("BLOCKED", "model-vram-uplift-inconclusive")
    if transition is None or transition["oldExit"] != "exited":
        return check("BLOCKED", "vram-not-linked-to-observed-exit")
    return check(AVAILABLE, "discrete-vram-evidence-consistent")


def identity(runtime):
    return runtime["pid"], runtime["birthAt"]


def check_runtime(model, old, new, transition, vram):
    if not all((model, old, new)):
        return check("BLOCKED", "runtime-or-model-evidence-missing")
    if (identity(old) == identity(new) or old["birthAt"] >= old["observedAt"] or new["birthAt"] >= new["observedAt"]
            or old["observedAt"] >= new["birthAt"]
            or any(runtime["modelSha256"].lower() != model.lower() for runtime in (old, new))):
        return check("FAIL", "runtime-identity-or-model-contradicted")
    if transition is None:
        return check("BLOCKED", "runtime-transition-link-missing")
    if not (old["observedAt"] < min(transition["activeAt"], transition["oldExitObservedAt"])
            and transition["returnAt"] <= new["birthAt"] and transition["clearedAt"] <= new["observedAt"]):
        return check("FAIL", "runtime-transition-order")
    if vram is not None and old["observedAt"] > vram["samples"][1]["at"]:
        return check("FAIL", "loaded-sample-precedes-owned-model")
    return check(AVAILABLE, "runtime-identities-consistent")


def check_challenge(new, challenge):
    if challenge is None:
        return check("BLOCKED", "challenge-missing")
    if challenge["transport"] == "nonlocal" or challenge["outcome"] == "failed":
        return check("FAIL", "local-challenge-contradicted")
    if (challenge["transport"] != "local" or challenge["outcome"] != "success" or new is None):
        return check("BLOCKED", "local-challenge-unconfirmed")
    if (identity(new) != identity(challenge) or new["modelSha256"].lower() != challenge["modelSha256"].lower()
            or challenge["observedAt"] < new["observedAt"]):
        return check("FAIL", "challenge-runtime-mismatch")
    return check(AVAILABLE, "local-challenge-evidence-consistent")


def evaluate(receipt, expected_source, expected_artifact):
    expected_source = digest(expected_source, 40)
    expected_artifact = digest(expected_artifact, 64)
    observations = ("gpuMode", "vram", "modelSha256", "oldRuntime", "newRuntime", "transition", "challenge")
    shape(receipt, ("schemaVersion", "sourceCommit", "artifactSha256", "edition"), observations)
    integer(receipt["schemaVersion"], 1, 1)
    member(receipt["edition"], {"standard"})
    source = digest(receipt["sourceCommit"], 40)
    artifact = digest(receipt["artifactSha256"], 64)
    if "gpuMode" in receipt:
        member(receipt["gpuMode"], GPU_MODES)
    if "modelSha256" in receipt:
        digest(receipt["modelSha256"], 64)
    if "vram" in receipt:
        parse_vram(receipt["vram"])
    if "transition" in receipt:
        parse_transition(receipt["transition"])
    for name in ("oldRuntime", "newRuntime", "challenge"):
        if name in receipt:
            parse_runtime(receipt[name], name == "challenge")

    candidate = {"sourceCommit": expected_source, "artifactSha256": expected_artifact}
    bound = source == expected_source and artifact == expected_artifact
    checks = {"binding": check(AVAILABLE, "candidate-identities-match") if bound
              else check("FAIL", "candidate-identity-mismatch")}
    if not bound:
        for name in ("transition", "vram", "runtime", "challenge"):
            checks[name] = check("BLOCKED", "candidate-not-bound")
        return result("FAIL", checks, candidate)
    if not any(name in receipt for name in ("vram", "oldRuntime", "newRuntime", "transition", "challenge")):
        for name in ("transition", "vram", "runtime", "challenge"):
            checks[name] = check("NOT RUN", "no-observations")
        return result("NOT RUN", checks, candidate)

    transition, vram = receipt.get("transition"), receipt.get("vram")
    new = receipt.get("newRuntime")
    checks.update(
        transition=check_transition(transition),
        vram=check_vram(receipt.get("gpuMode"), vram, transition),
        runtime=check_runtime(receipt.get("modelSha256"), receipt.get("oldRuntime"), new, transition, vram),
        challenge=check_challenge(new, receipt.get("challenge")))
    outcomes = {item["status"] for item in checks.values()}
    status = "FAIL" if "FAIL" in outcomes else "BLOCKED" if "BLOCKED" in outcomes else "STRUCTURALLY ADMISSIBLE"
    return result(status, checks, candidate)


def result(status, checks, candidate=None):
    return {"schemaVersion": 1, "status": status, "nativeAcceptanceVerified": False,
            "expectedCandidate": candidate, "checks": checks}


def stamp(metadata):
    created_ns = getattr(metadata, "st_birthtime_ns", metadata.st_ctime_ns) if os.name == "nt" else metadata.st_ctime_ns
    return (metadata.st_dev, metadata.st_ino, metadata.st_size,
            metadata.st_mtime_ns, created_ns)


def read_receipt(path):
    # No URL/stdin input, PATH lookup, or native telemetry. Do not consume streams.
    entered = os.lstat(path)
    reparse = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    require(stat.S_ISREG(entered.st_mode) and not getattr(entered, "st_file_attributes", 0) & reparse,
            "not-regular-file")
    require(entered.st_size <= MAX_BYTES, "receipt-too-large")
    original_stamp = stamp(entered)
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NONBLOCK", 0) | getattr(os, "O_NOFOLLOW", 0)
    fd = os.open(path, flags)
    with os.fdopen(fd, "rb") as stream:
        metadata = os.fstat(stream.fileno())
        require(stat.S_ISREG(metadata.st_mode) and not getattr(metadata, "st_file_attributes", 0) & reparse,
                "not-regular-file")
        require((metadata.st_dev, metadata.st_ino) == (entered.st_dev, entered.st_ino), "receipt-identity-changed")
        require(stamp(metadata) == original_stamp, "receipt-changed")
        data = stream.read(MAX_BYTES + 1)
        require(len(data) <= MAX_BYTES, "receipt-too-large")
        require(len(data) == entered.st_size and stamp(os.fstat(stream.fileno())) == original_stamp,
                "receipt-changed")
    try:
        final = os.lstat(path)
    except FileNotFoundError:
        raise Rejected("receipt-changed") from None
    require(stat.S_ISREG(final.st_mode) and not getattr(final, "st_file_attributes", 0) & reparse
            and stamp(final) == original_stamp, "receipt-changed")

    def unique(pairs):
        obj = dict(pairs)
        require(len(obj) == len(pairs), "duplicate-key")
        return obj

    def reject_constant(_):
        raise Rejected("invalid-json-number")

    try:
        return json.loads(data.decode("utf-8"), object_pairs_hook=unique, parse_constant=reject_constant), sha256(data).hexdigest()
    except Rejected:
        raise
    except (ValueError, RecursionError):
        raise Rejected("invalid-json") from None


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("receipt", help="path to an operator-selected local JSON receipt")
    parser.add_argument("--expected-source-commit", required=True)
    parser.add_argument("--expected-artifact-sha256", required=True)
    options = parser.parse_args(argv)
    try:
        # Refuse malformed trusted inputs without touching the receipt file.
        digest(options.expected_source_commit, 40)
        digest(options.expected_artifact_sha256, 64)
        receipt, receipt_hash = read_receipt(options.receipt)
        evaluation = evaluate(receipt, options.expected_source_commit, options.expected_artifact_sha256)
        evaluation["receiptSha256"] = receipt_hash
    except Rejected as error:
        evaluation = result("REJECTED", {"receipt": check("FAIL", str(error))})
    except OSError:
        evaluation = result("REJECTED", {"receipt": check("FAIL", "receipt-unreadable")})
    print(json.dumps(evaluation, ensure_ascii=True, sort_keys=True))
    return 0 if evaluation["status"] == "STRUCTURALLY ADMISSIBLE" else 2 if evaluation["status"] == "REJECTED" else 1


if __name__ == "__main__":
    raise SystemExit(main())
