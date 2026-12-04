#!/usr/bin/env python3
"""Inventory/execute an already-built PaRuX Server xUnit assembly on Linux."""
import argparse
from collections import Counter, defaultdict
import hashlib
import ipaddress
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
import uuid
import xml.etree.ElementTree as ET

PROJECT = Path("tests/PaRuX.Server.Tests/PaRuX.Server.Tests.csproj")
ASSEMBLY = PROJECT.parent / "bin/Release/net10.0/PaRuX.Server.Tests.dll"
MVC_MANIFEST = ASSEMBLY.with_name("MvcTestingAppManifest.json")
MVC_PROJECTS = {name: Path("src") / name / (name + ".csproj")
                for name in ("PaRuX.Server", "PaRuX.Contracts", "PaRuX.Intelligence")}
MVC_KEY = re.compile(r"(PaRuX\.(?:Server|Contracts|Intelligence)), "
                     r"Version=((?:[0-9]{1,5}\.){3}[0-9]{1,5}), Culture=neutral, PublicKeyToken=null")
MAX_MVC_MANIFEST = 8 * 1024
MAX_PWSH_BINARY = 32 * 1024 * 1024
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
BATCH_SCHEMA = "parux-linux-shards-v4"
ENVIRONMENT_PROFILE = "isolated-profile-tree-v1"
MVC_BINDING = "validated MVC manifest + explicit checkout content roots"
FINISH_LOG = re.compile(r"^(Passed!|Failed!) +-[ ]+Failed: +([0-9]+), Passed: +([0-9]+), "
                        r"Skipped: +([0-9]+), Total: +([0-9]+), Duration: .+ - PaRuX.Server.Tests.dll \(net10.0\)$",
                        re.MULTILINE)


def require(flag, message):
    if not flag:
        raise ValueError(message)


# This observation is deliberately strict. It neither creates nor owns a network namespace.
OFFLINE_PROC = {
    "devices": Path("/proc/net/dev"),
    "ipv4": Path("/proc/net/route"),
    "ipv6": Path("/proc/net/ipv6_route"),
    "fib": Path("/proc/net/fib_trie"),
    "loopback_flags": Path("/sys/class/net/lo/flags"),
}
MAX_OFFLINE_OBSERVATION = 64 * 1024
OFFLINE_READY = "OBSERVED_LOOPBACK_ONLY"


def read_kernel_observation(path):
    # procfs file size is commonly reported as zero: bound the actual read, not stat().
    with path.open("rb") as stream:
        return stream.read(MAX_OFFLINE_OBSERVATION + 1)


