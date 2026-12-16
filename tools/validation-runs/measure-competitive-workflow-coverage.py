#!/usr/bin/env python3
"""Summarize an operator's fixed Windows workflow cohort without inventing passes.

Input schema v1: providers maps IDs (including parux) to exact version strings;
runProfile identifies the agreed device/conditions. Each scenario has an id, area,
acceptance string, workloadSha256 and results keyed by provider. A missing
result means UNKNOWN / NOT RUN, never not applicable. A result includes
implementation (IMPLEMENTED, PARTIAL, MISSING, UNKNOWN) and native (PASS, FAIL,
NOT RUN, BLOCKED, NOT APPLICABLE). Only NOT APPLICABLE has an exclusion reason.
IMPLEMENTED requires an implementationEvidence receipt, and PASS or FAIL require
an evidence receipt; each receipt has a relative file and its SHA-256. A verified
hash binds reported evidence bytes; it does not independently attest a Windows run.
Native evidence bytes claimed by PaRuX and a peer anywhere in the cohort do not
form an independent pair for those two providers. Reusing the same native
receipt for distinct scenarios within one provider also withholds those pairs:
schema v1 has no per-case binding inside a multi-case receipt. Individual
operator-reported observations and reusable implementation evidence stay intact.
Freeze the cohort SHA-256 before running the comparisons.
"""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re
import stat
import sys

TOKEN = re.compile(r"[a-z0-9][a-z0-9.-]{0,63}\Z")
SHA256 = re.compile(r"[0-9a-f]{64}\Z")
VERSION = re.compile(r"[A-Za-z0-9][A-Za-z0-9._+-]{0,79}\Z")
IMPLEMENTATION = {"IMPLEMENTED", "PARTIAL", "MISSING", "UNKNOWN"}
NATIVE = {"PASS", "FAIL", "NOT RUN", "BLOCKED", "NOT APPLICABLE"}
FILE_LIMIT = 32 * 1024 * 1024
MANIFEST_LIMIT = 1024 * 1024


def object_keys(value, required, optional=()):
    if not isinstance(value, dict) or not set(required) <= value.keys() or value.keys() - set(required) - set(optional):
        raise ValueError("unexpected or incomplete object")
    return value


def token(value):
    if not isinstance(value, str) or not TOKEN.fullmatch(value):
        raise ValueError("invalid identifier")
    return value


def unique_object(items):
    output = {}
    for key, value in items:
        if key in output:
            raise ValueError("duplicate JSON field")
        output[key] = value
    return output


def bounded_json(path):
    if not path.is_file():
        raise ValueError("manifest must be a regular file")
    with path.open("rb") as stream:
        raw = stream.read(MANIFEST_LIMIT + 1)
    if len(raw) > MANIFEST_LIMIT:
        raise ValueError("manifest is too large")
    return json.loads(raw, object_pairs_hook=unique_object)


def verify_receipt(root, receipt):
    object_keys(receipt, ("file", "sha256"))
    name, expected = receipt["file"], receipt["sha256"]
    if not isinstance(name, str) or not isinstance(expected, str) or not SHA256.fullmatch(expected):
        raise ValueError("invalid receipt")
    parts = name.split("/")
    if not parts or any(not part or part in {".", ".."} or any(
        c in "\\:" or ord(c) < 32 for c in part) for part in parts):
        raise ValueError("evidence must be a relative file inside the evidence root")
    current = root
    for part in parts:
        current /= part
        info = current.lstat()
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError("evidence paths may not cross links")
    actual = current.resolve(strict=True)
    actual.relative_to(root)  # Refuse paths resolved outside the caller's evidence root.
    if not actual.is_file():
        raise ValueError("evidence is not a regular file")
    digest = hashlib.sha256()
    remaining = FILE_LIMIT
    with actual.open("rb") as stream:
        while chunk := stream.read(64 * 1024):
            remaining -= len(chunk)
            if remaining < 0:
                raise ValueError("evidence is too large")
            digest.update(chunk)
    if remaining == FILE_LIMIT or digest.hexdigest() != expected:
        raise ValueError("empty evidence or SHA-256 mismatch")


