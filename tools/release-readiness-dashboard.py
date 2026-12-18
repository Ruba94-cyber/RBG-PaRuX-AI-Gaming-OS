#!/usr/bin/env python3
"""Evaluate an explicit PaRuX candidate evidence ledger; does not execute tests."""
import argparse
from collections import Counter
from datetime import datetime
import hashlib
import json
import math
from pathlib import Path
import re
import runpy
import sys

GATES = (
    "requirements", "gap_closure", "mandatory_tests", "ai", "gaming", "corporate",
    "ux", "security", "performance", "packaging", "documentation", "repository",
)
STATES = {"PASS", "FAIL", "NOT RUN", "BLOCKED", "NOT APPLICABLE"}
OPEN_STATES = ("FAIL", "BLOCKED", "NOT RUN")
SHA = re.compile(r"[0-9a-f]{40}")
SHA256 = re.compile(r"[0-9a-f]{64}")
MINIMUM_CRITICAL_BRANCH_PERCENT = 90
MAX_LEDGER_BYTES = 16 * 1024 * 1024
MAX_LEDGER_DEPTH = 64


def strict_json_object(items):
    result = {}
    for key, value in items:
        if key in result:
            raise ValueError("duplicate JSON property")
        result[key] = value
    return result


def reject_nonfinite(_token):
    raise ValueError("non-finite JSON number")


def bound_json_depth(data):
    # Check before handing the input to the recursive JSON decoder. Structural
    # bytes inside strings (including escaped quotes) are not members.
    depth, quoted, escaped = 0, False, False
    for byte in data:
        if quoted:
            if escaped:
                escaped = False
            elif byte == 92:
                escaped = True
            elif byte == 34:
                quoted = False
        elif byte == 34:
            quoted = True
        elif byte in (91, 123):
            depth += 1
            if depth > MAX_LEDGER_DEPTH:
                raise ValueError("JSON nesting exceeds the ledger limit")
        elif byte in (93, 125):
            depth -= 1
            if depth < 0:
                raise ValueError("invalid JSON structure")


def read_ledger(path, expected_sha256=None):
    with path.open("rb") as file:
        data = file.read(MAX_LEDGER_BYTES + 1)
    if len(data) > MAX_LEDGER_BYTES:
        raise ValueError("ledger exceeds byte limit")
    if expected_sha256 is not None and hashlib.sha256(data).hexdigest() != expected_sha256:
        raise ValueError("reviewed scope SHA-256 does not match the catalog")
    bound_json_depth(data)
    try:
        ledger = json.loads(
            data.decode("utf-8"), object_pairs_hook=strict_json_object,
            parse_constant=reject_nonfinite,
        )
        # The decoder accepts isolated escaped UTF-16 surrogates. Refuse them
        # anywhere in the ledger, including fields not printed by the dashboard.
        def validate(value):
            if isinstance(value, str):
                value.encode("utf-8")
            elif isinstance(value, dict):
                for key, child in value.items():
                    key.encode("utf-8")
                    validate(child)
            elif isinstance(value, list):
                for child in value:
                    validate(child)
            elif isinstance(value, float) and not math.isfinite(value):
                raise ValueError("non-finite JSON number")

        validate(ledger)
    except UnicodeError as error:
        raise ValueError("invalid Unicode in evidence JSON") from error
    except RecursionError as error:
        raise ValueError("JSON nesting exceeds the parser limit") from error
    return ledger


def percentage(passed, total):
    if not total:
        return None
    if passed == total:
        return 100.0
    # A near-complete run may round to 100.00 at two decimal places.
    # Reserve that display value for actual complete execution or success.
    return min(round(100 * passed / total, 2), 99.99)