def offline_preflight(read=read_kernel_observation, platform=None):
    """Observe bounded local kernel text only; never bind, connect, resolve or launch a tool."""
    if (sys.platform if platform is None else platform) != "linux":
        return {"status": "BLOCKED", "reason": "Linux kernel network state is unavailable"}

    def evidence(key):
        try:
            raw = read(OFFLINE_PROC[key])
            require(bool(raw) and len(raw) <= MAX_OFFLINE_OBSERVATION and
                    re.fullmatch(rb"[\t\n\r -~]+", raw) is not None, "malformed or over-budget data")
            return raw.decode("ascii")
        except (OSError, ValueError):
            raise ValueError(f"{key} observation unavailable, malformed or over budget") from None

    try:
        devices = evidence("devices").splitlines()
        require(len(devices) >= 3 and [field.strip() for field in devices[0].split("|")] ==
                ["Inter-", "Receive", "Transmit"] and devices[1].split() ==
                ("face |bytes packets errs drop fifo frame compressed multicast|bytes packets errs "
                 "drop fifo colls carrier compressed").split(), "unrecognized interface table")
        names = []
        for line in devices[2:]:
            name, colon, counters = line.strip().partition(":")
            fields = counters.split()
            require(colon == ":" and bool(name) and len(fields) == 16 and
                    all(re.fullmatch(r"[0-9]{1,20}", field) for field in fields), "unrecognized interface record")
            names.append(name)
        require(names == ["lo"], "expected exactly one interface: lo")

        routes4 = evidence("ipv4").splitlines()
        require(routes4[0].split() == "Iface Destination Gateway Flags RefCnt Use Metric Mask MTU Window IRTT".split(),
                "unrecognized IPv4 route table")
        for line in routes4[1:]:
            fields = line.split()
            require(len(fields) == 11 and all(re.fullmatch(r"[0-9A-Fa-f]{8}", fields[i]) for i in (1, 2, 7))
                    and re.fullmatch(r"[0-9A-Fa-f]{1,8}", fields[3]) and
                    all(re.fullmatch(r"[0-9]{1,20}", fields[i]) for i in (4, 5, 6, 8, 9, 10)),
                    "unrecognized IPv4 route")
            require(fields[0] == "lo" and int(fields[2], 16) == 0, "external interface or gateway in IPv4 routes")
            address = int(fields[1], 16).to_bytes(4, "little")
            mask = int(fields[7], 16).to_bytes(4, "little")
            try:
                network = ipaddress.IPv4Network((str(ipaddress.IPv4Address(address)), str(ipaddress.IPv4Address(mask))))
            except ValueError:
                raise ValueError("unrecognized IPv4 route prefix") from None
            require(network.subnet_of(ipaddress.IPv4Network("127.0.0.0/8")), "default or non-loopback IPv4 route")

        routes6 = evidence("ipv6").splitlines()
        for line in routes6:
            fields = line.split()
            require(len(fields) == 10 and all(re.fullmatch(r"[0-9a-f]{32}", fields[i]) for i in (0, 2, 4))
                    and all(re.fullmatch(r"[0-9a-f]{2}", fields[i]) for i in (1, 3)) and
                    all(re.fullmatch(r"[0-9a-f]{8}", fields[i]) for i in (5, 6, 7, 8)),
                    "unrecognized IPv6 route")
            require(fields[9] == "lo" and all(int(fields[i], 16) == 0 for i in (2, 3, 4)),
                    "external interface, source prefix or gateway in IPv6 routes")
            dest, prefix, metric, flags = (int(fields[i], 16) for i in (0, 1, 5, 8))
            # Linux emits a reject/nonexthop sentinel for ::/0 even in an empty namespace.
            # Only this exact non-routing placeholder is acceptable; an active default is not.
            if (dest, prefix, metric, flags) == (0, 0, 0xffffffff, 0x00200200):
                continue
            require(dest == 1 and prefix == 128, "default or non-loopback IPv6 route")

        table = None
        leaf = None
        ipv4_local_address = False
        for line in evidence("fib").splitlines():
            if line in {"Main:", "Local:"}:
                table, leaf = line, None
                continue
            require(table is not None, "unrecognized IPv4 forwarding table")
            route_node = re.fullmatch(r"\s*[+|]-- ([0-9.]+)(?:/([0-9]{1,2}) [0-9]+ [0-9]+ [0-9]+)?", line)
            if route_node is not None:
                try:
                    network = ipaddress.IPv4Network((route_node[1], int(route_node[2] or 32)))
                except ValueError:
                    raise ValueError("unrecognized IPv4 forwarding prefix") from None
                require(network.subnet_of(ipaddress.IPv4Network("127.0.0.0/8")), "non-loopback IPv4 forwarding prefix")
                leaf = route_node[1] if route_node[2] is None else None
                continue
            require(leaf is not None and
                    re.fullmatch(r"\s*/(?:[0-9]|[12][0-9]|3[0-2]) (?:host LOCAL|link BROADCAST|host UNICAST)", line),
                    "unrecognized IPv4 forwarding leaf")
            if table == "Local:" and leaf == "127.0.0.1" and line.strip() == "/32 host LOCAL":
                ipv4_local_address = True
        require(ipv4_local_address, "no local IPv4 loopback address in forwarding evidence")

        flags = evidence("loopback_flags").strip()
        require(re.fullmatch(r"0x[0-9a-fA-F]{1,8}", flags) is not None, "unrecognized loopback flags")
        require(int(flags, 16) & 0x9 == 0x9, "lo is not both up and identified as a loopback interface")
    except ValueError as error:
        return {"status": "BLOCKED", "reason": str(error)}
    return {"status": OFFLINE_READY, "reason": "only active IPv4 loopback and no external network route observed"}


def require_offline_observation():
    result = offline_preflight()
    require(result["status"] == OFFLINE_READY, "offline preflight BLOCKED: " + result["reason"])
    return result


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
        "trx_sha256": hashlib.sha256(raw).hexdigest(),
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