def read_result(value, root):
    if value is None:
        return "UNKNOWN", "NOT RUN", "", None
    object_keys(value, ("implementation", "native"), ("evidence", "implementationEvidence", "reason"))
    implemented, native = value["implementation"], value["native"]
    if not isinstance(implemented, str) or implemented not in IMPLEMENTATION:
        raise ValueError("unknown implementation state")
    if not isinstance(native, str) or native not in NATIVE:
        raise ValueError("unknown native state")
    if native == "NOT APPLICABLE":
        reason = value.get("reason")
        if implemented != "UNKNOWN" or not isinstance(reason, str) or not reason.strip() or len(reason) > 400:
            raise ValueError("an exclusion requires a bounded reason and no implementation claim")
        if "evidence" in value or "implementationEvidence" in value:
            raise ValueError("an excluded scenario cannot claim evidence")
        return implemented, native, reason, None
    if "reason" in value:
        raise ValueError("only exclusions change the cohort scope")
    if implemented == "IMPLEMENTED":
        verify_receipt(root, value.get("implementationEvidence"))
    elif "implementationEvidence" in value:
        raise ValueError("implementation evidence requires a complete implementation claim")
    if native == "PASS" and implemented != "IMPLEMENTED":
        raise ValueError("a native pass requires a complete implementation claim")
    if native in {"PASS", "FAIL"}:
        verify_receipt(root, value.get("evidence"))
    elif "evidence" in value:
        raise ValueError("execution evidence requires PASS or FAIL")
    return implemented, native, "", value["evidence"]["sha256"] if native in {"PASS", "FAIL"} else None


def counts(rows):
    return {
        "applicable": len(rows),
        "implemented": sum(item[0] == "IMPLEMENTED" for item in rows),
        "partial": sum(item[0] == "PARTIAL" for item in rows),
        "missing": sum(item[0] == "MISSING" for item in rows),
        "nativePasses": sum(item[1] == "PASS" for item in rows),
        "nativeFailures": sum(item[1] == "FAIL" for item in rows),
        "notRun": sum(item[1] == "NOT RUN" for item in rows),
        "blocked": sum(item[1] == "BLOCKED" for item in rows),
        "implementationUnknown": sum(item[0] == "UNKNOWN" for item in rows),
    }


PAIR_OUTCOMES = {("PASS", "PASS"): "bothPass", ("PASS", "FAIL"): "paruxPassPeerFail",
                 ("FAIL", "PASS"): "paruxFailPeerPass", ("FAIL", "FAIL"): "bothFail"}


def paired_native_counts(outcomes):
    observed = Counter(outcomes)
    return {outcome: observed[outcome] for outcome in (*PAIR_OUTCOMES.values(), "unpaired")}


