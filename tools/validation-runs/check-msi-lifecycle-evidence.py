#!/usr/bin/env python3
"""Check that the two native MSI acceptance reports cover the intended MSI bytes.

This consumes evidence; it does not install an MSI or establish overall release readiness.
"""
import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import runpy


SHA256 = re.compile(r"[0-9a-f]{64}")
PRODUCT_VERSION = re.compile(r"(?:0|[1-9][0-9]{0,2})\.(?:0|[1-9][0-9]{0,2})\.(?:0|[1-9][0-9]{0,4})")
# Product family for installer/PaRuX.Setup/Package.wxs. A self-reported
# pair must agree with the PaRuX package, not just declare some matching GUID.
PARUX_UPGRADE_CODE = "{f69dacac-90ba-435d-9990-872ace68b543}"
EVIDENCE_VERSION = 5
REPAIR_OBSERVATION_VERSION = 2
UTC_STAMP = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z")
RUN_ID = re.compile(r"([0-9]{8}T[0-9]{6}Z)-([0-9a-f]{32})")
# Immutable historical migration input documented in WINDOWS-PACKAGE-EVIDENCE.md.
# Selecting it establishes comparison intent, not trust or native acceptance.
NAMED_BASELINES = {
    "v4.10.0": ("4.10.0", "96fe09b88d5f8849d36d999f1bb956b838469e0391630b9905240b5881b54a3a", 966209536),
}

COMMON_GATES = {
    "status": "PASS",
    "uninstall": "PASS",
    "statePreservation": "PASS",
    "inputRecheck": "PASS",
    "rebootCheck": "PASS",
}
CLEAN_GATES = {
    "scope": "clean-install-and-uninstall",
    "cleanInstall": "PASS",
    "previousInstall": "NOT RUN",
    "upgrade": "NOT RUN",
    "downgradeGuard": "NOT RUN",
}
UPGRADE_GATES = {
    "scope": "upgrade-downgrade-and-uninstall",
    "cleanInstall": "NOT RUN",
    "previousInstall": "PASS",
    "upgrade": "PASS",
    "downgradeGuard": "PASS",
}


LIFECYCLE_FIELDS = (COMMON_GATES.keys() | CLEAN_GATES.keys() | UPGRADE_GATES.keys()
                    | {"evidenceVersion", "runId", "startedUtc", "completedUtc",
                       "currentInput", "previousInput", "upgradePair"})
IDENTITY_FIELDS = ("sizeBytes", "sha256")
UPGRADE_PAIR_FIELDS = ("upgradeCode", "currentProductVersion", "previousProductVersion")
REPAIR_FIELDS = ("observationVersion", "status", "runId", "probe", "candidateInput",
                 "lifecycleReport", "restoredFile")


def has_case_alias(value, fields):
    """Refuse alternative spellings only for evidence fields in this object."""
    if not isinstance(value, dict):
        return False
    canonical = {key.casefold(): key for key in fields}
    return any(key.casefold() in canonical and key != canonical[key.casefold()] for key in value)


def has_lifecycle_case_alias(report):
    return (has_case_alias(report, LIFECYCLE_FIELDS)
            or any(has_case_alias(report.get(key), IDENTITY_FIELDS)
                   for key in ("currentInput", "previousInput"))
            or has_case_alias(report.get("upgradePair"), UPGRADE_PAIR_FIELDS))


def valid_identity(value):
    return (
        isinstance(value, dict)
        and type(value.get("sizeBytes")) is int
        and value["sizeBytes"] > 0
        and isinstance(value.get("sha256"), str)
        and SHA256.fullmatch(value["sha256"]) is not None
    )


def resolve_previous_identity(previous, baseline):
    if baseline is None:
        return previous
    if baseline not in NAMED_BASELINES or previous is not None:
        raise ValueError("use one named MSI baseline or explicit previous MSI identity, not both")
    _, digest, size = NAMED_BASELINES[baseline]
    return {"sha256": digest, "sizeBytes": size}


def matches_identity(actual, expected):
    return valid_identity(actual) and all(actual[k] == expected[k] for k in ("sha256", "sizeBytes"))


