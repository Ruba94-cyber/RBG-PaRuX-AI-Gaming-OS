#!/usr/bin/env python3
"""Assess one metadata-only manual paired Incognito observation from stdin."""

import json
import re
import sys

MAX_BYTES = 4096
STATUSES = {"PASS", "FAIL", "BLOCKED", "NOT RUN"}
BUILD_FIELDS = {"windowsClientSha256", "androidApkSha256", "coreSha256"}
STACK_FIELDS = BUILD_FIELDS | {
    "windowsClientAssemblySha256", "windowsClientDepsSha256", "windowsClientRuntimeConfigSha256",
    "coreAssemblySha256", "coreDepsSha256", "coreRuntimeConfigSha256",
}
ORDINARY = ("ordinaryPhoneToWindows", "ordinaryWindowsToPhone")
CROSS_DEVICE_ABSENCE = ("phonePrivateAbsentOnWindows", "windowsPrivateAbsentOnPhone")
ORIGIN_ABSENCE = ("phonePrivateAbsentOnPhone", "windowsPrivateAbsentOnWindows")
FOLLOW_UP = ("phonePrivateFollowUp", "windowsPrivateFollowUp")
REFUSAL = ("phoneRefusedWithoutOrdinaryFallback", "windowsRefusedWithoutOrdinaryFallback")
BACKUP_ABSENCE = ("phonePrivateAbsentFromArchive", "windowsPrivateAbsentFromArchive")
SCENARIOS_V1 = {
    "before": ("authorizedPair", "syntheticOnly", *ORDINARY),
    "immediate": ("phonePrivateSend", "windowsPrivateSend", *CROSS_DEVICE_ABSENCE),
    "afterRestart": ("windowsRestarted", "androidRestarted", "sameAuthorizedPair", *ORDINARY, *CROSS_DEVICE_ABSENCE),
}
SCENARIOS_V2 = {
    "before": SCENARIOS_V1["before"],
    "immediate": (*SCENARIOS_V1["immediate"], *FOLLOW_UP),
    "afterRestart": (*SCENARIOS_V1["afterRestart"], *ORIGIN_ABSENCE),
    "refusedRoute": REFUSAL,
}
SCENARIOS_V3 = {
    **SCENARIOS_V2,
    "portableBackup": ("authorizedPortableExport", "ordinaryPhoneIncludedInArchive",
                       "ordinaryWindowsIncludedInArchive", *BACKUP_ABSENCE),
}
SCHEMAS = {1: SCENARIOS_V1, 2: SCENARIOS_V2, 3: SCENARIOS_V3, 4: SCENARIOS_V3}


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
    if type(receipt) is not dict or type(receipt.get("schema")) is not int or receipt["schema"] not in SCHEMAS:
        raise ValueError("invalid schema")
    schema = SCHEMAS[receipt["schema"]]
    exact(receipt, {"schema", "builds", *schema})
    builds = receipt["builds"]
    exact(builds, STACK_FIELDS if receipt["schema"] == 4 else BUILD_FIELDS)
    if any(type(value) is not str or not re.fullmatch(r"[0-9A-Fa-f]{64}", value)
           or value == "0" * 64 for value in builds.values()):
        raise ValueError("invalid build identity")

    observations = []
    for phase, fields in SCENARIOS_V3.items():
        present = schema.get(phase, ())
        result = receipt[phase] if present else {}
        exact(result, present)
        for scenario in fields:
            # Older receipts preserve their observations, but cannot cover new checks.
            status = result[scenario] if scenario in present else "NOT RUN"
            if type(status) is not str or status not in STATUSES:
                raise ValueError("invalid status")
            observations.append((f"{phase}.{scenario}", scenario, status))

    unresolved = [name for name, _, status in observations if status != "PASS"]
    def record_summary(status, reason, pending=()):
        result = summary(status, reason, pending)
        result["localArtifactEvidence"] = ("V4 LOCAL STACK DIGESTS RECORDED" if receipt["schema"] == 4
                                           else "LEGACY APPHOST AND APK DIGESTS ONLY")
        return result

    # Don't downgrade an explicit privacy failure when a control or one of
    # the observations absent from a legacy record is unresolved.
    if any(field in (*CROSS_DEVICE_ABSENCE, *ORIGIN_ABSENCE) and status == "FAIL"
           for _, field, status in observations):
        return record_summary("FAIL", "Private history visibility was reported.", unresolved)
    if any(field in BACKUP_ABSENCE and status == "FAIL" for _, field, status in observations):
        return record_summary("FAIL", "Private history visibility in the portable archive was reported.", unresolved)
    if any(field in REFUSAL and status == "FAIL" for _, field, status in observations):
        return record_summary("FAIL", "A refused private prompt was reported reaching the ordinary route.", unresolved)
    if any(status in {"BLOCKED", "FAIL"} for _, _, status in observations):
        return record_summary("BLOCKED", "At least one observation or positive control is unavailable.", unresolved)
    if unresolved:
        return record_summary("NOT RUN", "At least one required observation was not run.", unresolved)
    return record_summary("MANUAL RECORD COMPLETE", "All required outcomes were recorded as passing; physical observations were not authenticated.")


def assess_bytes(raw):
    if len(raw) > MAX_BYTES:
        return summary("INVALID", "Expected one bounded metadata-only JSON record.")
    try:
        body = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=reject_duplicates,
                          parse_constant=reject_nonstandard)
        return assess(body)
    except (ValueError, RecursionError):
        return summary("INVALID", "Expected one bounded metadata-only JSON record.")


def blank_template():
    schema = max(SCHEMAS)
    return {
        "schema": schema,
        "builds": dict.fromkeys(sorted(STACK_FIELDS), ""),
        **{phase: dict.fromkeys(fields, "NOT RUN") for phase, fields in SCHEMAS[schema].items()},
    }


def main():
    # The optional blank template needs no input and can't carry observations.
    if sys.argv[1:] == ["--template"]:
        print(json.dumps(blank_template(), indent=2))
        return 0
    # Assessment has no file loading, device access, credentials, or network.
    report = assess_bytes(sys.stdin.buffer.read(MAX_BYTES + 1)) if len(sys.argv) == 1 else summary(
        "INVALID", "Read a metadata-only record from stdin, without arguments.")
    print(json.dumps(report, separators=(",", ":")))
    if report["status"] == "MANUAL RECORD COMPLETE":
        return 0
    return 2 if report["status"] == "INVALID" else 1


if __name__ == "__main__":
    sys.exit(main())