def summarize(manifest, root):
    object_keys(manifest, ("schema", "providers", "runProfile", "scenarios"))
    if type(manifest["schema"]) is not int or manifest["schema"] != 1:
        raise ValueError("unsupported schema")
    versions, scenarios = manifest["providers"], manifest["scenarios"]
    run_profile = token(manifest["runProfile"])
    if not isinstance(versions, dict) or not 1 <= len(versions) <= 16:
        raise ValueError("invalid providers")
    providers = sorted(token(item) for item in versions)
    if "parux" not in providers or any(not isinstance(version, str) or not VERSION.fullmatch(version)
                                       for version in versions.values()):
        raise ValueError("providers must include parux and exact versions")
    if not isinstance(scenarios, list) or not 1 <= len(scenarios) <= 512:
        raise ValueError("invalid scenario count")
    matrix, cohort = {}, []
    for row in scenarios:
        object_keys(row, ("id", "area", "acceptance", "workloadSha256", "results"))
        key, area = token(row["id"]), token(row["area"])
        acceptance, workload = row["acceptance"], row["workloadSha256"]
        if (key in matrix or not isinstance(acceptance, str) or not acceptance.strip() or len(acceptance) > 500
                or not isinstance(workload, str) or not SHA256.fullmatch(workload)):
            raise ValueError("duplicate scenario, invalid acceptance criterion or missing workload identity")
        results = object_keys(row["results"], (), providers)
        cells = {p: read_result(results[p], root) if p in results else ("UNKNOWN", "NOT RUN", "", None) for p in providers}
        if any(value is None for value in results.values()):
            raise ValueError("omit a missing result rather than specifying null")
        matrix[key] = area, cells
        exclusions = [(p, cells[p][2]) for p in providers if cells[p][1] == "NOT APPLICABLE"]
        cohort.append((key, area, acceptance, workload, exclusions))
    scope = json.dumps((run_profile, sorted(versions.items()), sorted(cohort)),
                       ensure_ascii=True, separators=(",", ":")).encode("ascii")
    areas = sorted({area for area, _ in matrix.values()})
    peers = [p for p in providers if p != "parux"]
    # A receipt is not independent if both compared providers claim its bytes,
    # even under different scenario IDs or where the other provider is excluded.
    native_receipts = {p: Counter(cells[p][3] for _, cells in matrix.values() if cells[p][3] is not None)
                       for p in providers}
    shared_receipts = {p: native_receipts["parux"].keys() & native_receipts[p].keys() for p in peers}
    reused_receipts = {p: {digest for digest, claims in receipts.items() if claims > 1}
                        for p, receipts in native_receipts.items()}

    review = {}
    overlap = {p: [] for p in peers}
    for key, (area, cells) in sorted(matrix.items()):
        comparisons = {}
        for peer in peers:
            left, right = cells["parux"], cells[peer]
            if "NOT APPLICABLE" in (left[1], right[1]):
                comparisons[peer] = {"outcome": "excluded", "reasons": ["outsideSharedScope"]}
                continue
            reasons = []
            if left[3] in shared_receipts[peer] or right[3] in shared_receipts[peer]:
                reasons.append("sharedEvidence")
            if left[3] in reused_receipts["parux"] or right[3] in reused_receipts[peer]:
                reasons.append("reusedEvidence")
            outcome = PAIR_OUTCOMES.get((left[1], right[1]))
            if outcome is None:
                reasons.append("nativeResultMissing")
            pair = {"outcome": "unpaired" if reasons else outcome, "reasons": reasons}
            overlap[peer].append((area, cells, pair))
            comparisons[peer] = pair
        review[key] = {"area": area, "providers": {p: {
            "implementation": cells[p][0], "native": cells[p][1],
        } for p in providers}, "comparisons": comparisons}

    return {
        "evidenceMeaning": "operator-recorded; receipt hashes checked; native environment not independently attested",
        "cohortSha256": hashlib.sha256(scope).hexdigest(),
        "runProfile": run_profile,
        "versions": {p: versions[p] for p in providers},
        "coverage": {p: {
            "total": counts([cells[p] for _, cells in matrix.values() if cells[p][1] != "NOT APPLICABLE"]),
            "byArea": {area: counts([cells[p] for seen, cells in matrix.values()
                                    if seen == area and cells[p][1] != "NOT APPLICABLE"]) for area in areas}
        } for p in providers},
        "scenarioReview": review,
        "overlap": {p: {selected: counts([cells[selected] for _, cells, _ in rows])
                         for selected in ("parux", p)} for p, rows in overlap.items()},
        "pairedNative": {p: {
            "total": paired_native_counts(pair["outcome"] for _, _, pair in rows),
            "sharedEvidenceCount": sum("sharedEvidence" in pair["reasons"] for _, _, pair in rows),
            # Reasons can overlap for the same unpaired row; never add the two counts.
            "reusedEvidenceCount": sum("reusedEvidence" in pair["reasons"] for _, _, pair in rows),
            "byArea": {area: paired_native_counts(pair["outcome"] for seen, _, pair in rows if seen == area)
                       for area in areas}
        } for p, rows in overlap.items()},
    }


