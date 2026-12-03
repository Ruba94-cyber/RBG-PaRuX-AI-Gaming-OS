#!/usr/bin/env python3
"""Cross-check separate Windows package reports against exact candidate bytes.

This reads bounded local inputs and emits a summary to stdout. It does not run
installers, launch PaRuX, adjudicate the Windows host, or certify the release.
"""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import runpy

HERE = Path(__file__).resolve().parent
INVENTORY = runpy.run_path(str(HERE / "inventory-pre-signing-candidate.py"))
MSI = runpy.run_path(str(HERE / "check-msi-lifecycle-evidence.py"))
CORPORATE_SCENE = "synthetic-corpus offline package; clean-machine certification is separate"
CORPORATE_STAGES = (
    "portable_stage_killrecovery",
    "portable_stage_unicode",
    "portable_stage_readonly",
    "portable_stage_lowmemory",
)
RUN_ID = re.compile(r"([0-9]{8}T[0-9]{6}Z)-[0-9a-f]{32}\Z")


def lane(status, reasons=(), timestamp="NOT AVAILABLE"):
    return {"status": status, "reasons": list(reasons), "timestampEvidence": timestamp}


def checked_input(artifact):
    if (artifact is not None and artifact.get("receiptBinding") == "MATCHED SUPPLIED RECEIPT"
            and not artifact["blockers"]):
        return {"sizeBytes": artifact["sizeBytes"], "sha256": artifact["sha256"]}
    return None


def validate_msi(report, current, previous, is_upgrade):
    schema = report.get("evidenceVersion")
    if type(schema) is not int or schema != 2:
        return lane("FAIL", ["unsupported MSI evidence schema"])
    if not MSI["matches_identity"](report.get("currentInput"), current):
        return lane("FAIL", ["tested MSI bytes differ from the exact candidate"])
    if is_upgrade:
        if not MSI["matches_identity"](report.get("previousInput"), previous):
            return lane("FAIL", ["tested previous MSI bytes differ from the trusted baseline"])
    elif "previousInput" not in report or report["previousInput"] is not None:
        return lane("FAIL", ["clean MSI lane must explicitly have no previous input"])
    specific = MSI["UPGRADE_GATES"] if is_upgrade else MSI["CLEAN_GATES"]
    problems = [f"{key} must report {status}" for key, status in (MSI["COMMON_GATES"] | specific).items()
                if report.get(key) != status]
    return lane("FAIL" if problems else "PASS", problems, "NOT RECORDED BY MSI HARNESS")


def validate_corporate(report, candidate_zip, revision, cutoff):
    schema = report.get("schemaVersion")
    if type(schema) is not int or schema != 1 or report.get("scope") != CORPORATE_SCENE:
        return lane("FAIL", ["unsupported Corporate evidence schema or scope"])
    package = report.get("package")
    if (not isinstance(package, dict) or package.get("manifestSourceCommit") != revision
            or package.get("sha256") != candidate_zip["sha256"]):
        return lane("FAIL", ["tested Corporate ZIP or source revision differs from the exact candidate"])
    run_id = report.get("runId")
    match = RUN_ID.fullmatch(run_id) if isinstance(run_id, str) else None
    try:
        timestamp = datetime.strptime(match[1], "%Y%m%dT%H%M%SZ").replace(tzinfo=timezone.utc) if match else None
    except ValueError:
        timestamp = None
    if timestamp is None or timestamp > datetime.now(timezone.utc):
        return lane("FAIL", ["invalid Corporate run timestamp declaration"])
    if cutoff is not None and timestamp < cutoff:
        return lane("FAIL", ["Corporate run predates the requested evidence cutoff"], "DECLARED BUT STALE")
    time_evidence = "DECLARED; MEETS CUTOFF" if cutoff else "DECLARED; NO CUTOFF REQUESTED"
    if report.get("status") == "NOT RUN":
        return lane("NOT RUN", ["Corporate acceptance enforcement did not run"], time_evidence)
    problems = []
    if report.get("status") != "PASS":
        problems.append("Corporate acceptance did not report PASS")
    if type(report.get("acceptanceFailureCount")) is not int or report["acceptanceFailureCount"] != 0:
        problems.append("Corporate acceptance failures were reported or not counted")
    stages = report.get("stages")
    for key in CORPORATE_STAGES:
        if not isinstance(stages, dict) or stages.get(key) != "PASS":
            problems.append(f"{key} must report PASS")
    return lane("FAIL" if problems else "PASS", problems, time_evidence)


