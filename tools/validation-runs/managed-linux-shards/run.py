#!/usr/bin/env python3
"""Inventory/execute an already-built PaRuX Server xUnit assembly on Linux."""
import argparse
from collections import Counter, defaultdict
import hashlib
import json
import os
from pathlib import Path
import re
import selectors
import signal
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

PROJECT = Path("tests/PaRuX.Server.Tests/PaRuX.Server.Tests.csproj")
ASSEMBLY = PROJECT.parent / "bin/Release/net10.0/PaRuX.Server.Tests.dll"
# A small number of existing characterization suites use the global namespace.
# Both forms are constrained to literal CLR identifiers, never filter syntax.
FQN = r"(?:PaRuX\.Server\.Tests(?:\.[A-Za-z_][A-Za-z0-9_]*){2,}|[A-Z][A-Za-z0-9_]*Tests\.[A-Za-z_][A-Za-z0-9_]*)"
DISPLAY = re.compile(rf"({FQN})(?:\([^\r\n]*\))?")
HEADER = "The following Tests are available:"
MAX_ROWS = 30000
MAX_LOG = 24 * 1024 * 1024
MAX_BINARY = 128 * 1024 * 1024
MAX_TRX = 24 * 1024 * 1024
NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


def require(flag, message):
    if not flag:
        raise ValueError(message)


def display_method(display):
    require(len(display) <= 4096, "discovered test display exceeds bound")
    match = DISPLAY.fullmatch(display)
    require(match is not None, "unrecognized xUnit test display")
    return match[1]


def discovery(text):
    # VSTest records are LF-delimited. A Unicode NEL in an xUnit theory
    # display string is data, not a second discovery record.
    lines = [line.removesuffix("\r") for line in text.split("\n")]
    require(lines.count(HEADER) == 1, "missing or repeated xUnit discovery header")
    prefix, rows = lines[:lines.index(HEADER)], lines[lines.index(HEADER) + 1:]
    require(sum(line.startswith("Test run for ") and "PaRuX.Server.Tests.dll" in line for line in prefix) == 1,
            "discovery did not announce the expected isolated Server test assembly")
    require(all(not re.search(r"warning|error|failed|aborted|exception", line, re.I)
                for line in prefix if not line.startswith("Test run for ")),
            "discovery emitted a warning or error")
    found = Counter()
    for line in rows:
        if not line.strip():
            continue
        require(line.startswith("    ") and not line.startswith("     "), "unrecognized xUnit discovery line")
        name = line[4:]
        display_method(name)
        found[name] += 1
    require(0 < found.total() <= MAX_ROWS, "empty or over-budget xUnit test discovery")
    return found


def make_plan(found, rows_per_shard):
    classes = defaultdict(Counter)
    for display, count in sorted(found.items()):
        classes[display_method(display).rsplit(".", 1)[0]][display] = count
    shards = []
    selected, count = [], 0
    for name, cases in sorted(classes.items()):
        if selected and count + cases.total() > rows_per_shard:
            shards.append(selected)
            selected, count = [], 0
        selected.append(name)
        count += cases.total()
    if selected:
        shards.append(selected)
    return shards, classes


def test_filter(expected):
    methods = sorted({display_method(name) for name in expected})
    expression = "|".join("FullyQualifiedName=" + method for method in methods)
    require(0 < len(expression) <= 48 * 1024, "exact VSTest filter exceeds command bound")
    return expression


def bounded_artifact(path, maximum):
    require(path.is_file() and not path.is_symlink() and path.stat().st_size <= maximum,
            "missing, linked, or over-budget evidence")
    with path.open("rb") as stream:
        value = stream.read(maximum + 1)
    require(len(value) <= maximum, "evidence grew beyond bound")
    return value