def harness_env(dotnet, phase, repo, pwsh_profile=None):
    # Some product protections interpret HOME's parent as the users tree.
    # Keep phase-local temporary/data paths outside that protected tree.
    (phase / "profiles").mkdir(mode=0o700)
    paths = {key: phase / value for key, value in {
        "HOME": "profiles/current-user", "TMPDIR": "tmp", "XDG_DATA_HOME": "xdg-data", "XDG_CACHE_HOME": "xdg-cache",
        "XDG_CONFIG_HOME": "xdg-config", "XDG_STATE_HOME": "xdg-state", "DOTNET_CLI_HOME": "dotnet",
        "PARUX_DATA_ROOT": "parux-data",
    }.items()}
    for path in paths.values():
        path.mkdir(mode=0o700)
    # ASP.NET Core checks this explicit setting before its manifest/key fallback.
    content_roots = {"ASPNETCORE_TEST_CONTENTROOT_" + name.upper().replace(".", "_"):
                     str(repo / relative.parent) for name, relative in MVC_PROJECTS.items()}
    search_path = f"{dotnet.parent}:/usr/bin:/bin"
    if pwsh_profile is not None:
        executable = verify_pwsh(pwsh_profile)
        tool_bin = phase / "explicit-tools"
        tool_bin.mkdir(mode=0o700)
        (tool_bin / "pwsh").symlink_to(executable)
        search_path = f"{tool_bin}:{search_path}"
    return {**{key: str(path) for key, path in paths.items()}, **content_roots,
            "PATH": search_path, "DOTNET_ROOT": str(dotnet.parent),
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1", "DOTNET_PROCESSOR_COUNT": "2",
            "DOTNET_CLI_UI_LANGUAGE": "en-US", "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "true",
            "POWERSHELL_TELEMETRY_OPTOUT": "1", "POWERSHELL_UPDATECHECK": "Off",
            "VSTEST_TELEMETRY_OPTEDIN": "0",
            "DOTNET_GENERATE_ASPNET_CERTIFICATE": "0", "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "0",
            "MSBUILDDISABLENODEREUSE": "1", "LC_ALL": "C.UTF-8", "TZ": "UTC"}


def checked_git(repo, args):
    env = {"PATH": "/usr/bin:/bin", "HOME": "/nonexistent", "LC_ALL": "C",
           "GIT_CONFIG_NOSYSTEM": "1", "GIT_OPTIONAL_LOCKS": "0"}
    return subprocess.run(["git", "-c", "core.fsmonitor=false", "-C", str(repo), *args], check=True, capture_output=True,
                          text=True, timeout=15, env=env).stdout.strip()


def validate_mvc_manifest(repo, expected_sha256):
    manifest = repo / MVC_MANIFEST
    require(manifest.resolve(strict=True) == manifest,
            "MVC test manifest must be canonical and inside the selected checkout")
    raw = bounded_artifact(manifest, MAX_MVC_MANIFEST)
    require(hashlib.sha256(raw).hexdigest() == expected_sha256,
            "MVC test manifest SHA-256 differs from supplied build record")
    try:
        mapping = json.loads(raw.decode("utf-8"), object_pairs_hook=no_duplicate_json_fields)
    except RecursionError as error:
        raise ValueError("over-nested MVC test manifest") from error
    require(isinstance(mapping, dict) and len(mapping) == len(MVC_PROJECTS),
            "MVC test manifest must list exactly the three expected projects")
    verified = set()
    for identity, value in mapping.items():
        key = MVC_KEY.fullmatch(identity)
        require(key is not None and key[1] not in verified
                and all(str(int(part)) == part and int(part) <= 65535 for part in key[2].split(".")),
                "unexpected or duplicate MVC assembly identity")
        name = key[1]
        project = repo / MVC_PROJECTS[name]
        expected = project.parent
        require(isinstance(value, str) and value == str(expected),
                "MVC content root does not equal its expected checkout source directory: " + name)
        require(expected.resolve(strict=True) == expected and expected.is_dir()
                and project.resolve(strict=True) == project and project.is_file(),
                "MVC source directory or project is not canonical: " + name)
        verified.add(name)
    expected_tracked = {relative.as_posix() for relative in MVC_PROJECTS.values()}
    tracked = checked_git(repo, ["ls-files", "--error-unmatch", "--", *sorted(expected_tracked)])
    require(set(tracked.splitlines()) == expected_tracked, "MVC content-root projects are not exactly tracked")
    return expected_sha256


