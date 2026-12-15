#!/usr/bin/env python3
"""Assess one metadata-only manual paired Incognito observation from stdin."""

import json
import re
import sys

MAX_BYTES = 4096
STATUSES = {"PASS", "FAIL", "BLOCKED", "NOT RUN"}
BUILD_FIELDS = {"windowsClientSha256", "androidApkSha256", "coreSha256"}
ORDINARY = ("ordinaryPhoneToWindows", "ordinaryWindowsToPhone")
ABSENCE = ("phonePrivateAbsentOnWindows", "windowsPrivateAbsentOnPhone")
SCENARIOS = {
    "before": ("authorizedPair", "syntheticOnly", *ORDINARY),
    "immediate": ("phonePrivateSend", "windowsPrivateSend", *ABSENCE),
    "afterRestart": ("windowsRestarted", "androidRestarted", "sameAuthorizedPair", *ORDINARY, *ABSENCE),
}


def exact(value, fields):
    if type(value) is not dict or value.keys() != set(fields):
        raise ValueError("invalid shape")


def reject_duplicates(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate field")
        result[key] = value
    return result


def reject_nonstandard(_):
    raise ValueError("nonstandard JSON")


def summary(status, reason, unconfirmed=()):
    # Every emitted string comes from this file, never from the operator's input.
    return {
        "status": status,
        "reason": reason,
        "evidence": "OPERATOR SUMMARY ONLY",
        "nativeAcceptance": "NOT CERTIFIED",
        "unconfirmed": list(unconfirmed),
    }


def assess(receipt):
    exact(receipt, {"schema", "builds", *SCENARIOS})
    if type(receipt["schema"]) is not int or receipt["schema"] != 1:
        raise ValueError("invalid schema")
    builds = receipt["builds"]
    exact(builds, BUILD_FIELDS)
    if any(type(value) is not str or not re.fullmatch(r"[0-9A-Fa-f]{64}", value)
           or value == "0" * 64 for value in builds.values()):
        raise ValueError("invalid build identity")

    observations = []
    for phase, fields in SCENARIOS.items():
        result = receipt[phase]
        exact(result, fields)
        for scenario in fields:
            status = result[scenario]
            if type(status) is not str or status not in STATUSES:
                raise ValueError("invalid status")
            observations.append((f"{phase}.{scenario}", scenario in ABSENCE, status))

    unresolved = [name for name, _, status in observations if status != "PASS"]
    # Never downgrade an explicitly observed private leak, even when ordinary
    # sync or another control was unavailable. Absence requires all controls.
    if any(is_absence and status == "FAIL" for _, is_absence, status in observations):
        return summary("FAIL", "Private history visibility was reported.", unresolved)
    if any(status in {"BLOCKED", "FAIL"} for _, _, status in observations):
        return summary("BLOCKED", "At least one observation or positive control is unavailable.", unresolved)
    if unresolved:
        return summary("NOT RUN", "At least one required observation was not run.", unresolved)
    return summary("MANUAL RECORD COMPLETE", "All required outcomes were recorded as passing; physical observations were not authenticated.")


def assess_bytes(raw):
    if len(raw) > MAX_BYTES:
        return summary("INVALID", "Expected one bounded metadata-only JSON record.")
    try:
        body = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=reject_duplicates,
                          parse_constant=reject_nonstandard)
        return assess(body)
    except (ValueError, RecursionError):
        return summary("INVALID", "Expected one bounded metadata-only JSON record.")


def main():
    # No arguments, file loading, device access, credentials, or network.
    report = assess_bytes(sys.stdin.buffer.read(MAX_BYTES + 1)) if len(sys.argv) == 1 else summary(
        "INVALID", "Read a metadata-only record from stdin, without arguments.")
    print(json.dumps(report, separators=(",", ":")))
    if report["status"] == "MANUAL RECORD COMPLETE":
        return 0
    return 2 if report["status"] == "INVALID" else 1


if __name__ == "__main__":
    sys.exit(main())