def critical_coverage(record, candidate):
    """Treat the numeric floor as its own evidence requirement, not a counted test."""
    if record is None:
        return {"status": "NOT RUN", "minimumPercent": MINIMUM_CRITICAL_BRANCH_PERCENT}
    if not isinstance(record, dict):
        raise ValueError("criticalBranchCoverage must be an object or null")
    covered, total = record.get("covered"), record.get("total")
    if type(covered) is not int or type(total) is not int or not 0 <= covered <= total or total == 0:
        raise ValueError("criticalBranchCoverage requires valid integer branch counts")
    evidence = record.get("evidence")
    if candidate is None or record.get("commit") != candidate or not isinstance(evidence, str) or not evidence.strip():
        raise ValueError("criticalBranchCoverage requires evidence for the candidate commit")
    # Decide from exact counts, never from a rounded display percentage.
    passed = 100 * covered >= MINIMUM_CRITICAL_BRANCH_PERCENT * total
    return {
        "status": "PASS" if passed else "FAIL",
        "minimumPercent": MINIMUM_CRITICAL_BRANCH_PERCENT,
        "covered": covered,
        "total": total,
        "percent": (percentage(covered, total) if passed
                    else min(percentage(covered, total), MINIMUM_CRITICAL_BRANCH_PERCENT - 0.01)),
        "evidence": evidence,
    }

def branch_inventory(rows):
    if not isinstance(rows, list) or not rows:
        raise ValueError("critical coverage scope requires a nonempty class inventory")
    result = {}
    for item in rows:
        if not isinstance(item, dict) or set(item) != {"package", "class", "file", "branches"}:
            raise ValueError("invalid critical coverage scope row")
        key = tuple(item[field] for field in ("package", "class", "file"))
        branches = item["branches"]
        if (any(not isinstance(value, str) or not value.strip() for value in key)
                or key in result or type(branches) is not int or branches <= 0):
            raise ValueError("invalid or duplicate critical coverage scope row")
        result[key] = branches
    return result


def candidate_coverage(record, candidate, coverage_bytes, coverage_scope):
    """Credit candidate counts only when the exact original report was parsed."""
    computed = critical_coverage(record, candidate)
    if record is None:
        if coverage_bytes is not None or coverage_scope is not None:
            raise ValueError("coverage inputs supplied without a candidate coverage record")
        return computed
    if coverage_bytes is None:
        return {**computed, "status": "BLOCKED", "reportBinding": "NOT SUPPLIED"}
    expected = record.get("reportSha256")
    if not isinstance(expected, str) or not SHA256.fullmatch(expected):
        raise ValueError("candidate coverage requires the lower-case SHA-256 of the original report")
    if hashlib.sha256(coverage_bytes).hexdigest() != expected:
        raise ValueError("coverage report SHA-256 does not match the candidate ledger")
    checker = runpy.run_path(str(Path(__file__).with_name("validation-runs") / "check-branch-coverage.py"))
    actual = checker["evaluate"](coverage_bytes, MINIMUM_CRITICAL_BRANCH_PERCENT, require_branch_details=True,
                                 include_inventory=True)
    if (actual["branchesCovered"], actual["branchesTotal"]) != (computed["covered"], computed["total"]):
        raise ValueError("coverage report branch counts do not match the candidate ledger")
    if coverage_scope is None:
        return {**computed, "status": "BLOCKED", "reportBinding": "MATCHED SUPPLIED REPORT",
                "scopeBinding": "NOT SUPPLIED"}
    if (not isinstance(coverage_scope, dict) or set(coverage_scope) != {"scopeVersion", "candidateCommit", "classes"}
            or type(coverage_scope["scopeVersion"]) is not int or coverage_scope["scopeVersion"] != 1
            or coverage_scope["candidateCommit"] != candidate):
        raise ValueError("reviewed critical coverage scope does not bind to the candidate commit")
    if branch_inventory(coverage_scope["classes"]) != branch_inventory(actual["branchInventory"]):
        raise ValueError("coverage report classes or denominators do not match the reviewed critical coverage scope")
    return {**computed, "status": actual["status"], "percent": float(actual["percent"]),
            "reportSha256": expected, "reportBinding": "MATCHED SUPPLIED REPORT",
            "scopeBinding": "MATCHED CLASS DENOMINATORS", "branchDetails": actual["branchDetails"]}