def requested_pwsh(path, sha256):
    if path is None and sha256 is None:
        return None
    require(path is not None and sha256 is not None and path.is_absolute() and path.name == "pwsh"
            and re.fullmatch(r"[a-f0-9]{64}", sha256), "use --pwsh with an absolute pwsh path and --pwsh-sha256")
    return {"path": str(path), "sha256": sha256}


def verify_pwsh(profile):
    path = Path(profile["path"])
    require(path.resolve(strict=True) == path and path.is_file() and os.access(path, os.X_OK),
            "explicit pwsh executable must be canonical, regular and executable")
    require(hashlib.sha256(bounded_artifact(path, MAX_PWSH_BINARY)).hexdigest() == profile["sha256"],
            "explicit pwsh SHA-256 differs from supplied tool record")
    return path


def repo_snapshot(repo, revision, digest, mvc_manifest_sha256, pwsh_profile=None):
    require(checked_git(repo, ["rev-parse", "--show-toplevel"]) == str(repo), "not the checkout root")
    require(checked_git(repo, ["rev-parse", "HEAD"]) == revision, "checkout HEAD differs from requested full commit")
    require(not checked_git(repo, ["status", "--porcelain=v1", "--untracked-files=normal"]), "checkout is not clean")
    for relative in (PROJECT, ASSEMBLY):
        candidate = repo / relative
        require(candidate.resolve(strict=True) == candidate and candidate.is_file(), "noncanonical project or assembly path")
    require(hashlib.sha256(bounded_artifact(repo / ASSEMBLY, MAX_BINARY)).hexdigest() == digest,
            "compiled test assembly SHA-256 differs from supplied build record")
    validate_mvc_manifest(repo, mvc_manifest_sha256)
    if pwsh_profile is not None:
        verify_pwsh(pwsh_profile)


def build_plan(found, rows_per_shard, commit, assembly_sha256, mvc_manifest_sha256, pwsh_profile=None):
    groups, classes = make_plan(found, rows_per_shard)
    require(len(groups) <= 300, "discovered scope exceeds maximum planning shard count")
    identity = [BATCH_SCHEMA, ENVIRONMENT_PROFILE, commit, assembly_sha256, mvc_manifest_sha256, rows_per_shard,
                groups, sorted(found.items())]
    if pwsh_profile is not None:
        identity.append(["pwsh", pwsh_profile["path"], pwsh_profile["sha256"]])
    encoded = json.dumps(identity, ensure_ascii=True, separators=(",", ":"))
    digest = hashlib.sha256(encoded.encode("utf-8")).hexdigest()
    return digest, groups, classes


def shard_summary(overall, remaining, requested_run, allow_complete, batch_abort=False):
    statuses = {item["status"] for item in overall["shards"]}
    complete = (requested_run and allow_complete and not remaining and not batch_abort
                and not statuses.intersection({"ABORT", "FAIL", "PASS WITH EXPLICIT SKIPS"}))
    overall["missing_discovered_rows"] = sorted(remaining.elements())
    overall["all_discovered_rows_accounted"] = not remaining
    overall["successful_suite_complete"] = complete
    overall["suite_result"] = (
        "NOT RUN" if not requested_run else "ABORT" if batch_abort or "ABORT" in statuses
        else "FAIL" if "FAIL" in statuses else "INCOMPLETE" if not complete else "PASS")
    return complete


def plain_evidence_dir(path):
    require(path.is_absolute() and path.resolve(strict=True) == path and path.is_dir(),
            "missing or noncanonical evidence directory")
    return path