def planned_scope(plan):
    """Read the bounded catalog in the sole plan, never infer implementation or acceptance."""
    with plan.open("rb") as stream:
        raw = stream.read(MANIFEST_LIMIT + 1)
    if len(raw) > MANIFEST_LIMIT:
        raise ValueError("execution plan is too large")
    lines = raw.decode("utf-8").splitlines()
    heading = "### Initial Windows breadth cohort"
    if lines.count(heading) != 1:
        raise ValueError("expected one initial scope in the canonical plan")
    header = "| Outcome ID | Area | Plan | Comparable outcome |"
    section = []
    for line in lines[lines.index(heading) + 1:]:
        if line.startswith("#"):
            break
        section.append(line)
    if section.count(header) != 1:
        raise ValueError("expected one initial scenario table")
    i = section.index(header)
    if len(section) <= i + 2 or section[i + 1] != "|---|---|---|---|":
        raise ValueError("missing scenario table rows")
    scenarios, refs, areas = [], {}, {}
    finished = False
    for line in section[i + 2:]:
        if not line.startswith("|"):
            finished = True
            continue
        if finished:
            raise ValueError("the initial scenario table must be contiguous")
        if not line.endswith("|"):
            raise ValueError("invalid scenario table row")
        fields = [part.strip() for part in line[1:-1].split("|")]
        if len(fields) != 4:
            raise ValueError("invalid scenario table columns")
        identifier, area, reference, acceptance = fields
        identifier, area = token(identifier), token(area)
        if identifier in refs or not reference or len(reference) > 80 or not acceptance or len(acceptance) > 500:
            raise ValueError("duplicate scenario or invalid planned scope")
        refs[identifier] = reference
        areas[area] = areas.get(area, 0) + 1
        scenarios.append({"id": identifier, "area": area, "acceptance": acceptance,
                          "workloadSha256": None, "results": {}})
    if not 1 <= len(scenarios) <= 512:
        raise ValueError("invalid planned scenario count")
    return {"scope": "initial Windows cohort only", "frozen": False, "initialNativeStatus": "NOT RUN",
            "scenarioCount": len(scenarios), "scenarioCountByArea": dict(sorted(areas.items())),
            "planReferences": refs, "starterScenarios": scenarios}



def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path, nargs="?")
    parser.add_argument("--evidence-root", type=Path)
    parser.add_argument("--list-planned", action="store_true", help="List unfrozen starter scenarios from the execution plan")
    parser.add_argument("--expected-cohort", help="Refuse to report if the predeclared cohort changed")
    args = parser.parse_args()
    if args.list_planned:
        if any(value is not None for value in (args.manifest, args.evidence_root, args.expected_cohort)):
            parser.error("--list-planned cannot be combined with a result manifest or evidence options")
        try:
            plan = Path(__file__).resolve().parents[2] / "PARUX_EXECUTION_PLAN.md"
            print(json.dumps(planned_scope(plan), indent=2))
        except (OSError, ValueError):
            print("Planned scope not reported: invalid canonical plan scenario table.", file=sys.stderr)
            return 2
        return 0
    if args.manifest is None or args.evidence_root is None:
        parser.error("a manifest and --evidence-root are required unless listing planned scenarios")
    try:
        root = args.evidence_root.resolve(strict=True)
        if not root.is_dir():
            raise ValueError("evidence root must be a directory")
        result = summarize(bounded_json(args.manifest), root)
        if args.expected_cohort is not None and args.expected_cohort != result["cohortSha256"]:
            raise ValueError("predeclared cohort changed")
    except (OSError, ValueError, RecursionError):
        print("Coverage not reported: invalid manifest, cohort or evidence receipt.", file=sys.stderr)
        return 2
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