def inspect_trx(path, expected, assembly):
    raw = bounded_artifact(path, MAX_TRX)
    require(b"<!DOCTYPE" not in raw.upper() and b"<!ENTITY" not in raw.upper()
            and b"\x00" not in raw, "unsupported TRX encoding or markup")
    root = ET.fromstring(raw)
    require(root.tag == f"{{{NS['t']}}}TestRun", "not a supported VSTest TRX")
    definitions = {}
    for entry in root.findall("t:TestDefinitions/t:UnitTest", NS):
        method = entry.find("t:TestMethod", NS)
        ident, display = entry.get("id"), entry.get("name")
        require(ident and ident not in definitions and method is not None and display, "ambiguous TRX definition")
        qualified = method.get("className", "") + "." + method.get("name", "")
        require(display_method(display) == qualified and method.get("codeBase") == str(assembly)
                and method.get("adapterTypeName", "").startswith("executor://xunit/"),
                "unexpected TRX test scope or adapter")
        definitions[ident] = display
    observed, outcomes, skips, row_ids, result_ids = Counter(), Counter(), [], set(), set()
    for row in root.findall("t:Results/t:UnitTestResult", NS):
        ident, display, run_id = row.get("testId"), row.get("testName"), row.get("executionId")
        require(ident in definitions and ident not in result_ids and display == definitions[ident]
                and run_id and run_id not in row_ids, "unbound or duplicate TRX row")
        row_ids.add(run_id)
        result_ids.add(ident)
        outcome = row.get("outcome")
        observed[display] += 1
        outcomes[outcome] += 1
        if outcome == "NotExecuted":
            reason = row.findtext("t:Output/t:ErrorInfo/t:Message", namespaces=NS)
            require(reason and reason.strip(), "NotExecuted row lacks explicit xUnit skip reason")
            skips.append({"test": display, "reason": reason.strip()})
    summary = root.find("t:ResultSummary", NS)
    counters = None if summary is None else summary.find("t:Counters", NS)
    require(counters is not None and observed.total() <= MAX_ROWS, "TRX has no bounded result counters")
    keys = ("total", "executed", "passed", "failed", "error", "timeout", "aborted", "inconclusive",
            "passedButRunAborted", "notRunnable", "notExecuted", "disconnected", "warning", "completed",
            "inProgress", "pending")
    counts = {key: int(counters.get(key, "-1")) for key in keys}
    require(all(value >= 0 for value in counts.values()), "invalid TRX counters")
    require(counts["total"] == observed.total() and counts["passed"] == outcomes["Passed"]
            and counts["failed"] == outcomes["Failed"]
            and counts["executed"] == outcomes["Passed"] + outcomes["Failed"]
            and counts["notExecuted"] in (0, outcomes["NotExecuted"]), "TRX counters disagree with collected rows")
    bad = set(outcomes) - {"Passed", "Failed", "NotExecuted"}
    summary_bad = set(keys) - {"total", "executed", "passed", "failed", "notExecuted"}
    summary_outcome = summary.get("outcome")
    return {
        "missing": sorted((expected - observed).elements()),
        "unexpected": sorted((observed - expected).elements()),
        "passed": outcomes["Passed"], "failed": outcomes["Failed"], "explicit_skips": skips,
        "abort": bool(bad or any(counts[x] for x in summary_bad) or summary_outcome not in {"Completed", "Failed", "Passed"}
                      or summary_outcome == "Failed" and not outcomes["Failed"]
                      or summary_outcome == "Passed" and outcomes["Failed"]),
    }