def collect(plan, clean_name=None, upgrade_name=None, corporate_name=None, previous=None, cutoff=None):
    inventory = INVENTORY["inventory"](plan)
    root = plan.resolve(strict=True).parent
    eligible = {entry["distribution"]: checked_input(entry) for entry in inventory["artifacts"]}
    current = eligible["windows-msi"]
    corporate_zip = eligible["corporate-portable"]
    seen = set()

    def read_report(name):
        selected = INVENTORY["relative_file"](root, name, ".json")
        _, _, identity, raw = INVENTORY["measure"](selected, INVENTORY["MAX_JSON"], collect=True)
        if identity in seen:
            raise ValueError("report reused across incompatible acceptance lanes")
        seen.add(identity)
        result = INVENTORY["decode_json"](raw)
        if not isinstance(result, dict):
            raise ValueError("report is not a JSON object")
        return result

    def evaluate(name, binding, check, blocker):
        if name is None:
            return lane("NOT RUN", ["no lane report supplied"])
        if binding is None:
            return lane("BLOCKED", [blocker])
        try:
            return check(read_report(name))
        except (OSError, ValueError, RuntimeError):
            return lane("FAIL", ["report is missing, unreadable, reused, or malformed"])

    clean = evaluate(clean_name, current, lambda report: validate_msi(report, current, None, False),
                     "candidate MSI bytes and producer receipt did not match")
    upgrade = evaluate(upgrade_name, current, lambda report: (
        lane("BLOCKED", ["trusted distinct previous MSI identity is required"])
        if not MSI["valid_identity"](previous) or current["sha256"] == previous["sha256"]
        else validate_msi(report, current, previous, True)),
        "candidate MSI bytes and producer receipt did not match")
    corporate = evaluate(corporate_name, corporate_zip,
                         lambda report: validate_corporate(report, corporate_zip, inventory["sourceCommit"], cutoff),
                         "candidate Corporate ZIP bytes and producer receipt did not match")
    lanes = {"msiClean": clean, "msiUpgrade": upgrade, "corporateSyntheticPackage": corporate}
    statuses = {result["status"] for result in lanes.values()}
    return {
        "schemaVersion": 1,
        "scope": "supplied Windows package acceptance report consistency only",
        "sourceCommit": inventory["sourceCommit"],
        "collectionStatus": "REPORTS MATCHED" if statuses == {"PASS"} else
            "INCONSISTENT" if "FAIL" in statuses else "BLOCKED",
        "lanes": lanes,
        "outsideScope": {
            "reportAuthenticity": "NOT VERIFIED",
            "nativeHostIndependence": "NOT VERIFIED",
            "cleanOfflineCorporateHost": "NOT VERIFIED",
            "windowsDevelopmentAndInteractiveSuites": "NOT EVALUATED",
            "physicalGamingAndAndroidAcceptance": "NOT EVALUATED",
            "releaseReadiness": "NOT EVALUATED",
        },
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("candidate_plan", type=Path)
    parser.add_argument("--msi-clean", help="JSON summary relative to the candidate plan's directory")
    parser.add_argument("--msi-upgrade", help="separate upgrade JSON summary relative to candidate plan")
    parser.add_argument("--corporate", help="Corporate synthetic run summary relative to candidate plan")
    parser.add_argument("--previous-msi-sha256", help="trusted previously accepted MSI manifest digest")
    parser.add_argument("--previous-msi-size-bytes", type=int)
    parser.add_argument("--corporate-not-before-utc", help="optional cutoff: YYYY-MM-DDTHH:MM:SSZ")
    args = parser.parse_args()
    previous = None
    if args.previous_msi_sha256 is not None or args.previous_msi_size_bytes is not None:
        previous = {"sizeBytes": args.previous_msi_size_bytes, "sha256": args.previous_msi_sha256}
        if not MSI["valid_identity"](previous):
            parser.error("previous MSI identity requires both a positive integer length and lowercase SHA-256")
    cutoff = None
    if args.corporate_not_before_utc is not None:
        try:
            cutoff = datetime.strptime(args.corporate_not_before_utc, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
        except ValueError:
            parser.error("invalid UTC cutoff")
    try:
        result = collect(args.candidate_plan, args.msi_clean, args.msi_upgrade, args.corporate, previous, cutoff)
    except (OSError, ValueError, RuntimeError):
        print(json.dumps({"schemaVersion": 1, "collectionStatus": "BLOCKED",
                          "reason": "candidate plan is missing, unreadable, or invalid"}))
        return 2
    print(json.dumps(result, indent=2))
    return 0 if result["collectionStatus"] == "REPORTS MATCHED" else 1


if __name__ == "__main__":
    raise SystemExit(main())