def linux_diagnostics(record):
    """Display development evidence without granting candidate status."""
    if record is None:
        return None
    if not isinstance(record, dict) or set(record) - {"broadRun", "criticalBranchCoverage"}:
        raise ValueError("linuxDiagnostics has unsupported fields")

    def receipt(item, label):
        if not isinstance(item, dict):
            raise ValueError(f"{label} must be an object")
        commit, evidence = item.get("commit"), item.get("evidence")
        if not isinstance(commit, str) or not SHA.fullmatch(commit):
            raise ValueError(f"{label} requires a full lower-case Git SHA")
        if not isinstance(evidence, str) or not evidence.strip():
            raise ValueError(f"{label} requires an evidence reference")
        return {"commit": commit, "evidence": evidence}

    result = {"scope": "Managed Linux diagnostics only; not candidate acceptance."}
    broad = record.get("broadRun")
    if broad is not None:
        row = receipt(broad, "broadRun")
        counts = {key: broad.get(key) for key in ("discovered", "passed", "failed", "skipped")}
        if any(type(value) is not int or not 0 <= value <= 10 ** 9 for value in counts.values()):
            raise ValueError("broadRun requires bounded integer row counts")
        accounted = counts["passed"] + counts["failed"] + counts["skipped"]
        if not 0 < counts["discovered"] or accounted > counts["discovered"]:
            raise ValueError("broadRun has inconsistent discovery and result counts")
        missing = counts["discovered"] - accounted
        result["broadRun"] = {**row, **counts, "unaccounted": missing, "status": (
            "INCOMPLETE" if missing else "FAIL" if counts["failed"] else
            "PASS WITH EXPLICIT SKIPS" if counts["skipped"] else "PASS"
        )}

    coverage = record.get("criticalBranchCoverage")
    if coverage is not None:
        row = receipt(coverage, "Linux diagnostic criticalBranchCoverage")
        result["criticalBranchCoverage"] = {**row, **critical_coverage(coverage, row["commit"])}
    return result


THROTTLED_TIMESTAMP = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}Z")
THROTTLED_INVOCATION = re.compile(r"[0-9a-f]{32}")
THROTTLED_BATCH_NAME = re.compile(r"[A-Z]|other-namespaces", re.ASCII)


