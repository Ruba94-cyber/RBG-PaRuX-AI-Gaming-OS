#!/usr/bin/env python3
"""Cross-check separate Windows package reports against exact candidate bytes.

This reads bounded local inputs and emits a summary to stdout. Acceptance reports,
producer receipts and plan bytes are rechecked; final large-artifact checks observe metadata
only; this is not an atomic snapshot. It does not run installers, launch PaRuX,
adjudicate the Windows host, or certify the release.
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
CORPORATE_WRAPPER_SCOPE = "strict Windows Corporate synthetic package only"
# The native wrapper accepts at most this many exact summary bytes before
# issuing a receipt (verify-corporate-package-local.ps1, Read-PaRuXCorporateLaneReceipt).
CORPORATE_WRAPPER_MAX_SUMMARY_BYTES = 64 * 1024
CORPORATE_PREREQUISITE_MAX_BYTES = 64 * 1024
# Its raw JSON-to-XML reader quota counts the document root and each
# nested JSON value, including scalars, as one element level.
CORPORATE_WRAPPER_MAX_JSON_LEVELS = 32
CORPORATE_STAGES = (
    "portable_stage_killrecovery",
    "portable_stage_unicode",
    "portable_stage_readonly",
    "portable_stage_lowmemory",
)
CORPORATE_SUMMARY_FIELDS = ("schemaVersion", "runId", "scope", "status", "acceptanceFailureCount", "package", "stages")
CORPORATE_PACKAGE_FIELDS = ("bindingStatus", "exactArtifactVerified", "sha256", "manifestSourceCommit", "memberHashesVerified")
CORPORATE_WRAPPER_FIELDS = (
    "schemaVersion", "scope", "status", "byteIdentity", "failure", "prereqFile", "prereqSha256",
    "expectedZipSha256", "expectedSourceCommit", "corporate",
)
CORPORATE_WRAPPER_SUMMARY_FIELDS = ("runId", "summaryFile", "summarySha256", "stages")
EXIT_LANES = {"msi-clean": "msiClean", "msi-upgrade": "msiUpgrade", "corporate": "corporateSyntheticPackage"}
RUN_ID = re.compile(r"([0-9]{8}T[0-9]{6}Z)-([0-9a-f]{32})\Z")


def lane(status, reasons=(), timestamp="NOT AVAILABLE"):
    return {"status": status, "reasons": list(reasons), "timestampEvidence": timestamp}


def checked_input(artifact):
    if (artifact is not None and artifact.get("receiptBinding") == "MATCHED SUPPLIED RECEIPT"
            and not artifact["blockers"]):
        return {"sizeBytes": artifact["sizeBytes"], "sha256": artifact["sha256"]}
    return None


def validate_msi(report, current, previous, is_upgrade, not_before=None, baseline=None, candidate_product_version=None):
    schema = report.get("evidenceVersion")
    if type(schema) is not int or schema != MSI["EVIDENCE_VERSION"]:
        return lane("FAIL", ["unsupported MSI evidence schema"])
    if MSI["has_lifecycle_case_alias"](report):
        return lane("FAIL", ["MSI evidence field spelling is ambiguous or noncanonical"])
    if not MSI["matches_identity"](report.get("currentInput"), current):
        return lane("FAIL", ["tested MSI bytes differ from the exact candidate"])
    if is_upgrade:
        if not MSI["matches_identity"](report.get("previousInput"), previous):
            return lane("FAIL", ["tested previous MSI bytes differ from the trusted baseline"])
    elif "previousInput" not in report or report["previousInput"] is not None:
        return lane("FAIL", ["clean MSI lane must explicitly have no previous input"])
    if not MSI["valid_upgrade_pair"](report, is_upgrade, baseline):
        return lane("FAIL", ["MSI upgrade pair declaration is missing or inconsistent"])
    if is_upgrade and not MSI["matches_candidate_product_version"](report, candidate_product_version):
        return lane("FAIL", ["declared candidate ProductVersion differs from the requested version"])
    specific = MSI["UPGRADE_GATES"] if is_upgrade else MSI["CLEAN_GATES"]
    problems = [f"{key} must report {status}" for key, status in (MSI["COMMON_GATES"] | specific).items()
                if report.get(key) != status]
    _, timestamp, time_error = MSI["run_time_evidence"](report, not_before)
    if time_error:
        problems.append(time_error)
    return lane("FAIL" if problems else "PASS", problems, timestamp)


def has_evidence_case_alias(value, known_fields):
    # The native Corporate wrapper requires canonical spelling for its evidence
    # fields. Apply that rule only to the same group, not additive metadata.
    if not isinstance(value, dict):
        return False
    canonical = {key.casefold(): key for key in known_fields}
    return any(key.casefold() in canonical and key != canonical[key.casefold()] for key in value)


def validate_corporate(report, candidate_zip, revision, cutoff):
    if has_evidence_case_alias(report, CORPORATE_SUMMARY_FIELDS):
        return lane("FAIL", ["ambiguous Corporate summary evidence fields"])
    schema = report.get("schemaVersion")
    if type(schema) is not int or schema != 1 or report.get("scope") != CORPORATE_SCENE:
        return lane("FAIL", ["unsupported Corporate evidence schema or scope"])
    package = report.get("package")
    stages = report.get("stages")
    if (has_evidence_case_alias(package, CORPORATE_PACKAGE_FIELDS)
            or has_evidence_case_alias(stages, CORPORATE_STAGES)):
        return lane("FAIL", ["ambiguous Corporate package or stage evidence fields"])
    if (not isinstance(package, dict) or package.get("manifestSourceCommit") != revision
            or package.get("sha256") != candidate_zip["sha256"]):
        return lane("FAIL", ["tested Corporate ZIP or source revision differs from the exact candidate"])
    run_id = report.get("runId")
    match = RUN_ID.fullmatch(run_id) if isinstance(run_id, str) else None
    try:
        timestamp = datetime.strptime(match[1], "%Y%m%dT%H%M%SZ").replace(tzinfo=timezone.utc) if match else None
    except ValueError:
        timestamp = None
    if match is not None and match[2] == "0" * 32:
        return lane("FAIL", ["placeholder Corporate run identity"])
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
    if package.get("bindingStatus") != "PASS" or package.get("exactArtifactVerified") is not True:
        problems.append("Corporate harness did not confirm exact artifact binding")
    if package.get("memberHashesVerified") is not True:
        problems.append("Corporate harness did not confirm individual ZIP member hashes")
    if type(report.get("acceptanceFailureCount")) is not int or report["acceptanceFailureCount"] != 0:
        problems.append("Corporate acceptance failures were reported or not counted")
    for key in CORPORATE_STAGES:
        if not isinstance(stages, dict) or stages.get(key) != "PASS":
            problems.append(f"{key} must report PASS")
    return lane("FAIL" if problems else "PASS", problems, time_evidence)


def corporate_wrapper_json_problem(report, label="Corporate summary"):
    """Check the exact snapshot against known producer object and depth constraints."""
    pending = [(report, 1)]
    while pending:
        value, level = pending.pop()
        if level > CORPORATE_WRAPPER_MAX_JSON_LEVELS:
            return f"{label} exceeds the wrapper's JSON depth bound"
        if isinstance(value, dict):
            # ConvertFrom-Json produces a PSCustomObject, even for additive
            # metadata. It rejects empty names and case-only sibling keys.
            # Enforce the observed ASCII rule without approximating .NET
            # Unicode comparisons with Python's broader case folding.
            ascii_seen = set()
            for name, child in value.items():
                if not name:
                    return f"{label} contains an empty JSON property name"
                if name.isascii():
                    folded = name.lower()
                    if folded in ascii_seen:
                        return f"{label} contains case-conflicting JSON properties"
                    ascii_seen.add(folded)
                pending.append((child, level + 1))
        elif isinstance(value, list):
            pending.extend((child, level + 1) for child in value)
    return None


def corporate_wrapper_matches(wrapper, report, summary_digest, candidate_zip, revision):
    """Match the wrapper to the exact summary bytes, not a path or a reconstructed JSON object."""
    schema = wrapper.get("schemaVersion")
    if (has_evidence_case_alias(wrapper, CORPORATE_WRAPPER_FIELDS)
            or type(schema) is not int or schema != 1 or wrapper.get("scope") != CORPORATE_WRAPPER_SCOPE
            or wrapper.get("status") != "PASS" or wrapper.get("byteIdentity") != "PASS"
            or "failure" not in wrapper or wrapper["failure"] is not None
            or wrapper.get("prereqFile") != "prerequisites.json"
            or wrapper.get("expectedZipSha256") != candidate_zip["sha256"]
            or wrapper.get("expectedSourceCommit") != revision):
        return False
    summary = wrapper.get("corporate")
    if (not isinstance(summary, dict) or has_evidence_case_alias(summary, CORPORATE_WRAPPER_SUMMARY_FIELDS)
            or summary.get("runId") != report["runId"]):
        return False
    if (summary.get("summaryFile") != f"corporate-lite-measurements-{report['runId']}.json"
            or summary.get("summarySha256") != summary_digest):
        return False
    stages = summary.get("stages")
    return (isinstance(stages, dict) and not has_evidence_case_alias(stages, CORPORATE_STAGES)
            and all(stages.get(key) == "PASS" for key in CORPORATE_STAGES))


def corporate_prerequisites_match(wrapper, report, digest, size):
    """Check receipt bytes and the expected diagnostic declaration, not the host."""
    keys = ("schemaVersion", "scope", "platform", "nativeTests", "windows")
    windows = report.get("windows")
    return (size <= CORPORATE_PREREQUISITE_MAX_BYTES
            and corporate_wrapper_json_problem(report, "Corporate prerequisites") is None
            and wrapper.get("prereqSha256") == digest
            and not has_evidence_case_alias(report, keys)
            and type(report.get("schemaVersion")) is int and report["schemaVersion"] == 2
            and report.get("scope") == "prerequisite inventory only"
            and report.get("platform") == "Win32NT"
            and report.get("nativeTests") == "NOT RUN"
            and isinstance(windows, dict)
            and not has_evidence_case_alias(windows, ("architecture", "nativeAmd64Runner"))
            and windows.get("architecture") == "AMD64"
            and windows.get("nativeAmd64Runner") == "OBSERVED NATIVE AMD64")


def collect(plan, clean_name=None, upgrade_name=None, corporate_name=None, previous=None, cutoff=None,
            corporate_wrapper_name=None, msi_cutoff=None, *, rehash_candidate_artifacts=False, msi_baseline=None,
            repair_name=None, repair_lane=None, candidate_product_version=None, corporate_prerequisites_name=None,
            expected_source_commit=None):
    if (repair_name is None) != (repair_lane is None) or repair_lane not in (None, "clean", "upgrade"):
        raise ValueError("specify both the MSI repair observation and the clean or upgrade lifecycle lane")
    if corporate_prerequisites_name is not None and (corporate_name is None or corporate_wrapper_name is None):
        raise ValueError("Corporate prerequisite inventory requires its summary and wrapper receipt")
    MSI["require_product_version"](candidate_product_version)
    previous = MSI["resolve_previous_identity"](previous, msi_baseline)
    inventory, witness = INVENTORY["_inventory_with_observations"](plan, expected_source_commit=expected_source_commit)
    root = witness.canonical_plan.parent
    eligible = {entry["distribution"]: checked_input(entry) for entry in inventory["artifacts"]}
    current = eligible["windows-msi"]
    corporate_zip = eligible["corporate-portable"]
    declared_claims_by_path, claims_by_path, claims_by_id = {}, {}, {}
    reused_claims = set()
    observations = []
    lane_tokens = {}
    msi_summaries = {}
    repair_key = "msiRepairObservation"
    repair_parent = {"clean": "msiClean", "upgrade": "msiUpgrade"}.get(repair_lane)
    corporate_lane = "corporateSyntheticPackage"

    # The caller's path selections already reveal same-name reuse, even if
    # one lane is blocked or does not need to read its optional wrapper.
    # Do not open unneeded files to discover this; inode aliases still need
    # two ordinary read observations below.
    for name, lane_key in ((clean_name, "msiClean"), (upgrade_name, "msiUpgrade"),
                           (corporate_name, corporate_lane), (corporate_wrapper_name, corporate_lane),
                           (corporate_prerequisites_name, corporate_lane),
                           (repair_name, repair_key)):
        if not isinstance(name, str) or not name.isascii():
            continue
        declared_claims = declared_claims_by_path.setdefault(name.casefold(), set())
        if declared_claims:
            reused_claims.update(declared_claims | {lane_key})
        declared_claims.add(lane_key)

    def read_report(name, lane_key, *, is_wrapper=False, is_prerequisite=False, limit=INVENTORY["MAX_JSON"]):
        selected = INVENTORY["relative_file"](root, name, ".json")
        size, digest, stamp, raw = INVENTORY["measure"](selected, limit, collect=True)
        path_key, identity = name.casefold(), stamp[:2]
        path_claims = claims_by_path.setdefault(path_key, set())
        identity_claims = claims_by_id.setdefault(identity, set())
        conflict = bool(path_claims or identity_claims)
        if conflict:
            reused_claims.update(path_claims | identity_claims | {lane_key})
        path_claims.add(lane_key)
        identity_claims.add(lane_key)
        if conflict:
            raise ValueError("report reused across incompatible acceptance claims")
        result = INVENTORY["decode_json"](raw)
        if not isinstance(result, dict):
            raise ValueError("report is not a JSON object")
        observations.append((name, stamp, digest, lane_key, is_wrapper, is_prerequisite))
        return result, digest, size

    def evaluate(name, lane_key, binding, check, blocker):
        if name is None:
            return lane("NOT RUN", ["no lane report supplied"])
        if binding is None:
            return lane("BLOCKED", [blocker])
        try:
            report, digest, size = read_report(name, lane_key)
            return check(report, digest, size) | {"reportSha256": digest}
        except (OSError, ValueError, RuntimeError):
            return lane("FAIL", ["report is missing, unreadable, reused, or malformed"])

    def check_msi(report, is_upgrade, digest, size):
        result = validate_msi(report, current, previous, is_upgrade, msi_cutoff, msi_baseline, candidate_product_version)
        if result["status"] == "PASS":
            # A PASS already proves the exact run-ID format.
            key = "msiUpgrade" if is_upgrade else "msiClean"
            lane_tokens[key] = report["runId"].rsplit("-", 1)[-1]
            msi_summaries[key] = (report, {"sizeBytes": size, "sha256": digest})
        return result

    clean = evaluate(clean_name, "msiClean", current, lambda report, digest, size: check_msi(report, False, digest, size),
                     "candidate MSI bytes and producer receipt did not match")
    if (upgrade_name is not None and current is not None
            and (not MSI["valid_identity"](previous) or current["sha256"] == previous["sha256"])):
        # No report can establish an upgrade from an unreviewed baseline.
        # Avoid opening it or emitting a receipt for unqualified evidence.
        upgrade = lane("BLOCKED", ["trusted distinct previous MSI identity is required"])
    else:
        upgrade = evaluate(upgrade_name, "msiUpgrade", current,
                           lambda report, digest, size: check_msi(report, True, digest, size),
                           "candidate MSI bytes and producer receipt did not match")
    wrapper_receipt = "NOT SUPPLIED" if corporate_wrapper_name is None else "NOT MATCHED"
    wrapper_sha256 = prerequisite_sha256 = None

    def check_corporate(report, digest, size):
        nonlocal wrapper_receipt, wrapper_sha256, prerequisite_sha256
        revision = inventory["sourceCommit"]
        result = validate_corporate(report, corporate_zip, revision, cutoff)
        if result["status"] != "PASS":
            return result
        # A passing, candidate-bound summary already declares this execution.
        # A missing or mismatched optional wrapper cannot conceal token reuse.
        lane_tokens[corporate_lane] = report["runId"].rsplit("-", 1)[-1]
        if corporate_wrapper_name is not None:
            try:
                wrapper, measured_wrapper_digest, _ = read_report(corporate_wrapper_name, corporate_lane, is_wrapper=True)
            except (OSError, ValueError, RuntimeError):
                return lane("FAIL", ["Corporate wrapper is missing, unreadable, reused, or malformed"],
                            result["timestampEvidence"])
            if size > CORPORATE_WRAPPER_MAX_SUMMARY_BYTES:
                return lane("FAIL", ["Corporate summary exceeds the wrapper's 64 KiB input bound"],
                            result["timestampEvidence"])
            summary_problem = corporate_wrapper_json_problem(report)
            if summary_problem is not None:
                return lane("FAIL", [summary_problem], result["timestampEvidence"])
            if not corporate_wrapper_matches(wrapper, report, digest, corporate_zip, revision):
                return lane("FAIL", ["Corporate wrapper does not match the candidate and exact summary"],
                            result["timestampEvidence"])
            if corporate_prerequisites_name is not None:
                try:
                    prereqs, prereq_digest, prereq_size = read_report(
                        corporate_prerequisites_name, corporate_lane, is_wrapper=True, is_prerequisite=True,
                        limit=CORPORATE_PREREQUISITE_MAX_BYTES)
                except (OSError, ValueError, RuntimeError):
                    return lane("FAIL", ["Corporate prerequisite inventory is missing, unreadable, reused, or malformed"],
                                result["timestampEvidence"])
                if not corporate_prerequisites_match(wrapper, prereqs, prereq_digest, prereq_size):
                    return lane("FAIL", ["Corporate prerequisite inventory does not match the receipt and Windows diagnostic declaration"],
                                result["timestampEvidence"])
                prerequisite_sha256 = prereq_digest
            wrapper_receipt = "MATCHED SUPPLIED RECEIPT"
            wrapper_sha256 = measured_wrapper_digest
        return result

    corporate = evaluate(corporate_name, corporate_lane, corporate_zip, check_corporate,
                         "candidate Corporate ZIP bytes and producer receipt did not match")
    lanes = {"msiClean": clean, "msiUpgrade": upgrade, corporate_lane: corporate}
    if repair_name is not None:
        if repair_parent not in msi_summaries:
            repair = lane("BLOCKED", ["the selected lifecycle lane did not establish exact passing evidence"])
        else:
            lifecycle, parent_summary = msi_summaries[repair_parent]

            def check_repair(report, _digest, _size):
                problems = MSI["repair_observation_failures"](report, current, lifecycle["runId"], parent_summary, lifecycle)
                result = lane("FAIL" if problems else "PASS", problems,
                              lanes[repair_parent]["timestampEvidence"] if not problems else "NOT AVAILABLE")
                if not problems:
                    result["lifecycleReportSha256"] = parent_summary["sha256"]
                return result

            repair = evaluate(repair_name, repair_key, current, check_repair,
                              "candidate MSI bytes and producer receipt did not match")
        lanes[repair_key] = repair | {"lifecycleLane": repair_lane}
    # A timestamp prefix may differ when a nonce is copied. Do not let the
    # same declared execution contribute to distinct Windows acceptance lanes.
    lanes_by_token = {}
    for key, token in lane_tokens.items():
        lanes_by_token.setdefault(token, []).append(key)
    for keys in lanes_by_token.values():
        if len(keys) < 2:
            continue
        reason = ("clean and upgrade must be separate MSI runs" if corporate_lane not in keys
                  else "acceptance lanes must be separate Windows runs")
        for key in keys:
            lanes[key]["status"] = "FAIL"
            lanes[key]["reasons"].append(reason)
        if corporate_lane in keys and corporate_wrapper_name is not None:
            wrapper_receipt = "NOT MATCHED"
            wrapper_sha256 = None

    # Path aliases and hard links disqualify each affected claim, including
    # the first reader. Otherwise argument order can leave a shared file
    # presented as independent evidence for one of the selected lanes.
    for key in sorted(reused_claims):
        result = lanes[key]
        result["status"] = "FAIL"
        result["reasons"].append("one report file was supplied for multiple acceptance claims")
        result["timestampEvidence"] = "NOT AVAILABLE"
        result.pop("reportSha256", None)
        if key == corporate_lane and corporate_wrapper_name is not None:
            wrapper_receipt = "NOT MATCHED"
            wrapper_sha256 = None

    bound_lanes = {}
    if current is not None and (clean_name is not None or upgrade_name is not None):
        bound_lanes["windows-msi"] = [key for key, name in (("msiClean", clean_name), ("msiUpgrade", upgrade_name))
                                      if name is not None]
    if corporate_zip is not None and corporate_name is not None:
        bound_lanes["corporate-portable"] = [corporate_lane]
    # Only distributions used by a supplied Windows lane are reread. Clean
    # and upgrade share one MSI measurement. Follow the slow content pass with
    # the normal bounded report/receipt reads and a final metadata observation.
    drift = INVENTORY["_reobserve_inventory"](
        witness, bound_lanes, rehash_small_inputs=False, rehash_artifacts=True
    ) if rehash_candidate_artifacts and bound_lanes else {}

    def observe_report(name, stamp, digest=None):
        try:
            selected = INVENTORY["relative_file"](root, name, ".json")
            if digest is None:
                return INVENTORY["_same_regular_file"](selected, stamp)
            _, final_digest, final_stamp, _ = INVENTORY["measure"](selected, INVENTORY["MAX_JSON"])
            return final_stamp == stamp and final_digest == digest
        except (OSError, ValueError, RuntimeError):
            return False

    def report_changed(lane_key, is_wrapper, is_prerequisite):
        nonlocal wrapper_receipt, wrapper_sha256
        current_lane = lanes[lane_key]
        current_lane["status"] = "FAIL"
        reason = ("prerequisite inventory" if is_prerequisite else "wrapper" if is_wrapper else "report") + " changed before collection completed"
        if reason not in current_lane["reasons"]:
            current_lane["reasons"].append(reason)
        if not is_wrapper:
            current_lane.pop("reportSha256", None)
            current_lane["timestampEvidence"] = "NOT AVAILABLE"
        if lane_key == corporate_lane and corporate_wrapper_name is not None:
            wrapper_receipt = "NOT MATCHED"
            wrapper_sha256 = None

    # Recheck bounded report bytes, not just timestamps that may stay unchanged.
    # These are new observations, not an atomic report snapshot.
    stable_reports = []
    for name, stamp, digest, lane_key, is_wrapper, is_prerequisite in observations:
        if observe_report(name, stamp, digest):
            stable_reports.append((name, stamp, lane_key, is_wrapper, is_prerequisite))
        else:
            report_changed(lane_key, is_wrapper, is_prerequisite)

    # Keep the initial inventory observation through the last report read. A
    # receipt or artifact drift invalidates only lanes that relied on it, while
    # a different plan cannot establish any lane's candidate identity.
    for distribution, changes in INVENTORY["_reobserve_inventory"](witness, bound_lanes).items():
        drift.setdefault(distribution, []).extend(changes)
    for distribution, changed in drift.items():
        for lane_key in bound_lanes[distribution]:
            result = lanes[lane_key]
            result["status"] = "FAIL"
            result["reasons"].extend(name + " changed before collection completed" for name in dict.fromkeys(changed))
            result.pop("reportSha256", None)
            result["timestampEvidence"] = "NOT AVAILABLE"
            if lane_key == corporate_lane and corporate_wrapper_name is not None:
                wrapper_receipt = "NOT MATCHED"
                wrapper_sha256 = None

    # The inventory's final reads can outlive an earlier report path. A last
    # metadata sweep detects replacement or observed edits during those reads,
    # without repeatedly hashing all reports or pretending to hold a snapshot.
    for name, stamp, lane_key, is_wrapper, is_prerequisite in stable_reports:
        if not observe_report(name, stamp):
            report_changed(lane_key, is_wrapper, is_prerequisite)

    # The repair observation is a sidecar of its exact lifecycle run, not a
    # replacement for a valid lifecycle summary or an independent native run.
    if repair_name is not None:
        repair = lanes[repair_key]
        if repair["status"] == "PASS" and lanes[repair_parent]["status"] != "PASS":
            repair["status"] = "FAIL"
            repair["reasons"].append("the selected lifecycle lane lost its passing evidence")
            repair["timestampEvidence"] = "NOT AVAILABLE"
        if repair["status"] != "PASS":
            repair.pop("lifecycleReportSha256", None)
    if corporate["status"] != "PASS":
        prerequisite_sha256 = None
    statuses = {result["status"] for result in lanes.values()}
    return {
        "schemaVersion": 1,
        "scope": "supplied Windows package acceptance report consistency only",
        "sourceCommit": inventory["sourceCommit"],
        "candidateArtifactRecheck": "CONTENT HASH" if rehash_candidate_artifacts and bound_lanes
            else "NOT RUN" if rehash_candidate_artifacts else "METADATA ONLY",
        "corporateWrapperReceipt": wrapper_receipt,
        "corporateWrapperSha256": wrapper_sha256,
        "corporatePrerequisiteInventoryReceipt": "NOT SUPPLIED" if corporate_prerequisites_name is None
            else "MATCHED SUPPLIED BYTES" if prerequisite_sha256 is not None else "NOT MATCHED",
        "corporatePrerequisiteInventorySha256": prerequisite_sha256,
        "collectionStatus": "REPORTS MATCHED" if statuses == {"PASS"} else
            "INCONSISTENT" if "FAIL" in statuses else "BLOCKED",
        "lanes": lanes,
        "outsideScope": {
            "reportAuthenticity": "NOT VERIFIED",
            "nativeHostIndependence": "NOT VERIFIED",
            "cleanOfflineCorporateHost": "NOT VERIFIED",
            "corporatePrerequisiteInventoryContents": "NOT VERIFIED",
            "windowsDevelopmentAndInteractiveSuites": "NOT EVALUATED",
            "physicalGamingAndAndroidAcceptance": "NOT EVALUATED",
            "releaseReadiness": "NOT EVALUATED",
        },
    } | ({"requestedCandidateMsiProductVersion": candidate_product_version}
         if candidate_product_version is not None else {}) | (
             {"requestedPreviousMsiBaseline": msi_baseline} if msi_baseline is not None else {}) | (
             {"expectedSourceCommit": expected_source_commit} if expected_source_commit is not None else {})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("candidate_plan", type=Path)
    parser.add_argument("--expected-source-commit",
                        help="require the independently reviewed lowercase 40-hex source commit before reading artifacts")
    parser.add_argument("--msi-clean", help="JSON summary relative to the candidate plan's directory")
    parser.add_argument("--msi-upgrade", help="separate upgrade JSON summary relative to candidate plan")
    parser.add_argument("--msi-repair-report", help="optional repair sidecar relative to the candidate plan")
    parser.add_argument("--msi-repair-lane", choices=("clean", "upgrade"), help="exact lifecycle summary that produced the repair sidecar")
    parser.add_argument("--corporate", help="Corporate synthetic run summary relative to candidate plan")
    parser.add_argument("--corporate-prerequisites", help="optional exact Windows prerequisite diagnostic JSON relative to the candidate plan")
    parser.add_argument("--corporate-lane-receipt", help="optional Windows wrapper receipt relative to the candidate plan; its summary checksum must match")
    parser.add_argument("--previous-msi-sha256", help="trusted previously accepted MSI manifest digest")
    parser.add_argument("--previous-msi-size-bytes", type=int)
    parser.add_argument("--msi-baseline", choices=MSI["NAMED_BASELINES"],
                        help="select the exact published image for a named historical migration")
    parser.add_argument("--corporate-not-before-utc", help="optional cutoff: YYYY-MM-DDTHH:MM:SSZ")
    parser.add_argument("--candidate-msi-product-version",
                        help="require the declared upgrade candidate ProductVersion to match the intended release")
    parser.add_argument("--msi-not-before-utc", help="optional cutoff for both MSI lanes: YYYY-MM-DDTHH:MM:SSZ")
    parser.add_argument("--rehash-candidate-artifacts", action="store_true",
                        help="reread exact Windows candidate bytes for supplied lanes (slower, not atomic)")
    parser.add_argument("--require-lane", action="append", choices=EXIT_LANES, metavar="LANE",
                        help="opt into a scoped exit code: msi-clean, msi-upgrade, or corporate (repeatable); "
                             "all supplied reports still count, and full collectionStatus does not change")
    args = parser.parse_args()
    if args.expected_source_commit is not None and not INVENTORY["HEX40"].fullmatch(args.expected_source_commit):
        parser.error("--expected-source-commit must be a lowercase 40-hex commit")
    if args.require_lane and len(args.require_lane) != len(set(args.require_lane)):
        parser.error("--require-lane cannot repeat the same lane")
    if args.require_lane and args.corporate_lane_receipt is not None and args.corporate is None:
        parser.error("scoped collection requires --corporate with --corporate-lane-receipt")
    if args.corporate_prerequisites is not None and (args.corporate is None or args.corporate_lane_receipt is None):
        parser.error("--corporate-prerequisites requires --corporate and --corporate-lane-receipt")
    if (args.msi_repair_report is None) != (args.msi_repair_lane is None):
        parser.error("--msi-repair-report and --msi-repair-lane must be supplied together")
    previous = None
    if args.previous_msi_sha256 is not None or args.previous_msi_size_bytes is not None:
        if args.msi_baseline is not None:
            parser.error("--msi-baseline cannot be combined with explicit previous MSI identity")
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
        msi_cutoff = MSI["parse_utc_stamp"](args.msi_not_before_utc) if args.msi_not_before_utc is not None else None
    except ValueError:
        parser.error("invalid MSI UTC cutoff; use YYYY-MM-DDTHH:MM:SSZ")
    try:
        MSI["require_product_version"](args.candidate_msi_product_version)
    except ValueError as error:
        parser.error(str(error))
    try:
        result = collect(args.candidate_plan, args.msi_clean, args.msi_upgrade, args.corporate, previous, cutoff,
                         args.corporate_lane_receipt, msi_cutoff,
                         rehash_candidate_artifacts=args.rehash_candidate_artifacts, msi_baseline=args.msi_baseline,
                         repair_name=args.msi_repair_report, repair_lane=args.msi_repair_lane,
                         candidate_product_version=args.candidate_msi_product_version,
                         corporate_prerequisites_name=args.corporate_prerequisites,
                         expected_source_commit=args.expected_source_commit)
    except INVENTORY["SourceCommitMismatch"]:
        print(json.dumps({"schemaVersion": 1, "collectionStatus": "BLOCKED",
                          "reason": "candidate plan source commit does not match the reviewed commit",
                          "expectedSourceCommit": args.expected_source_commit}))
        return 2
    except (OSError, ValueError, RuntimeError):
        print(json.dumps({"schemaVersion": 1, "collectionStatus": "BLOCKED",
                          "reason": "candidate plan is missing, unreadable, or invalid"}))
        return 2
    passed = result["collectionStatus"] == "REPORTS MATCHED"
    if args.require_lane:
        requested = [EXIT_LANES[name] for name in args.require_lane]
        supplied = {key for key, path in (("msiClean", args.msi_clean), ("msiUpgrade", args.msi_upgrade),
                    ("corporateSyntheticPackage", args.corporate), ("msiRepairObservation", args.msi_repair_report))
                    if path is not None}
        checked = [key for key in result["lanes"] if key in supplied or key in requested]
        states = {result["lanes"][key]["status"] for key in checked}
        passed = states == {"PASS"}
        result["requestedExitScope"] = {
            "scope": "requested and additionally supplied report consistency only",
            "requestedLanes": requested,
            "checkedLanes": checked,
            "status": "REQUESTED REPORTS MATCHED" if passed else "INCONSISTENT" if "FAIL" in states else "BLOCKED",
        }
    print(json.dumps(result, indent=2))
    return 0 if passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
