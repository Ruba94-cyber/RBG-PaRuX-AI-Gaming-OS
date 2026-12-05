#!/usr/bin/env python3
"""Check that the two native MSI acceptance reports cover the intended MSI bytes.

This consumes evidence; it does not install an MSI or establish overall release readiness.
"""
import argparse
import json
from pathlib import Path
import re
import runpy


SHA256 = re.compile(r"[0-9a-f]{64}")
UPGRADE_CODE = re.compile(r"\{[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\}")
PRODUCT_VERSION = re.compile(r"[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}")
EMPTY_UPGRADE_CODE = "{00000000-0000-0000-0000-000000000000}"
EVIDENCE_VERSION = 4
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


def valid_identity(value):
    return (
        isinstance(value, dict)
        and type(value.get("sizeBytes")) is int
        and value["sizeBytes"] > 0
        and isinstance(value.get("sha256"), str)
        and SHA256.fullmatch(value["sha256"]) is not None
    )


def matches_identity(actual, expected):
    return valid_identity(actual) and all(actual[k] == expected[k] for k in ("sha256", "sizeBytes"))


def _product_version(value):
    if not isinstance(value, str) or PRODUCT_VERSION.fullmatch(value) is None:
        return None
    parts = tuple(map(int, value.split(".")))
    return parts if all(part <= limit for part, limit in zip(parts, (255, 255, 65535))) else None


def valid_upgrade_pair(report, is_upgrade):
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
    return (isinstance(family, str) and UPGRADE_CODE.fullmatch(family) is not None
            and family != EMPTY_UPGRADE_CODE and current is not None
            and previous is not None and current > previous)


def evaluate(current, previous, clean, upgrade):
    if not valid_identity(current) or not valid_identity(previous):
        raise ValueError("Both expected MSI inputs need a positive integer size and a lower-case SHA-256.")
    if current["sha256"] == previous["sha256"]:
        raise ValueError("The candidate MSI and previously accepted MSI must have different hashes.")

    failures = []
    for label, report, specific_gates in (
        ("clean", clean, CLEAN_GATES),
        ("upgrade", upgrade, UPGRADE_GATES),
    ):
        if not isinstance(report, dict) or type(report.get("evidenceVersion")) is not int or report["evidenceVersion"] != EVIDENCE_VERSION:
            failures.append(f"{label}: missing or unsupported MSI evidence schema")
            continue
        for key, expected in (COMMON_GATES | specific_gates).items():
            if report.get(key) != expected:
                failures.append(f"{label}: {key} must report {expected}")
        if not valid_upgrade_pair(report, label == "upgrade"):
            failures.append(f"{label}: MSI upgrade pair declaration is missing or inconsistent")
        if not matches_identity(report.get("currentInput"), current):
            failures.append(f"{label}: tested candidate MSI bytes do not match")
        if "previousInput" not in report:
            failures.append(f"{label}: previousInput declaration is missing")
        elif label == "clean" and report["previousInput"] is not None:
            failures.append("clean: the clean lane must not have a previous MSI input")
        elif label == "upgrade" and not matches_identity(report["previousInput"], previous):
            failures.append("upgrade: tested previous MSI bytes do not match")

    return {
        "scope": "MSI lifecycle evidence only",
        "status": "FAIL" if failures else "PASS",
        "failures": failures,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--current-sha256", required=True)
    parser.add_argument("--current-size-bytes", type=int, required=True)
    parser.add_argument("--previous-sha256", required=True)
    parser.add_argument("--previous-size-bytes", type=int, required=True)
    parser.add_argument("--clean-report", type=Path, required=True)
    parser.add_argument("--upgrade-report", type=Path, required=True)
    args = parser.parse_args()
    current = {"sha256": args.current_sha256, "sizeBytes": args.current_size_bytes}
    previous = {"sha256": args.previous_sha256, "sizeBytes": args.previous_size_bytes}
    try:
        # Share the package collector's input bounds and strict UTF-8/BOM JSON
        # decoder, so the standalone CLI cannot credit weaker report inputs.
        reader = runpy.run_path(str(Path(__file__).with_name("inventory-pre-signing-candidate.py")))
        def read_report(path):
            _, _, identity, raw = reader["measure"](path, reader["MAX_JSON"], collect=True)
            return identity, reader["decode_json"](raw)

        clean_identity, clean = read_report(args.clean_report)
        upgrade_identity, upgrade = read_report(args.upgrade_report)
        if clean_identity == upgrade_identity:
            raise ValueError("the two acceptance lanes require distinct report files")
        result = evaluate(current, previous, clean, upgrade)
    except (OSError, ValueError, RuntimeError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2))
    return 0 if result["status"] == "PASS" else 1


if __name__ == "__main__":
    raise SystemExit(main())