def _product_version(value):
    if not isinstance(value, str) or PRODUCT_VERSION.fullmatch(value) is None:
        return None
    parts = tuple(map(int, value.split(".")))
    return parts if all(part <= limit for part, limit in zip(parts, (255, 255, 65535))) else None


def valid_upgrade_pair(report, is_upgrade, baseline=None):
    if "upgradePair" not in report:
        return False
    pair = report["upgradePair"]
    if not is_upgrade:
        return pair is None
    if not isinstance(pair, dict):
        return False
    family = pair.get("upgradeCode")
    current = _product_version(pair.get("currentProductVersion"))
    previous = _product_version(pair.get("previousProductVersion"))
    return (family == PARUX_UPGRADE_CODE and current is not None
            and previous is not None and current > previous
            and (baseline is None or pair.get("previousProductVersion") == NAMED_BASELINES[baseline][0]))


def require_product_version(value):
    if value is not None and _product_version(value) is None:
        raise ValueError("expected candidate ProductVersion must be canonical major.minor.patch (255.255.65535 maximum)")
    return value


def matches_candidate_product_version(report, expected):
    pair = report.get("upgradePair")
    return expected is None or (isinstance(pair, dict) and pair.get("currentProductVersion") == expected)


def parse_utc_stamp(value):
    if not isinstance(value, str) or UTC_STAMP.fullmatch(value) is None:
        raise ValueError("use a UTC timestamp in YYYY-MM-DDTHH:MM:SSZ form")
    return datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)


def run_time_evidence(report, not_before=None, *, now=None):
    """Check declared UTC and one run ID, not host clock authenticity."""
    key = report.get("runId")
    match = RUN_ID.fullmatch(key) if isinstance(key, str) else None
    if match is None or match[2] == "0" * 32:
        return None, "NOT AVAILABLE", "invalid MSI run ID"
    try:
        started = parse_utc_stamp(report.get("startedUtc"))
        completed = parse_utc_stamp(report.get("completedUtc"))
    except ValueError:
        return None, "NOT AVAILABLE", "missing or malformed MSI run timestamps"
    packed = report["startedUtc"].replace("-", "").replace(":", "")
    if packed != match[1] or not started <= completed <= (now or datetime.now(timezone.utc)):
        return None, "NOT AVAILABLE", "MSI timestamps are inconsistent with the run ID, ordering, or current UTC time"
    if not_before is not None and started < not_before:
        return match[2], "DECLARED BUT STALE", "MSI run started before the requested evidence cutoff"
    return match[2], "DECLARED; MEETS CUTOFF" if not_before is not None else "DECLARED; NO CUTOFF REQUESTED", None


def evaluate(current, previous, clean, upgrade, not_before=None, *, baseline=None, candidate_product_version=None):
    require_product_version(candidate_product_version)
    previous = resolve_previous_identity(previous, baseline)
    if not valid_identity(current) or not valid_identity(previous):
        raise ValueError("Both expected MSI inputs need a positive integer size and a lower-case SHA-256.")
    if current["sha256"] == previous["sha256"]:
        raise ValueError("The candidate MSI and previously accepted MSI must have different hashes.")

    failures = []
    tokens = []
    for label, report, specific_gates in (
        ("clean", clean, CLEAN_GATES),
        ("upgrade", upgrade, UPGRADE_GATES),
    ):
        if not isinstance(report, dict) or type(report.get("evidenceVersion")) is not int or report["evidenceVersion"] != EVIDENCE_VERSION:
            failures.append(f"{label}: missing or unsupported MSI evidence schema")
            continue
        if has_lifecycle_case_alias(report):
            failures.append(f"{label}: MSI evidence field spelling is ambiguous or noncanonical")
            continue
        token, _, time_error = run_time_evidence(report, not_before)
        if time_error:
            failures.append(f"{label}: {time_error}")
        if token:
            tokens.append(token)
        for key, expected in (COMMON_GATES | specific_gates).items():
            if report.get(key) != expected:
                failures.append(f"{label}: {key} must report {expected}")
        if not valid_upgrade_pair(report, label == "upgrade", baseline):
            failures.append(f"{label}: MSI upgrade pair declaration is missing or inconsistent")
        elif label == "upgrade" and not matches_candidate_product_version(report, candidate_product_version):
            failures.append("upgrade: declared candidate ProductVersion differs from the requested version")
        if not matches_identity(report.get("currentInput"), current):
            failures.append(f"{label}: tested candidate MSI bytes do not match")
        if "previousInput" not in report:
            failures.append(f"{label}: previousInput declaration is missing")
        elif label == "clean" and report["previousInput"] is not None:
            failures.append("clean: the clean lane must not have a previous MSI input")
        elif label == "upgrade" and not matches_identity(report["previousInput"], previous):
            failures.append("upgrade: tested previous MSI bytes do not match")

    if len(tokens) == 2 and tokens[0] == tokens[1]:
        failures.append("clean and upgrade must be separate MSI runs")
    return {
        "scope": "MSI lifecycle evidence only",
        "status": "FAIL" if failures else "PASS",
        "failures": failures,
    } | ({"requestedCandidateMsiProductVersion": candidate_product_version}
         if candidate_product_version is not None else {}) | ({"requestedPreviousMsiBaseline": baseline} if baseline is not None else {})