def throttled_diagnostic(report, candidate):
    """Show reported Windows managed-test evidence without advancing any gate."""
    fields = {"schemaVersion", "kind", "sourceCommit", "cleanSource", "startedUtc", "updatedUtc",
              "completedUtc", "status", "stage", "batches", "nativeHardwareAcceptance"}
    if (not isinstance(report, dict) or not fields <= set(report) <= fields | {"invocationId"}
            or type(report["schemaVersion"]) is not int or report["schemaVersion"] != 1
            or report["kind"] != "server-throttled-diagnostic"
            or report["nativeHardwareAcceptance"] != "NOT RUN"
            or type(report["cleanSource"]) is not bool
            or not isinstance(report["sourceCommit"], str) or not SHA.fullmatch(report["sourceCommit"])):
        raise ValueError("invalid throttled server diagnostic header")
    # The foreground wrapper passes an opaque invocation ID to the actual child.
    # This display-only reader can validate its shape but cannot attest ownership
    # or freshness; do not emit it or grant candidate/native release credit.
    if "invocationId" in report and (not isinstance(report["invocationId"], str)
                                     or not THROTTLED_INVOCATION.fullmatch(report["invocationId"])):
        raise ValueError("invalid throttled server diagnostic invocation identity")

    def utc_stamp(value):
        if not isinstance(value, str) or not THROTTLED_TIMESTAMP.fullmatch(value):
            raise ValueError("invalid UTC timestamp in throttled diagnostic")
        # Validate the calendar date, but retain the original 100 ns precision
        # for chronological comparisons rather than truncating to microseconds.
        datetime.fromisoformat(value[:-1] + "+00:00")
        return value

    status, stage = report["status"], report["stage"]
    if (status not in ("IN_PROGRESS", "PASS", "PASS_WITH_SKIPS", "FAIL", "BLOCKED")
            or stage not in ("cpu-preflight", "build-memory", "build", "discovery", "results", "batch-memory")):
        raise ValueError("invalid throttled diagnostic stage or status")
    started, updated = utc_stamp(report["startedUtc"]), utc_stamp(report["updatedUtc"])
    completed = report["completedUtc"]
    if (started > updated or (status == "IN_PROGRESS" and completed is not None)
            or (status != "IN_PROGRESS" and utc_stamp(completed) != updated)):
        raise ValueError("inconsistent throttled diagnostic timestamps")

    batches = report["batches"]
    if not isinstance(batches, list) or len(batches) > 27:
        raise ValueError("invalid throttled diagnostic batch inventory")

    states, names = Counter(), set()
    observed = {"fresh": {"batches": 0, "passedResults": 0, "skippedResults": 0},
                "reused": {"batches": 0, "passedResults": 0, "skippedResults": 0}}
    expected = 0
    for row in batches:
        if not isinstance(row, dict) or set(row) != {"name", "expectedMethods", "status", "reused",
                                                    "passed", "skipped", "total"}:
            raise ValueError("invalid throttled diagnostic batch")
        name, methods, state, reused = row["name"], row["expectedMethods"], row["status"], row["reused"]
        if (not isinstance(name, str) or not THROTTLED_BATCH_NAME.fullmatch(name) or name in names
                or type(methods) is not int or not 1 <= methods <= 150_000
                or state not in ("NOT RUN", "RUNNING", "FAIL", "PASS", "PASS_WITH_SKIPS")
                or type(reused) is not bool):
            raise ValueError("invalid or duplicate throttled diagnostic batch")
        names.add(name)
        states[state] += 1
        expected += methods
        counts = row["passed"], row["skipped"], row["total"]
        if state in ("PASS", "PASS_WITH_SKIPS"):
            if any(type(n) is not int or not 0 <= n <= 2_147_483_647 for n in counts):
                raise ValueError("throttled passing batch lacks coherent result counts")
            passed, skipped, total = counts
            if (passed <= 0 or total != passed + skipped or total < methods
                    or (skipped > 0) != (state == "PASS_WITH_SKIPS")
                    or (reused and not report["cleanSource"])):
                raise ValueError("throttled passing batch lacks coherent result counts")
            summary = observed["reused" if reused else "fresh"]
            summary["batches"] += 1
            summary["passedResults"] += passed
            summary["skippedResults"] += skipped
        elif reused or any(n is not None for n in counts):
            raise ValueError("non-passing throttled batch cannot claim result counts")

    if (expected > 150_000 or states["RUNNING"] > 1 or (batches and stage not in ("results", "batch-memory", "discovery"))
            or (status in ("PASS", "PASS_WITH_SKIPS")
                and (stage != "results" or not batches
                     or states["PASS"] + states["PASS_WITH_SKIPS"] != len(batches)
                     or (states["PASS_WITH_SKIPS"] > 0) != (status == "PASS_WITH_SKIPS")))):
        raise ValueError("throttled diagnostic summary contradicts its batches")

    return {
        "scope": "Managed server tests only; does not change candidate release gates.",
        "sourceCommit": report["sourceCommit"], "cleanSource": report["cleanSource"],
        "matchesCandidateCommit": candidate is not None and report["sourceCommit"] == candidate,
        "sourceStatus": status, "stage": stage, "updatedUtc": updated,
        "nativeHardwareAcceptance": "NOT RUN",
        "expectedMethods": expected,
        "batchStates": {state: states[state] for state in ("NOT RUN", "RUNNING", "FAIL", "PASS", "PASS_WITH_SKIPS")},
        "reportedResults": observed,
    }


def reviewed_scope(catalog):
    if (not isinstance(catalog, dict) or set(catalog) != {"scopeVersion", "checks"}
            or type(catalog.get("scopeVersion")) is not int or catalog["scopeVersion"] != 1
            or not isinstance(catalog.get("checks"), list)):
        raise ValueError("reviewed scope needs a version 1 check catalog")
    result = {}
    for entry in catalog["checks"]:
        if not isinstance(entry, dict) or not {"id", "gate"} <= set(entry) <= {"id", "gate", "excludedReason"}:
            raise ValueError("invalid reviewed scope check")
        key, gate = entry["id"], entry["gate"]
        reason = entry.get("excludedReason")
        if (not isinstance(key, str) or not key.strip() or key in result or gate not in GATES
                or ("excludedReason" in entry and (not isinstance(reason, str) or not reason.strip()))):
            raise ValueError("invalid or duplicate reviewed scope check")
        result[key] = (gate, reason)
    return result