def process(command, cwd, env, log, timeout):
    deadline = time.monotonic() + timeout
    with log.open("xb") as output, subprocess.Popen(command, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, start_new_session=True) as child:
        def finish_group():
            # Until its leader is reaped, this ID cannot be recycled into an
            # unrelated process group. Keep that invariant even on successful exit.
            try:
                os.killpg(child.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
        try:
            with selectors.DefaultSelector() as selection:
                selection.register(child.stdout, selectors.EVENT_READ)
                size = 0
                while True:
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        return {"exit": None, "abort": "time bound exceeded"}
                    ready = selection.select(remaining)
                    if not ready:
                        return {"exit": None, "abort": "time bound exceeded"}
                    data = os.read(child.stdout.fileno(), 65536)
                    if not data:
                        break
                    if len(data) > MAX_LOG - size:
                        return {"exit": None, "abort": "output bound exceeded"}
                    output.write(data)
                    size += len(data)
            while (remaining := deadline - time.monotonic()) > 0:
                # Observe exit without reaping; the process group is still ours.
                if os.waitid(os.P_PID, child.pid, os.WEXITED | os.WNOHANG | os.WNOWAIT) is not None:
                    finish_group()
                    return {"exit": child.wait(), "abort": None}
                time.sleep(min(0.01, remaining))
            return {"exit": None, "abort": "time bound exceeded"}
        finally:
            # Real test hosts can leave children behind when they abort.
            if child.returncode is None:
                finish_group()


def harness_env(dotnet, phase):
    paths = {key: phase / value for key, value in {
        "HOME": "home", "TMPDIR": "tmp", "XDG_DATA_HOME": "xdg-data", "XDG_CACHE_HOME": "xdg-cache",
        "XDG_CONFIG_HOME": "xdg-config", "XDG_STATE_HOME": "xdg-state", "DOTNET_CLI_HOME": "dotnet",
        "PARUX_DATA_ROOT": "parux-data",
    }.items()}
    for path in paths.values():
        path.mkdir(mode=0o700)
    return {**{key: str(path) for key, path in paths.items()},
            "PATH": f"{dotnet.parent}:/usr/bin:/bin", "DOTNET_ROOT": str(dotnet.parent),
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1", "DOTNET_PROCESSOR_COUNT": "2",
            "DOTNET_CLI_UI_LANGUAGE": "en-US", "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "true",
            "DOTNET_GENERATE_ASPNET_CERTIFICATE": "0", "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "0",
            "MSBUILDDISABLENODEREUSE": "1", "LC_ALL": "C.UTF-8", "TZ": "UTC"}


def checked_git(repo, args):
    env = {"PATH": "/usr/bin:/bin", "HOME": "/nonexistent", "LC_ALL": "C",
           "GIT_CONFIG_NOSYSTEM": "1", "GIT_OPTIONAL_LOCKS": "0"}
    return subprocess.run(["git", "-c", "core.fsmonitor=false", "-C", str(repo), *args], check=True, capture_output=True,
                          text=True, timeout=15, env=env).stdout.strip()


def repo_snapshot(repo, revision, digest):
    require(checked_git(repo, ["rev-parse", "--show-toplevel"]) == str(repo), "not the checkout root")
    require(checked_git(repo, ["rev-parse", "HEAD"]) == revision, "checkout HEAD differs from requested full commit")
    require(not checked_git(repo, ["status", "--porcelain=v1", "--untracked-files=normal"]), "checkout is not clean")
    for relative in (PROJECT, ASSEMBLY):
        candidate = repo / relative
        require(candidate.resolve(strict=True) == candidate and candidate.is_file(), "noncanonical project or assembly path")
    require(hashlib.sha256(bounded_artifact(repo / ASSEMBLY, MAX_BINARY)).hexdigest() == digest,
            "compiled test assembly SHA-256 differs from supplied build record")


def run(args):
    require(sys.platform == "linux", "this harness supports Linux only")
    os.umask(0o077)
    repo = args.checkout.resolve(strict=True)
    dotnet = args.dotnet.resolve(strict=True)
    require(dotnet.is_file() and os.access(dotnet, os.X_OK) and dotnet.name == "dotnet", "expected explicit .NET CLI")
    require(re.fullmatch(r"[a-f0-9]{40}", args.commit) and re.fullmatch(r"[a-f0-9]{64}", args.assembly_sha256),
            "expected exact full Git commit and test assembly SHA-256")
    require(1 <= args.rows_per_shard <= 1000 and 1 <= args.timeout <= 3600
            and 1 <= args.max_shards <= 256 and 1 <= args.wall_time <= 7200
            and 64 <= args.evidence_mib <= 512, "invalid resource bounds")
    require(args.run or args.only_class is None, "class selection requires explicit --run")
    repo_snapshot(repo, args.commit, args.assembly_sha256)
    work = Path(tempfile.mkdtemp(prefix="parux-managed-shards-", dir="/tmp"))
    summary_path = work / "summary.json"
    print(f"Evidence: {summary_path}", flush=True)
    overall = {"mode": "run" if args.run else "dry plan", "commit": args.commit,
               "assembly_sha256": args.assembly_sha256, "native_certification": "NOT RUN",
               "suite_result": "ABORT", "discovery_complete": False, "all_discovered_rows_accounted": False,
               "successful_suite_complete": False,
               "shards": []}
    def save():
        summary_path.write_text(json.dumps(overall, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    save()
    try:
        list_phase = work / "discover"
        list_phase.mkdir(mode=0o700)
        common = [str(dotnet), "test", str(repo / PROJECT), "-c", "Release", "--no-build", "--no-restore"]
        result = process([*common, "--list-tests"], list_phase, harness_env(dotnet, list_phase),
                         list_phase / "run.log", min(args.timeout, 120))
        overall["discovery_process"] = result
        require(result["exit"] == 0 and not result["abort"], "test discovery failed or aborted")
        found = discovery(bounded_artifact(list_phase / "run.log", MAX_LOG).decode("utf-8"))
        shards, classes = make_plan(found, args.rows_per_shard)
        require(len(shards) <= 300, "discovered scope exceeds maximum planning shard count")
        if args.only_class:
            require(args.only_class in classes, "requested class does not exactly match discovered scope")
            planned = [[args.only_class]]
        else:
            planned = shards
        desired = []
        for group in planned:
            expected = sum((classes[klass] for klass in group), Counter())
            desired.append((group, expected, test_filter(expected)))
        overall.update(discovery_complete=True, discovered_rows=found.total(), discovered_classes=len(classes),
                       discovered_methods=len({display_method(name) for name in found}))
        (work / "inventory.json").write_text(json.dumps(found, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        overall["planned_rows"] = sum(counts.total() for _, counts, _ in desired)
        remaining = found.copy()
        if args.run:
            time_limit = time.monotonic() + args.wall_time
            evidence_bytes = (list_phase / "run.log").stat().st_size
            for index, (group, expected, expression) in enumerate(desired, 1):
                if index > args.max_shards or time.monotonic() >= time_limit or (
                        evidence_bytes + MAX_LOG + MAX_TRX > args.evidence_mib * 1024 * 1024):
                    overall["execution_capped"] = True
                    break
                repo_snapshot(repo, args.commit, args.assembly_sha256)
                phase = work / f"shard-{index:03d}"
                phase.mkdir(mode=0o700)
                item = {"number": index, "classes": group, "expected_rows": expected.total(),
                        "status": "ABORT"}
                overall["shards"].append(item)
                save()
                timing = process([*common, "--filter", expression, "--logger", "trx;LogFileName=result.trx",
                                  "--results-directory", str(phase)], phase, harness_env(dotnet, phase),
                                 phase / "run.log", min(args.timeout, max(0.001, time_limit - time.monotonic())))
                evidence_bytes += (phase / "run.log").stat().st_size
                trx = phase / "result.trx"
                if trx.is_file() and not trx.is_symlink():
                    evidence_bytes += trx.stat().st_size
                item["process"] = timing
                try:
                    proof = inspect_trx(phase / "result.trx", expected, repo / ASSEMBLY)
                    item.update(proof)
                    if not proof["missing"] and not proof["unexpected"] and not proof["abort"] and not timing["abort"]:
                        if timing["exit"] == 0 and not proof["failed"]:
                            item["status"] = "PASS" if not proof["explicit_skips"] else "PASS WITH EXPLICIT SKIPS"
                        elif timing["exit"] == 1 and proof["failed"]:
                            item["status"] = "FAIL"
                        if item["status"] != "ABORT":
                            remaining.subtract(expected)
                            remaining = +remaining
                except (ValueError, OSError, ET.ParseError) as error:
                    item["evidence_problem"] = str(error)
                save()
            repo_snapshot(repo, args.commit, args.assembly_sha256)
        else:
            overall["shards"] = [{"number": n, "classes": group, "expected_rows": counts.total(), "status": "NOT RUN"}
                                  for n, (group, counts, _) in enumerate(desired, 1)]
        overall["missing_discovered_rows"] = sorted(remaining.elements())
        statuses = {item["status"] for item in overall["shards"]}
        complete = args.run and args.only_class is None and not remaining and "ABORT" not in statuses and "FAIL" not in statuses
        overall["all_discovered_rows_accounted"] = not remaining
        overall["successful_suite_complete"] = complete
        overall["suite_result"] = (
            "NOT RUN" if not args.run else "ABORT" if "ABORT" in statuses else "FAIL" if "FAIL" in statuses
            else "INCOMPLETE" if not complete else "PASS WITH EXPLICIT SKIPS" if "PASS WITH EXPLICIT SKIPS" in statuses
            else "PASS")
        save()
        return 0 if complete or not args.run else 1
    except (ValueError, OSError, ET.ParseError, subprocess.SubprocessError) as error:
        overall["error"] = str(error)
        save()
        return 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--checkout", type=Path, required=True)
    parser.add_argument("--dotnet", type=Path, required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--assembly-sha256", required=True)
    parser.add_argument("--run", action="store_true")
    parser.add_argument("--only-class")
    parser.add_argument("--rows-per-shard", type=int, default=120)
    parser.add_argument("--max-shards", type=int, default=256)
    parser.add_argument("--timeout", type=int, default=240)
    parser.add_argument("--wall-time", type=int, default=1800)
    parser.add_argument("--evidence-mib", type=int, default=384)
    try:
        return run(parser.parse_args())
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        print(f"ABORT: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