def raw_shard(phase, expected, assembly, timing):
    require(isinstance(timing, dict) and set(timing) == {"exit", "abort"}
            and (timing["exit"] is None or type(timing["exit"]) is int)
            and (timing["abort"] is None or isinstance(timing["abort"], str)), "invalid shard termination record")
    proof = inspect_trx(phase / "result.trx", expected, assembly)
    console_bytes = bounded_artifact(phase / "run.log", MAX_LOG)
    proof["console_sha256"] = hashlib.sha256(console_bytes).hexdigest()
    matches = FINISH_LOG.findall(console_bytes.decode("utf-8"))
    proof["status"] = "ABORT"
    if proof["missing"] or proof["unexpected"] or proof["abort"] or timing["abort"] or len(matches) != 1:
        proof["abort"] = True
        return proof
    marker, failed, passed, skipped, total = matches[0]
    require(tuple(map(int, (failed, passed, skipped, total))) ==
            (proof["failed"], proof["passed"], len(proof["explicit_skips"]), expected.total()),
            "console terminal result contradicts raw TRX")
    if timing["exit"] == 0 and not proof["failed"] and marker == "Passed!":
        proof["status"] = "PASS" if not proof["explicit_skips"] else "PASS WITH EXPLICIT SKIPS"
    elif timing["exit"] == 1 and proof["failed"] and marker == "Failed!":
        proof["status"] = "FAIL"
    proof["abort"] = proof["status"] == "ABORT"
    return proof


def no_duplicate_json_fields(items):
    result = {}
    for key, value in items:
        require(key not in result, "ambiguous duplicate evidence metadata field")
        result[key] = value
    return result


def merge_batches(paths, repo, commit, assembly_sha256, mvc_manifest_sha256, rows_per_shard, pwsh_profile=None):
    require(1 <= len(paths) <= 64, "evidence batch count outside merge bounds")
    combined, identifiers, roots = {}, set(), set()
    common_found, common_plan = None, None
    batch_abort = False
    for supplied in paths:
        phase = plain_evidence_dir(supplied.absolute())
        require(phase not in roots, "repeated evidence directory")
        roots.add(phase)
        try:
            batch = json.loads(bounded_artifact(phase / "summary.json", MAX_LOG).decode("utf-8"),
                               object_pairs_hook=no_duplicate_json_fields)
        except RecursionError as error:
            raise ValueError("over-nested batch summary") from error
        require(isinstance(batch, dict) and batch.get("schema") == BATCH_SCHEMA
                and batch.get("environment_profile") == ENVIRONMENT_PROFILE and batch.get("mode") == "run"
                and batch.get("checkout") == str(repo) and batch.get("commit") == commit
                and batch.get("assembly_sha256") == assembly_sha256 and batch.get("rows_per_shard") == rows_per_shard
                and batch.get("mvc_manifest_sha256") == mvc_manifest_sha256 and batch.get("mvc_binding") == MVC_BINDING
                and batch.get("pwsh") == pwsh_profile
                and batch.get("selection") == "plan" and batch.get("discovery_complete") is True
                and batch.get("discovery_process") == {"exit": 0, "abort": None}, "mixed or nonmergeable batch identity")
        identifier = batch.get("batch_id")
        require(isinstance(identifier, str) and re.fullmatch(r"[a-f0-9]{32}", identifier)
                and identifier not in identifiers, "missing or repeated batch identity")
        identifiers.add(identifier)
        discover = plain_evidence_dir(phase / "discover")
        discovery_bytes = bounded_artifact(discover / "run.log", MAX_LOG)
        require(batch.get("discovery_sha256") == hashlib.sha256(discovery_bytes).hexdigest(),
                "raw discovery bytes changed since batch collection")
        discovery_log = discovery_bytes.decode("utf-8")
        require(any(line.startswith(f"Test run for {repo / ASSEMBLY} (") for line in discovery_log.split("\n")),
                "raw discovery used a different assembly path")
        found = discovery(discovery_log)
        plan, groups, classes = build_plan(found, rows_per_shard, commit, assembly_sha256, mvc_manifest_sha256, pwsh_profile)
        require(batch.get("plan_id") == plan and batch.get("plan_shards") == len(groups)
                and batch.get("discovered_rows") == found.total(), "batch disagrees with raw discovery plan")
        if common_plan is None:
            common_plan, common_found = plan, found
        require(common_plan == plan and common_found == found, "mixed raw discovery plans")
        start, entries = batch.get("start_shard"), batch.get("shards")
        require(type(start) is int and 1 <= start <= len(groups) and isinstance(entries, list)
                and 0 <= len(entries) <= len(groups) - start + 1, "invalid stable shard range")
        raw_ordinals = set()
        for index, child in enumerate(phase.iterdir()):
            require(index < 320, "over-budget evidence directory entries")
            if child.name.startswith("shard-"):
                raw_ordinals.add(child.name)
        require(raw_ordinals == {f"shard-{n:03d}" for n in range(start, start + len(entries))},
                "unrecorded or missing physical shard directory")
        batch_abort |= not entries or "error" in batch
        for number, entry in enumerate(entries, start):
            require(isinstance(entry, dict) and type(entry.get("number")) is int and entry["number"] == number
                    and number not in combined, "overlapping, missing or reordered shard ordinal")
            group = groups[number - 1]
            expected = sum((classes[klass] for klass in group), Counter())
            require(entry.get("classes") == group and entry.get("expected_rows") == expected.total(),
                    "shard scope differs from its discovery-plan ordinal")
            directory = plain_evidence_dir(phase / f"shard-{number:03d}")
            item = {"number": number, "classes": group, "expected_rows": expected.total(),
                    "batch_id": identifier, "status": "ABORT"}
            status = entry.get("status")
            require(isinstance(status, str) and status in {"ABORT", "FAIL", "PASS", "PASS WITH EXPLICIT SKIPS"},
                    "invalid persisted shard status")
            try:
                proof = raw_shard(directory, expected, repo / ASSEMBLY, entry.get("process"))
                item.update(proof)
                if proof["status"] != status or any(entry.get(key) != proof[key]
                        for key in ("trx_sha256", "console_sha256")):
                    item["status"] = "ABORT"
                    item["abort"] = True
                    item["evidence_problem"] = "persisted status or hashes do not match independent raw evidence"
            except (ValueError, OSError, ET.ParseError) as error:
                item["evidence_problem"] = str(error)
            combined[number] = (expected, item)
    remaining = common_found.copy()
    items = []
    for number in sorted(combined):
        expected, item = combined[number]
        items.append(item)
        if item["status"] != "ABORT":
            remaining.subtract(expected)
    overall = {"mode": "merge", "schema": BATCH_SCHEMA, "environment_profile": ENVIRONMENT_PROFILE,
               "commit": commit, "assembly_sha256": assembly_sha256,
               "mvc_manifest_sha256": mvc_manifest_sha256, "mvc_binding": MVC_BINDING, "pwsh": pwsh_profile,
               "checkout": str(repo), "native_certification": "NOT RUN", "plan_id": common_plan,
               "plan_shards": len(groups), "discovered_rows": common_found.total(),
               "batch_ids": sorted(identifiers), "shards": items}
    complete = shard_summary(overall, +remaining, True, True, batch_abort)
    return overall, complete