def repair_observation_failures(report, current, expected_run, expected_summary, lifecycle):
    """Compare evidence declarations, not the actual installed CLI or signer."""
    if (not isinstance(report, dict) or type(report.get("observationVersion")) is not int
            or report["observationVersion"] != REPAIR_OBSERVATION_VERSION):
        return ["unsupported repair observation schema"]
    if (has_case_alias(report, REPAIR_FIELDS)
            or any(has_case_alias(report.get(key), IDENTITY_FIELDS)
                   for key in ("candidateInput", "lifecycleReport", "restoredFile"))):
        return ["repair evidence field spelling is ambiguous or noncanonical"]
    expected = {"status": "PASS", "runId": expected_run, "probe": "missing-installed-cli"}
    failures = [f"repair {key} does not match the requested observation"
                for key, value in expected.items() if report.get(key) != value]
    if not matches_identity(report.get("candidateInput"), current):
        failures.append("repair observation does not match the exact candidate MSI")
    if not matches_identity(report.get("lifecycleReport"), expected_summary):
        failures.append("repair observation does not match the exact lifecycle report bytes")
    before = lifecycle.get("repairBeforeFile")
    if (has_case_alias(lifecycle, ("repairBeforeFile",))
            or has_case_alias(before, IDENTITY_FIELDS) or not valid_identity(before)):
        failures.append("repair not verified: the exact lifecycle report lacks an unambiguous pre-repair CLI identity")
    else:
        restored = report.get("restoredFile")
        if not valid_identity(restored):
            failures.append("repair observation does not declare restored CLI bytes")
        elif not matches_identity(restored, before):
            failures.append("restored CLI bytes differ from the lifecycle report's pre-repair CLI identity")
    return failures