def evaluate(ledger, catalog=None, coverage_bytes=None, coverage_scope=None, *, explain=False):
    if not isinstance(ledger, dict):
        raise ValueError("evidence ledger must be an object")
    candidate = ledger.get("candidateCommit")
    if candidate is not None and (not isinstance(candidate, str) or not SHA.fullmatch(candidate)):
        raise ValueError("candidateCommit must be a full lower-case Git SHA or null")
    frozen = ledger.get("scopeFrozen")
    if not isinstance(frozen, bool):
        raise ValueError("scopeFrozen must be a Boolean")
    checks = ledger.get("checks")
    if not isinstance(checks, list):
        raise ValueError("checks must be an array")
    if frozen and catalog is None:
        raise ValueError("frozen ledger requires a separately reviewed scope catalog")
    scope = reviewed_scope(catalog) if frozen else None
    totals = {gate: Counter() for gate in GATES}
    open_checks = {gate: {state: [] for state in OPEN_STATES} for gate in GATES} if explain else None
    ids = set()
    for check in checks:
        if not isinstance(check, dict):
            raise ValueError("check must be an object")
        key, gate = check.get("id"), check.get("gate")
        status = check.get("status")
        if (not isinstance(key, str) or not key.strip() or key in ids or gate not in GATES
                or not isinstance(status, str) or status not in STATES):
            raise ValueError(f"duplicate or invalid check: {key!r}")
        ids.add(key)
        if status in ("PASS", "FAIL"):
            proof = check.get("evidence")
            if not isinstance(proof, str) or not proof.strip() or candidate is None or check.get("commit") != candidate:
                raise ValueError(f"check {key} marked {status} has no evidence for the candidate commit")
        if status == "NOT APPLICABLE":
            reason = check.get("reason")
            if not isinstance(reason, str) or not reason.strip():
                raise ValueError(f"out-of-scope check {key} must have a reason")
        if scope is not None:
            exclusion = check.get("reason") if status == "NOT APPLICABLE" else None
            if scope.get(key) != (gate, exclusion):
                raise ValueError(f"check does not match reviewed scope: {key!r}")
        totals[gate][status] += 1
        if open_checks is not None and status in OPEN_STATES:
            open_checks[gate][status].append(key)
    if scope is not None and ids != set(scope):
        raise ValueError("evidence ledger omits checks from the reviewed scope")

    def summary(count):
        eligible = sum(count[s] for s in ("PASS", "FAIL", "NOT RUN", "BLOCKED"))
        executed = count["PASS"] + count["FAIL"]
        return {
            "eligible": eligible,
            "passed": count["PASS"],
            "failed": count["FAIL"],
            "blocked": count["BLOCKED"],
            "notRun": count["NOT RUN"],
            "notApplicable": count["NOT APPLICABLE"],
            "completionPercent": percentage(count["PASS"], eligible) if frozen else None,
            "executed": executed,
        }

    gates = {gate: summary(count) for gate, count in totals.items()}
    for gate, row in gates.items():
        row["verified"] = frozen and row["eligible"] > 0 and row["eligible"] == row["passed"]
    mandatory = gates["mandatory_tests"]
    coverage = candidate_coverage(ledger.get("criticalBranchCoverage"), candidate, coverage_bytes, coverage_scope)
    mandatory["verified"] = mandatory["verified"] and coverage["status"] == "PASS"
    # A pass rate among executed tests is not the fraction of all required tests executed.
    mandatory["executionPercent"] = percentage(mandatory["executed"], mandatory["eligible"]) if frozen else None
    mandatory["passRateAmongExecutedPercent"] = percentage(mandatory["passed"], mandatory["executed"])
    unverified = [gate for gate, row in gates.items() if not row["verified"]]
    ready = candidate is not None and not unverified
    # Equal weighting makes the denominator auditable and prevents a large
    # passing test group from outweighing an unmet native or packaging gate.
    readiness = percentage(len(gates) - len(unverified), len(gates)) if frozen and candidate is not None else None
    dashboard = {
        "candidateCommit": candidate,
        "scopeFrozen": frozen,
        "releaseReadiness": "VERIFIED — READY FOR SIGNING" if ready else "NOT READY",
        "releaseReadinessPercent": readiness,
        "unverifiedGates": unverified,
        "criticalBranchCoverage": coverage,
        "linuxDiagnostics": linux_diagnostics(ledger.get("linuxDiagnostics")),
        "gates": gates,
    }

    if open_checks is not None:
        # Keep the reviewed check identifiers, not evidence references or exclusions.
        # An empty list under a gate does not imply completion: structural reasons
        # and the numerical coverage requirement are tracked separately.
        dashboard["readinessDetails"] = {
            "globalBlockers": ([] if frozen else ["SCOPE_NOT_FROZEN"])
                              + ([] if candidate is not None else ["CANDIDATE_COMMIT_NOT_SET"]),
            "unverifiedGates": {
                gate: {
                    "pendingChecks": {state: sorted(open_checks[gate][state]) for state in OPEN_STATES},
                    "gateBlockers": (
                        ([] if gates[gate]["eligible"] else ["NO_ELIGIBLE_CHECKS"])
                        + (["CRITICAL_BRANCH_COVERAGE_" + coverage["status"].replace(" ", "_")]
                           if gate == "mandatory_tests" and coverage["status"] != "PASS" else [])
                    ),
                }
                for gate in unverified
            },
        }
    return dashboard


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ledger", type=Path, help="Candidate evidence JSON")
    parser.add_argument("--scope-catalog", type=Path, help="Separately reviewed check catalog for frozen scope")
    parser.add_argument("--scope-sha256", help="Approved lower-case SHA-256 of exact catalog bytes")
    parser.add_argument("--critical-coverage-report", type=Path, help="Original candidate Cobertura XML file")
    parser.add_argument("--critical-coverage-scope", type=Path, help="Reviewed candidate branch-class inventory")
    parser.add_argument("--critical-coverage-scope-sha256", help="Approved SHA-256 of exact coverage scope bytes")
    parser.add_argument("--throttled-summary", type=Path,
                        help="Managed Windows diagnostic JSON; never grants release credit")
    parser.add_argument("--explain", action="store_true",
                        help="Include exact pending check IDs by gate and structural blockers")
    args = parser.parse_args()
    try:
        if (args.scope_catalog is None) != (args.scope_sha256 is None):
            raise ValueError("reviewed scope catalog and SHA-256 must be supplied together")
        if args.scope_sha256 is not None and not SHA256.fullmatch(args.scope_sha256):
            raise ValueError("reviewed scope SHA-256 must be 64 lower-case hexadecimal digits")
        ledger = read_ledger(args.ledger)
        catalog = read_ledger(args.scope_catalog, args.scope_sha256) if args.scope_catalog is not None else None
        coverage_bytes = None
        if args.critical_coverage_report is not None:
            with args.critical_coverage_report.open("rb") as source:
                coverage_bytes = source.read(MAX_LEDGER_BYTES + 1)
            if len(coverage_bytes) > MAX_LEDGER_BYTES:
                raise ValueError("coverage evidence exceeds 16 MiB")
        if (args.critical_coverage_scope is None) != (args.critical_coverage_scope_sha256 is None):
            raise ValueError("reviewed critical coverage scope and SHA-256 must be supplied together")
        if args.critical_coverage_scope_sha256 is not None and not SHA256.fullmatch(args.critical_coverage_scope_sha256):
            raise ValueError("reviewed critical coverage scope SHA-256 must be 64 lower-case hexadecimal digits")
        coverage_scope = (read_ledger(args.critical_coverage_scope, args.critical_coverage_scope_sha256)
                          if args.critical_coverage_scope is not None else None)
        dashboard = evaluate(ledger, catalog, coverage_bytes, coverage_scope, explain=args.explain)
        if args.throttled_summary is not None:
            dashboard["windowsThrottledDiagnostic"] = throttled_diagnostic(
                read_ledger(args.throttled_summary), dashboard["candidateCommit"])
        if dashboard["criticalBranchCoverage"].get("scopeBinding") == "MATCHED CLASS DENOMINATORS":
            dashboard["criticalBranchCoverage"]["reviewedScopeSha256"] = args.critical_coverage_scope_sha256
        if dashboard["scopeFrozen"]:
            dashboard["reviewedScopeSha256"] = args.scope_sha256
    except OSError:
        print("Invalid evidence ledger: input could not be read.", file=sys.stderr)
        return 2
    except ValueError as error:
        print(f"Invalid evidence ledger: {error}", file=sys.stderr)
        return 2
    print(json.dumps(dashboard, indent=2, ensure_ascii=False))
    return 0 if dashboard["releaseReadiness"].startswith("VERIFIED") else 1


if __name__ == "__main__":
    raise SystemExit(main())