def run(args):
    require(sys.platform == "linux", "this harness supports Linux only")
    # Existing evidence can be merged without starting any test process. Discovery itself
    # loads assemblies, so even the dry plan must pass this observation before tool execution.
    offline = None if args.merge_evidence else require_offline_observation()
    os.umask(0o077)
    repo = args.checkout.resolve(strict=True)
    pwsh_profile = requested_pwsh(args.pwsh, args.pwsh_sha256)
    require(re.fullmatch(r"[a-f0-9]{40}", args.commit) and re.fullmatch(r"[a-f0-9]{64}", args.assembly_sha256)
            and re.fullmatch(r"[a-f0-9]{64}", args.mvc_manifest_sha256),
            "expected exact full Git commit, test assembly SHA-256 and MVC test manifest SHA-256")
    require(1 <= args.rows_per_shard <= 1000 and 1 <= args.timeout <= 3600
            and 1 <= args.max_shards <= 256 and 1 <= args.wall_time <= 7200
            and 64 <= args.evidence_mib <= 512 and 1 <= args.start_shard <= 300, "invalid resource bounds")
    require(args.run or args.only_class is None, "class selection requires explicit --run")
    require(not args.only_class or args.start_shard == 1, "class-only mode cannot use a plan offset")
    require(not args.merge_evidence or not (args.run or args.only_class or args.dotnet or args.start_shard != 1),
            "merge mode does not execute .NET or select shards")
    if args.merge_evidence:
        try:
            repo_snapshot(repo, args.commit, args.assembly_sha256, args.mvc_manifest_sha256, pwsh_profile)
            summary, complete = merge_batches(args.merge_evidence, repo, args.commit, args.assembly_sha256,
                                              args.mvc_manifest_sha256, args.rows_per_shard, pwsh_profile)
            repo_snapshot(repo, args.commit, args.assembly_sha256, args.mvc_manifest_sha256, pwsh_profile)
        except (ValueError, OSError, ET.ParseError, subprocess.SubprocessError) as error:
            summary, complete = {"mode": "merge", "schema": BATCH_SCHEMA,
                                 "environment_profile": ENVIRONMENT_PROFILE, "commit": args.commit,
                                 "assembly_sha256": args.assembly_sha256, "mvc_manifest_sha256": args.mvc_manifest_sha256,
                                 "pwsh": pwsh_profile, "suite_result": "ABORT", "native_certification": "NOT RUN",
                                 "successful_suite_complete": False, "error": str(error)}, False
        work = Path(tempfile.mkdtemp(prefix="parux-managed-shards-merge-", dir="/tmp"))
        summary_path = work / "summary.json"
        summary_path.write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print(f"Evidence: {summary_path}", flush=True)
        return 0 if complete else 1
    require(args.dotnet is not None, "discovery/run requires an explicit .NET CLI")
    dotnet = args.dotnet.resolve(strict=True)
    require(dotnet.is_file() and os.access(dotnet, os.X_OK) and dotnet.name == "dotnet", "expected explicit .NET CLI")
    work = Path(tempfile.mkdtemp(prefix="parux-managed-shards-", dir="/tmp"))
    summary_path = work / "summary.json"
    print(f"Evidence: {summary_path}", flush=True)
    overall = {"mode": "run" if args.run else "dry plan", "commit": args.commit,
               "assembly_sha256": args.assembly_sha256, "mvc_manifest_sha256": args.mvc_manifest_sha256,
               "mvc_binding": MVC_BINDING, "pwsh": pwsh_profile, "native_certification": "NOT RUN",
               "suite_result": "ABORT", "discovery_complete": False, "all_discovered_rows_accounted": False,
               "successful_suite_complete": False, "schema": BATCH_SCHEMA,
               "environment_profile": ENVIRONMENT_PROFILE, "batch_id": uuid.uuid4().hex,
               "offline_preflight": offline, "checkout": str(repo), "start_shard": args.start_shard, "rows_per_shard": args.rows_per_shard,
               "selection": "class" if args.only_class else "plan", "shards": []}
    def save():
        summary_path.write_text(json.dumps(overall, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    save()
    try:
        repo_snapshot(repo, args.commit, args.assembly_sha256, args.mvc_manifest_sha256, pwsh_profile)
        list_phase = work / "discover"
        list_phase.mkdir(mode=0o700)
        common = [str(dotnet), "test", str(repo / PROJECT), "-c", "Release", "--no-build", "--no-restore"]
        require_offline_observation()
        result = process([*common, "--list-tests"], list_phase, harness_env(dotnet, list_phase, repo, pwsh_profile),
                         list_phase / "run.log", min(args.timeout, 120))
        overall["discovery_process"] = result
        require(result["exit"] == 0 and not result["abort"], "test discovery failed or aborted")
        discovery_bytes = bounded_artifact(list_phase / "run.log", MAX_LOG)
        found = discovery(discovery_bytes.decode("utf-8"))
        repo_snapshot(repo, args.commit, args.assembly_sha256, args.mvc_manifest_sha256, pwsh_profile)
        overall["discovery_sha256"] = hashlib.sha256(discovery_bytes).hexdigest()
        plan_id, shards, classes = build_plan(found, args.rows_per_shard, args.commit, args.assembly_sha256, args.mvc_manifest_sha256,
                                                      pwsh_profile)
        require(args.start_shard <= len(shards), "start shard is outside the discovered plan")
        if args.only_class:
            require(args.only_class in classes, "requested class does not exactly match discovered scope")
            planned = [[args.only_class]]
        else:
            planned = shards[args.start_shard - 1:]
        desired = []
        for group in planned:
            expected = sum((classes[klass] for klass in group), Counter())
            desired.append((group, expected, test_filter(expected)))
        overall.update(discovery_complete=True, plan_id=plan_id, plan_shards=len(shards),
                       discovered_rows=found.total(), discovered_classes=len(classes),
                       discovered_methods=len({display_method(name) for name in found}))
        (work / "inventory.json").write_text(json.dumps(found, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        overall["planned_rows"] = sum(counts.total() for _, counts, _ in desired)
        remaining = found.copy()
        if args.run:
            time_limit = time.monotonic() + args.wall_time
            evidence_bytes = (list_phase / "run.log").stat().st_size
            for index, (group, expected, expression) in enumerate(desired, args.start_shard):
                if index - args.start_shard >= args.max_shards or time.monotonic() >= time_limit or (
                        evidence_bytes + MAX_LOG + MAX_TRX > args.evidence_mib * 1024 * 1024):
                    overall["execution_capped"] = True
                    break
                repo_snapshot(repo, args.commit, args.assembly_sha256, args.mvc_manifest_sha256, pwsh_profile)
                phase = work / f"shard-{index:03d}"
                phase.mkdir(mode=0o700)
                item = {"number": index, "classes": group, "expected_rows": expected.total(),
                        "status": "ABORT"}
                overall["shards"].append(item)
                save()
                require_offline_observation()
                timing = process([*common, "--filter", expression, "--logger", "trx;LogFileName=result.trx",
                                  "--results-directory", str(phase)], phase, harness_env(dotnet, phase, repo, pwsh_profile),
                                 phase / "run.log", min(args.timeout, max(0.001, time_limit - time.monotonic())))
                evidence_bytes += (phase / "run.log").stat().st_size
                trx = phase / "result.trx"
                if trx.is_file() and not trx.is_symlink():
                    evidence_bytes += trx.stat().st_size
                item["process"] = timing
                if pwsh_profile is not None:
                    verify_pwsh(pwsh_profile)
                try:
                    proof = raw_shard(phase, expected, repo / ASSEMBLY, timing)
                    item.update(proof)
                    if item["status"] != "ABORT":
                        remaining.subtract(expected)
                        remaining = +remaining
                except (ValueError, OSError, ET.ParseError) as error:
                    item["evidence_problem"] = str(error)
                save()
            repo_snapshot(repo, args.commit, args.assembly_sha256, args.mvc_manifest_sha256, pwsh_profile)
        else:
            overall["shards"] = [{"number": n, "classes": group, "expected_rows": counts.total(), "status": "NOT RUN"}
                                  for n, (group, counts, _) in enumerate(desired, args.start_shard)]
        complete = shard_summary(overall, remaining, args.run, args.only_class is None and args.start_shard == 1)
        save()
        return 0 if complete or not args.run else 1
    except (ValueError, OSError, ET.ParseError, subprocess.SubprocessError) as error:
        overall["error"] = str(error)
        save()
        return 1


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--offline-preflight", action="store_true",
                        help="read Linux interface, route and loopback evidence only; never starts tools")
    parser.add_argument("--checkout", type=Path)
    parser.add_argument("--dotnet", type=Path)
    parser.add_argument("--commit")
    parser.add_argument("--assembly-sha256")
    parser.add_argument("--mvc-manifest-sha256")
    parser.add_argument("--pwsh", type=Path)
    parser.add_argument("--pwsh-sha256")
    parser.add_argument("--run", action="store_true")
    parser.add_argument("--start-shard", type=int, default=1)
    parser.add_argument("--merge-evidence", type=Path, action="append", default=[])
    parser.add_argument("--only-class")
    parser.add_argument("--rows-per-shard", type=int, default=120)
    parser.add_argument("--max-shards", type=int, default=256)
    parser.add_argument("--timeout", type=int, default=240)
    parser.add_argument("--wall-time", type=int, default=1800)
    parser.add_argument("--evidence-mib", type=int, default=384)
    args = parser.parse_args(argv)
    if args.offline_preflight:
        if argv != ["--offline-preflight"]:
            parser.error("--offline-preflight is standalone and takes no other arguments")
        result = offline_preflight()
        print(json.dumps(result, sort_keys=True))
        return 0 if result["status"] == OFFLINE_READY else 1
    for name in ("checkout", "commit", "assembly_sha256", "mvc_manifest_sha256"):
        if getattr(args, name) is None:
            parser.error("--" + name.replace("_", "-") + " is required outside --offline-preflight")
    try:
        return run(args)
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        print(f"ABORT: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