def evaluate_report_files(current, previous, clean_path, upgrade_path, not_before=None, *, baseline=None,
                          repair_path=None, repair_lane=None, candidate_product_version=None):
    """Read and recheck bounded lane evidence; this is not an atomic snapshot."""
    # Use the package collector's bounds and strict UTF-8/BOM JSON decoder.
    reader = runpy.run_path(str(Path(__file__).with_name("inventory-pre-signing-candidate.py")))
    if (repair_path is None) != (repair_lane is None) or repair_lane not in (None, "clean", "upgrade"):
        raise ValueError("specify both a repair sidecar and its clean or upgrade lifecycle lane")
    observations, reports, identities, file_ids = [], {}, {}, set()
    inputs = [("clean", clean_path), ("upgrade", upgrade_path)]
    if repair_path is not None:
        inputs.append(("repair", repair_path))
    for label, path in inputs:
        try:
            size, digest, stamp, raw = reader["measure"](path, reader["MAX_JSON"], collect=True)
        except OSError:
            # An OS error can contain the operator's complete private evidence path.
            raise ValueError(f"{label}: report is missing or unreadable") from None
        # Size and times are observations, not identity. A rewrite does not turn
        # one inode (including distinct hardlink paths) into a separate report.
        identity = stamp[:2]
        if identity in file_ids:
            raise ValueError("acceptance inputs require distinct report files")
        file_ids.add(identity)
        observations.append((label, path, digest, stamp))
        reports[label] = reader["decode_json"](raw)
        identities[label] = {"sizeBytes": size, "sha256": digest}

    result = evaluate(current, previous, reports["clean"], reports["upgrade"],
                      not_before=not_before, baseline=baseline, candidate_product_version=candidate_product_version)
    changed = set()
    for label, path, digest, stamp in observations:
        try:
            _, final_digest, final_stamp, _ = reader["measure"](path, reader["MAX_JSON"])
            unchanged = (digest, stamp) == (final_digest, final_stamp)
        except (OSError, ValueError, RuntimeError):
            unchanged = False
        if not unchanged:
            changed.add(label)
    # A later report read can outlive an earlier one. Observe metadata
    # after the final content read too, without claiming an atomic snapshot.
    for label, path, _, stamp in observations:
        if label not in changed:
            try:
                unchanged = reader["_same_regular_file"](path, stamp)
            except (OSError, ValueError, RuntimeError):
                unchanged = False
            if not unchanged:
                changed.add(label)
        if label != "repair" and label in changed:
            result["status"] = "FAIL"
            result["failures"].append(f"{label}: report changed before evidence validation completed")
    if repair_path is not None:
        if result["status"] != "PASS":
            problems = ["passing lifecycle evidence is required for repair consistency"]
        else:
            problems = repair_observation_failures(reports["repair"], current, reports[repair_lane]["runId"],
                                                   identities[repair_lane], reports[repair_lane])
        if "repair" in changed:
            problems.append("repair report changed before evidence validation completed")
        repair = {"scope": "missing installed CLI observation consistency only", "lane": repair_lane,
                  "status": "FAIL" if problems else "PASS", "failures": problems}
        if problems:
            result["status"] = "FAIL"
        else:
            repair["reportSha256"] = identities["repair"]["sha256"]
            repair["lifecycleReportSha256"] = identities[repair_lane]["sha256"]
        result["repairObservation"] = repair
    return result

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--current-sha256", required=True)
    parser.add_argument("--current-size-bytes", type=int, required=True)
    parser.add_argument("--previous-sha256")
    parser.add_argument("--previous-size-bytes", type=int)
    parser.add_argument("--msi-baseline", choices=NAMED_BASELINES,
                        help="select the exact published image for a named historical migration")
    parser.add_argument("--clean-report", type=Path, required=True)
    parser.add_argument("--upgrade-report", type=Path, required=True)
    parser.add_argument("--candidate-msi-product-version",
                        help="require the declared upgrade candidate ProductVersion to match the intended release")
    parser.add_argument("--msi-not-before-utc", help="optional cutoff: YYYY-MM-DDTHH:MM:SSZ")
    parser.add_argument("--repair-report", type=Path, help="optionally check the separate repair observation")
    parser.add_argument("--repair-lane", choices=("clean", "upgrade"),
                        help="which exact lifecycle report produced the repair observation")
    args = parser.parse_args()
    current = {"sha256": args.current_sha256, "sizeBytes": args.current_size_bytes}
    previous = None
    if args.previous_sha256 is not None or args.previous_size_bytes is not None:
        previous = {"sha256": args.previous_sha256, "sizeBytes": args.previous_size_bytes}
        if args.msi_baseline is not None:
            parser.error("--msi-baseline cannot be combined with explicit previous MSI identity")
    if args.msi_baseline is None and not valid_identity(previous):
        parser.error("previous MSI identity requires both a positive integer length and lowercase SHA-256")
    try:
        cutoff = parse_utc_stamp(args.msi_not_before_utc) if args.msi_not_before_utc is not None else None
        result = evaluate_report_files(current, previous, args.clean_report, args.upgrade_report, cutoff,
                                       baseline=args.msi_baseline, repair_path=args.repair_report,
                                       candidate_product_version=args.candidate_msi_product_version,
                                       repair_lane=args.repair_lane)
    except (OSError, ValueError, RuntimeError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2))
    return 0 if result["status"] == "PASS" else 1


if __name__ == "__main__":
    raise SystemExit(main())
