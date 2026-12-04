import importlib.util
import hashlib
import json
import uuid
import os
import shutil
from pathlib import Path
import tempfile
import subprocess
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

spec = importlib.util.spec_from_file_location("parux_shards", Path(__file__).with_name("run.py"))
shards = importlib.util.module_from_spec(spec)
spec.loader.exec_module(shards)

A = "PaRuX.Server.Tests.A"
B = "PaRuX.Server.Tests.B"
M = A + ".Theory"
S = A + ".Native"
ASM = Path("/fixture/PaRuX.Server.Tests.dll")
PREFIX = f"Test run for {ASM} (.NETCoreApp,Version=v10.0)\n{shards.HEADER}\n"


def listing(*cases):
    return PREFIX + "".join("    " + case + "\n" for case in cases)


def trx(path, rows, summary="Completed", false_counts=False, omit_reason=False, bad_scope=False, assembly=ASM):
    ns = "{" + shards.NS["t"] + "}"
    root = ET.Element(ns + "TestRun")
    definitions = ET.SubElement(root, ns + "TestDefinitions")
    results = ET.SubElement(root, ns + "Results")
    for index, (display, status) in enumerate(rows):
        entry = ET.SubElement(definitions, ns + "UnitTest", name=display, id=f"row-{index}")
        cls, sep, method = shards.display_method(display).rpartition(".")
        ET.SubElement(entry, ns + "TestMethod", className=cls, name=method,
            codeBase="/Wrong.dll" if bad_scope else str(assembly), adapterTypeName="executor://xunit/VsTestRunner3/netcore/")
        row = ET.SubElement(results, ns + "UnitTestResult", testId=f"row-{index}", executionId=f"exec-{index}",
                            testName=display, outcome=status)
        if status == "NotExecuted" and not omit_reason:
            output = ET.SubElement(row, ns + "Output")
            ei = ET.SubElement(output, ns + "ErrorInfo")
            ET.SubElement(ei, ns + "Message").text = "Requires Windows shell-link COM."
    summary = ET.SubElement(root, ns + "ResultSummary", outcome=summary)
    states = shards.Counter(state for _, state in rows)
    counters = dict.fromkeys(("total", "executed", "passed", "failed", "error", "timeout", "aborted",
        "inconclusive", "passedButRunAborted", "notRunnable", "notExecuted", "disconnected", "warning",
        "completed", "inProgress", "pending"), "0")
    counters.update(total=str(len(rows) + false_counts), executed=str(states["Passed"] + states["Failed"]),
                    passed=str(states["Passed"]), failed=str(states["Failed"]))
    ET.SubElement(summary, ns + "Counters", counters)
    path.write_bytes(ET.tostring(root, encoding="utf-8"))


class ShardEvidence(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.file = Path(self.temp.name) / "result.trx"

    def test_planning_stable_by_whole_class_and_exact_filter_excludes_display_symbols(self):
        displays = [B + ".First", M + '(arg: "a|b")', M + '(arg: "a|b")', S]
        one = shards.discovery(listing(*displays))
        two = shards.discovery(listing(*reversed(displays)))
        self.assertEqual(one.total(), 4)
        plan, classes = shards.make_plan(one, 2)
        self.assertEqual(shards.make_plan(two, 2)[0], plan)
        self.assertEqual(plan, [[A], [B]])
        self.assertEqual(shards.test_filter(classes[A]), f"FullyQualifiedName={S}|FullyQualifiedName={M}")

    def test_actual_global_class_and_unicode_next_line_theory_display_shapes(self):
        globally_named = "CodingAgentActionJsonCharacterizationTests.Parser(row: 1)"
        next_line = M + '(row: "a\u0085b")'
        found = shards.discovery(listing(globally_named, next_line))
        self.assertEqual(found.total(), 2)
        self.assertEqual(shards.test_filter(found),
                         f"FullyQualifiedName=CodingAgentActionJsonCharacterizationTests.Parser|FullyQualifiedName={M}")

    def test_unknown_and_malformed_discovery_lines_are_rejected(self):
        for value in [PREFIX, "unexpected output", listing(M) + "fatal: testhost exited",
                      listing("Other.Namespace.Foreign.Method"), listing(M + " unrecognized custom label")]:
            with self.subTest(value=value), self.assertRaises(ValueError):
                shards.discovery(value)

    def test_requires_all_rows_and_explicit_native_skip_reason(self):
        expected = shards.discovery(listing(M, S))
        trx(self.file, [(M, "Passed"), (S, "NotExecuted")])
        result = shards.inspect_trx(self.file, expected, ASM)
        self.assertEqual(result["passed"], 1)
        self.assertEqual(result["explicit_skips"], [{"test": S, "reason": "Requires Windows shell-link COM."}])
        self.assertEqual(result["missing"], [])
        self.assertFalse(result["abort"])

    def test_rejects_silent_skip_and_forged_scope_or_counts(self):
        for kwargs in ({"omit_reason": True}, {"bad_scope": True}, {"false_counts": True}):
            with self.subTest(kwargs=kwargs), self.assertRaises(ValueError):
                trx(self.file, [(S, "NotExecuted")], **kwargs)
                shards.inspect_trx(self.file, shards.discovery(listing(S)), ASM)

    def test_partial_and_duplicate_observations_remain_visible(self):
        row = M + "(one: 1)"
        expected = shards.discovery(listing(row, row, S))
        trx(self.file, [(row, "Passed")], summary="Aborted")
        result = shards.inspect_trx(self.file, expected, ASM)
        self.assertTrue(result["abort"])
        self.assertCountEqual(result["missing"], [row, S])
        trx(self.file, [(row, "Passed"), (S, "Passed"), (B + ".Second", "Passed")])
        result = shards.inspect_trx(self.file, expected, ASM)
        self.assertEqual(result["missing"], [row])
        self.assertEqual(result["unexpected"], [B + ".Second"])

    def test_supplementary_case_display_never_aliases_literal_escape_spelling(self):
        scalar = M + '(reply: "4 😀")'
        escaped = M + r'(reply: "4 \ud83d\ude00")'
        expected = shards.discovery(listing(scalar, escaped))
        trx(self.file, [(escaped, "Passed"), (escaped, "Passed")])
        result = shards.inspect_trx(self.file, expected, ASM)
        self.assertEqual(result["missing"], [scalar])
        self.assertEqual(result["unexpected"], [escaped])

        trx(self.file, [(scalar, "Passed"), (escaped, "Passed")])
        result = shards.inspect_trx(self.file, expected, ASM)
        self.assertEqual(result["missing"], [])
        self.assertEqual(result["unexpected"], [])
        self.assertFalse(result["abort"])

    def test_test_result_display_cannot_disagree_with_its_definition_escape_spelling(self):
        scalar = M + '(reply: "4 😀")'
        escaped = M + r'(reply: "4 \ud83d\ude00")'
        trx(self.file, [(scalar, "Passed")])
        proof = ET.parse(self.file)
        row = proof.find("t:Results/t:UnitTestResult", shards.NS)
        self.assertIsNotNone(row)
        row.set("testName", escaped)
        proof.write(self.file, encoding="utf-8")
        with self.assertRaises(ValueError):
            shards.inspect_trx(self.file, shards.discovery(listing(scalar)), ASM)

    def test_failed_case_is_not_pass_and_skipped_counts_do_not_hide_it(self):
        trx(self.file, [(M, "Failed"), (S, "NotExecuted")], summary="Failed")
        result = shards.inspect_trx(self.file, shards.discovery(listing(S, M)), ASM)
        self.assertEqual(result["failed"], 1)
        self.assertEqual(result["passed"], 0)

    def test_isolation_uses_allowlisted_environment_only(self):
        os.environ["PARUX_LIVE_OPT_IN_SENTINEL"] = "reject"
        os.environ["OPENAI_API_KEY"] = "inert-synthetic-value"
        os.environ["ASPNETCORE_TEST_CONTENTROOT_PARUX_SERVER"] = "/untrusted-ambient-root"
        self.addCleanup(os.environ.pop, "PARUX_LIVE_OPT_IN_SENTINEL", None)
        self.addCleanup(os.environ.pop, "OPENAI_API_KEY", None)
        self.addCleanup(os.environ.pop, "ASPNETCORE_TEST_CONTENTROOT_PARUX_SERVER", None)
        root = Path(self.temp.name)
        env = shards.harness_env(Path("/software/dotnet"), root, Path("/expected-checkout"))
        self.assertFalse(any(key in env for key in ("PARUX_LIVE_OPT_IN_SENTINEL", "OPENAI_API_KEY")))
        for name, project in shards.MVC_PROJECTS.items():
            setting = "ASPNETCORE_TEST_CONTENTROOT_" + name.upper().replace(".", "_")
            self.assertEqual(env[setting], str(Path("/expected-checkout") / project.parent))
        home = Path(env["HOME"])
        self.assertEqual(home, root / "profiles" / "current-user")
        self.assertEqual(home.parent.stat().st_mode & 0o777, 0o700)
        self.assertEqual(home.stat().st_mode & 0o777, 0o700)
        for key in ("XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_CONFIG_HOME", "XDG_STATE_HOME",
                    "DOTNET_CLI_HOME", "TMPDIR", "PARUX_DATA_ROOT"):
            with self.subTest(key=key):
                location = Path(env[key]).resolve(strict=True)
                self.assertEqual(location.parent, root.resolve())
                self.assertFalse(location.is_relative_to(home.parent.resolve()))
                self.assertEqual(location.stat().st_mode & 0o777, 0o700)

    def test_harness_declares_all_tool_update_and_telemetry_opt_outs(self):
        with patch.dict(os.environ, {
            "POWERSHELL_TELEMETRY_OPTOUT": "0",
            "POWERSHELL_UPDATECHECK": "Default",
            "VSTEST_TELEMETRY_OPTEDIN": "1",
            "DOTNET_CLI_TELEMETRY_OPTOUT": "0",
        }):
            environment = shards.harness_env(Path("/software/dotnet"), Path(self.temp.name), Path("/checkout"))
        self.assertEqual({
            "POWERSHELL_TELEMETRY_OPTOUT": "1",
            "POWERSHELL_UPDATECHECK": "Off",
            "VSTEST_TELEMETRY_OPTEDIN": "0",
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        }, {key: environment.get(key) for key in (
            "POWERSHELL_TELEMETRY_OPTOUT", "POWERSHELL_UPDATECHECK",
            "VSTEST_TELEMETRY_OPTEDIN", "DOTNET_CLI_TELEMETRY_OPTOUT")})

    def make_mvc_checkout(self):
        repo = Path(self.temp.name) / "mvc"
        repo.mkdir()
        subprocess.run(["git", "init", "--quiet", str(repo)], check=True)
        mapping = {}
        for name, project in shards.MVC_PROJECTS.items():
            location = repo / project
            location.parent.mkdir(parents=True)
            location.write_text("<Project />")
            mapping[f"{name}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"] = str(location.parent)
        subprocess.run(["git", "-C", str(repo), "add", "--", "src"], check=True)
        (repo / shards.MVC_MANIFEST).parent.mkdir(parents=True)
        return repo, mapping

    def write_manifest(self, repo, value):
        data = value if isinstance(value, bytes) else json.dumps(value).encode()
        (repo / shards.MVC_MANIFEST).write_bytes(data)
        return hashlib.sha256(data).hexdigest()

    def test_mvc_manifest_validates_exact_tracked_canonical_roots_and_supplied_bytes(self):
        repo, mapping = self.make_mvc_checkout()
        digest = self.write_manifest(repo, mapping)
        self.assertEqual(shards.validate_mvc_manifest(repo, digest), digest)
        with self.assertRaisesRegex(ValueError, "SHA-256 differs"):
            shards.validate_mvc_manifest(repo, "0" * 64)
        subprocess.run(["git", "-C", str(repo), "rm", "--cached", "src/PaRuX.Server/PaRuX.Server.csproj"],
                       check=True, capture_output=True)
        with self.assertRaises(subprocess.CalledProcessError):
            shards.validate_mvc_manifest(repo, digest)

    def test_mvc_manifest_rejects_external_relative_or_nonliteral_paths_even_with_matching_hash(self):
        repo, mapping = self.make_mvc_checkout()
        key = next(iter(mapping))
        for foreign in ("/different/source/src/PaRuX.Server", "src/PaRuX.Server",
                        mapping[key] + "/", mapping[key].replace("/src/", "/src/../src/")):
            with self.subTest(foreign=foreign), self.assertRaisesRegex(ValueError, "does not equal"):
                shards.validate_mvc_manifest(repo, self.write_manifest(repo, {**mapping, key: foreign}))

    def test_mvc_manifest_rejects_duplicate_keys_names_missing_mappings_and_alias_versions(self):
        repo, mapping = self.make_mvc_checkout()
        keys = tuple(mapping)
        duplicate_key = json.dumps(mapping)[:-1] + ", " + json.dumps(keys[0]) + ": " + json.dumps(mapping[keys[0]]) + "}"
        duplicate_name = dict(mapping)
        del duplicate_name[keys[-1]]
        duplicate_name[keys[0].replace("Version=1", "Version=2")] = mapping[keys[0]]
        noncanonical_version = {k.replace("Version=1", "Version=00001"): v for k, v in mapping.items()}
        for wrong in (duplicate_key.encode(), duplicate_name, noncanonical_version, {keys[0]: mapping[keys[0]]}, []):
            with self.subTest(wrong=wrong), self.assertRaises(ValueError):
                shards.validate_mvc_manifest(repo, self.write_manifest(repo, wrong))

    def test_mvc_manifest_rejects_linked_manifest_or_source_even_for_literal_mapping(self):
        repo, mapping = self.make_mvc_checkout()
        manifest = repo / shards.MVC_MANIFEST
        digest = self.write_manifest(repo, mapping)
        linked_target = manifest.with_name("moved.json")
        manifest.rename(linked_target)
        manifest.symlink_to(linked_target.name)
        with self.assertRaisesRegex(ValueError, "manifest must be canonical"):
            shards.validate_mvc_manifest(repo, digest)
        manifest.unlink()
        linked_target.rename(manifest)

        expected_root = (repo / shards.MVC_PROJECTS["PaRuX.Server"]).parent
        copied_root = expected_root.with_name("Alias")
        expected_root.rename(copied_root)
        expected_root.symlink_to(copied_root.name, target_is_directory=True)
        with self.assertRaisesRegex(ValueError, "project is not canonical"):
            shards.validate_mvc_manifest(repo, digest)

    def test_mvc_manifest_hash_changes_the_id_of_the_same_discovery_plan(self):
        scope = shards.discovery(listing(M, S))
        a, _, _ = shards.build_plan(scope, 120, "a" * 40, "b" * 64, "c" * 64)
        b, _, _ = shards.build_plan(scope, 120, "a" * 40, "b" * 64, "d" * 64)
        self.assertNotEqual(a, b)

    def make_pwsh(self, name="explicit"):
        root = Path(self.temp.name) / name
        root.mkdir()
        tool = root / "pwsh"
        body = b"#!/bin/sh\nprintf 'synthetic local shell'\n"
        tool.write_bytes(body)
        tool.chmod(0o700)
        return tool, hashlib.sha256(body).hexdigest()

    def test_pwsh_requires_both_arguments_canonical_executable_and_exact_current_bytes(self):
        tool, digest = self.make_pwsh()
        self.assertIsNone(shards.requested_pwsh(None, None))
        for path, checksum in [(tool, None), (None, digest), (Path("relative/pwsh"), digest),
                               (tool, "not-a-hash"), (tool.with_name("other"), digest)]:
            with self.subTest(path=path, checksum=checksum), self.assertRaises(ValueError):
                shards.requested_pwsh(path, checksum)
        profile = shards.requested_pwsh(tool, digest)
        self.assertEqual(shards.verify_pwsh(profile), tool)
        tool.chmod(0o600)
        with self.assertRaisesRegex(ValueError, "must be canonical"):
            shards.verify_pwsh(profile)
        tool.chmod(0o700)
        tool.write_bytes(b"edited")
        with self.assertRaisesRegex(ValueError, "SHA-256 differs"):
            shards.verify_pwsh(profile)

    def test_pwsh_link_input_is_rejected_and_dispatch_exposes_only_the_verified_tool(self):
        tool, digest = self.make_pwsh()
        (tool.parent / "unrelated-executable").write_text("not an approved tool")
        outside = Path(self.temp.name) / "alias"
        outside.mkdir()
        linked = outside / "pwsh"
        linked.symlink_to(tool)
        with self.assertRaisesRegex(ValueError, "must be canonical"):
            shards.verify_pwsh(shards.requested_pwsh(linked, digest))
        phase = Path(self.temp.name) / "phase"
        phase.mkdir()
        env = shards.harness_env(Path("/known/dotnet"), phase, Path("/checkout"), shards.requested_pwsh(tool, digest))
        dispatch = phase / "explicit-tools" / "pwsh"
        self.assertEqual(Path(shutil.which("pwsh", path=env["PATH"])), dispatch)
        self.assertEqual(dispatch.resolve(), tool)
        self.assertEqual(set(dispatch.parent.iterdir()), {dispatch})
        self.assertNotIn(str(tool.parent), env["PATH"].split(":"))
        self.assertNotIn(str(outside), env["PATH"].split(":"))

    def test_separated_home_profile_and_powershell_pin_change_plan_identity(self):
        scope = shards.discovery(listing(M, S, B + ".Second"))
        standard, groups, _ = shards.build_plan(scope, 1, "a" * 40, "b" * 64, "c" * 64)
        legacy_descriptor = ["parux-linux-shards-v3", "a" * 40, "b" * 64, "c" * 64, 1, groups, sorted(scope.items())]
        legacy_digest = hashlib.sha256(json.dumps(legacy_descriptor, ensure_ascii=True,
                                                  separators=(",", ":")).encode()).hexdigest()
        self.assertNotEqual(standard, legacy_digest)
        tool, digest = self.make_pwsh()
        first, _, _ = shards.build_plan(scope, 1, "a" * 40, "b" * 64, "c" * 64, shards.requested_pwsh(tool, digest))
        other, _ = self.make_pwsh("second")
        second, _, _ = shards.build_plan(scope, 1, "a" * 40, "b" * 64, "c" * 64, shards.requested_pwsh(other, digest))
        edited, _, _ = shards.build_plan(scope, 1, "a" * 40, "b" * 64, "c" * 64, shards.requested_pwsh(tool, "f" * 64))
        self.assertEqual(len({standard, first, second, edited}), 4)

    def make_batch(self, number, rows, reported=None, terminal=True, commit="a" * 40, digest="b" * 64,
                   mvc_digest="e" * 64, pwsh_profile=None,
                   displays=(M, S, B + ".Second")):
        root = Path(self.temp.name)
        repo = root / "synthetic-repo"
        assembly = repo / shards.ASSEMBLY
        batch = root / uuid.uuid4().hex
        batch.mkdir()
        listing_text = listing(*displays).replace(str(ASM), str(assembly))
        disc = batch / "discover"
        disc.mkdir()
        (disc / "run.log").write_text(listing_text)
        counts = shards.discovery(listing_text)
        plan_id, groups, _ = shards.build_plan(counts, 1, commit, digest, mvc_digest, pwsh_profile)
        phase = batch / f"shard-{number:03d}"
        phase.mkdir()
        states = shards.Counter(state for _, state in rows)
        failed, passed, skipped = (states[x] for x in ("Failed", "Passed", "NotExecuted"))
        status = "FAIL" if failed else "PASS WITH EXPLICIT SKIPS" if skipped else "PASS"
        if terminal:
            line = "Failed!" if failed else "Passed!"
            (phase / "run.log").write_text(
                f"{line} - Failed: {failed}, Passed: {passed}, Skipped: {skipped}, "
                f"Total: {len(rows)}, Duration: 1 ms - PaRuX.Server.Tests.dll (net10.0)\n")
        else:
            (phase / "run.log").write_text("Test host process stopped.")
        trx(phase / "result.trx", rows, summary="Failed" if failed else "Completed", assembly=assembly)
        expected_rows = sum(n for display, n in counts.items()
                            if shards.display_method(display).rsplit(".", 1)[0] in groups[number - 1])
        summary = {"schema": shards.BATCH_SCHEMA, "environment_profile": shards.ENVIRONMENT_PROFILE, "checkout": str(repo), "commit": commit,
                   "assembly_sha256": digest, "rows_per_shard": 1,
                   "mvc_manifest_sha256": mvc_digest, "mvc_binding": shards.MVC_BINDING,
                   "selection": "plan", "mode": "run", "discovery_complete": True,
                   "discovery_process": {"exit": 0, "abort": None}, "batch_id": batch.name,
                   "discovery_sha256": hashlib.sha256(listing_text.encode()).hexdigest(),
                   "plan_id": plan_id, "plan_shards": len(groups), "discovered_rows": counts.total(),
                   "start_shard": number, "shards": [{"number": number, "classes": groups[number - 1],
                       "expected_rows": expected_rows, "status": reported or status,
                       "console_sha256": hashlib.sha256((phase / "run.log").read_bytes()).hexdigest(),
                       "trx_sha256": hashlib.sha256((phase / "result.trx").read_bytes()).hexdigest(),
                       "process": {"exit": int(bool(failed)), "abort": None}}]}
        if pwsh_profile is not None:
            summary["pwsh"] = pwsh_profile
        (batch / "summary.json").write_text(json.dumps(summary))
        return batch, repo

    def merge(self, roots, repo, pwsh_profile=None):
        return shards.merge_batches(roots, repo, "a" * 40, "b" * 64, "e" * 64, 1, pwsh_profile)

    def test_same_pinned_profile_merges_but_never_mixes_with_legacy_no_override(self):
        tool, sha = self.make_pwsh()
        pinned = shards.requested_pwsh(tool, sha)
        first, repo = self.make_batch(1, [(M, "Passed"), (S, "Passed")], pwsh_profile=pinned)
        second, _ = self.make_batch(2, [(B + ".Second", "Passed")], pwsh_profile=pinned)
        legacy, _ = self.make_batch(2, [(B + ".Second", "Passed")])
        other, _ = self.make_batch(2, [(B + ".Second", "Passed")],
                                   pwsh_profile=shards.requested_pwsh(tool, "f" * 64))
        report, complete = self.merge([first, second], repo, pinned)
        self.assertTrue(complete)
        self.assertEqual(report["pwsh"], pinned)
        for paths, profile in [([first, legacy], pinned), ([first, second], None), ([first, other], pinned)]:
            with self.subTest(paths=paths, profile=profile), self.assertRaisesRegex(ValueError, "nonmergeable"):
                self.merge(paths, repo, profile)


    def test_nonoverlapping_offsets_merge_in_any_order_but_missing_shards_do_not_pass(self):
        one, repo = self.make_batch(1, [(M, "Passed"), (S, "Passed")])
        two, _ = self.make_batch(2, [(B + ".Second", "Passed")])
        partial, clean = self.merge([two], repo)
        self.assertFalse(clean)
        self.assertEqual(partial["suite_result"], "INCOMPLETE")
        self.assertEqual(partial["missing_discovered_rows"], [S, M])
        combined, clean = self.merge([two, one], repo)
        self.assertTrue(clean)
        self.assertEqual(combined["suite_result"], "PASS")
        self.assertEqual([item["number"] for item in combined["shards"]], [1, 2])
        self.assertEqual(combined["missing_discovered_rows"], [])

    def test_full_accounting_with_explicit_native_skip_is_not_successful_suite_completion(self):
        one, repo = self.make_batch(1, [(M, "Passed"), (S, "NotExecuted")])
        two, _ = self.make_batch(2, [(B + ".Second", "Passed")])
        combined, clean = self.merge([one, two], repo)
        self.assertFalse(clean)
        self.assertTrue(combined["all_discovered_rows_accounted"])
        self.assertEqual(combined["suite_result"], "INCOMPLETE")
        self.assertEqual(combined["native_certification"], "NOT RUN")
        self.assertEqual(combined["shards"][0]["explicit_skips"][0]["test"], S)

    def test_genuine_failure_remains_fail_and_a_missing_terminal_tag_is_abort(self):
        one, repo = self.make_batch(1, [(M, "Passed"), (S, "Failed")])
        two, _ = self.make_batch(2, [(B + ".Second", "Passed")])
        combined, clean = self.merge([one, two], repo)
        self.assertFalse(clean)
        self.assertEqual(combined["suite_result"], "FAIL")
        unchecked, _ = self.make_batch(1, [(M, "Passed"), (S, "Passed")], terminal=False)
        combined, clean = self.merge([unchecked, two], repo)
        self.assertFalse(clean)
        self.assertEqual(combined["suite_result"], "ABORT")
        self.assertEqual(combined["missing_discovered_rows"], [S, M])

    def test_refuses_overlap_different_commit_digest_and_raw_discovery_plan(self):
        one, repo = self.make_batch(1, [(M, "Passed"), (S, "Passed")])
        second = [(B + ".Second", "Passed")]
        for bad in (one, self.make_batch(1, [(M, "Passed"), (S, "Passed")])[0],
                    self.make_batch(2, second, commit="c" * 40)[0],
                    self.make_batch(2, second, digest="d" * 64)[0],
                    self.make_batch(2, second, mvc_digest="f" * 64)[0],
                    self.make_batch(2, second, displays=(M + "(x: 2)", S, B + ".Second"))[0]):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                self.merge([one, bad], repo)

    def test_previous_schema_and_missing_or_mismatched_profile_cannot_be_merged(self):
        batch, repo = self.make_batch(1, [(M, "Passed"), (S, "Passed")])
        index = batch / "summary.json"
        summary = json.loads(index.read_text())
        for changes in (
            {"schema": "parux-linux-shards-v2"},
            {"schema": "parux-linux-shards-v3"},
            {"environment_profile": "sibling-home-and-temp"},
            {"environment_profile": None},
        ):
            with self.subTest(changes=changes), self.assertRaisesRegex(ValueError, "mixed or nonmergeable batch identity"):
                index.write_text(json.dumps({**summary, **changes}))
                self.merge([batch], repo)

    def test_summary_pass_cannot_replace_real_raw_results_or_contradict_them(self):
        one, repo = self.make_batch(1, [(M, "Passed"), (S, "Passed")])
        (one / "shard-001" / "result.trx").unlink()
        result, clean = self.merge([one], repo)
        self.assertEqual(result["suite_result"], "ABORT")
        self.assertFalse(clean)

        two, _ = self.make_batch(2, [(B + ".Second", "Failed")], reported="PASS")
        result, clean = self.merge([two], repo)
        self.assertEqual(result["suite_result"], "ABORT")
        self.assertFalse(clean)

        clean_batch, _ = self.make_batch(2, [(B + ".Second", "Passed")])
        log = clean_batch / "shard-002" / "run.log"
        log.write_text(log.read_text() + "extra changed logs\n")
        result, clean = self.merge([clean_batch], repo)
        self.assertEqual(result["suite_result"], "ABORT")
        self.assertFalse(clean)

    def test_process_receives_and_records_natural_exit_and_stdout(self):
        root = Path(self.temp.name)
        result = shards.process(["/usr/bin/printf", "inert output"], root, {}, root / "exit.log", 1)
        self.assertEqual(result, {"exit": 0, "abort": None})
        self.assertEqual((root / "exit.log").read_text(), "inert output")

    def test_timeout_marks_process_aborted_and_keeps_log(self):
        root = Path(self.temp.name)
        result = shards.process(["/usr/bin/sleep", "1"], root, {}, root / "sleep.log", 0.02)
        self.assertEqual(result, {"exit": None, "abort": "time bound exceeded"})
        self.assertTrue((root / "sleep.log").is_file())


class OfflinePreflightTests(unittest.TestCase):
    # Pure local-kernel snapshots; no subprocess, socket, or live procfs fixture needed.
    DEVICE_HEAD = (b"Inter-| Receive | Transmit\n"
                   b" face |bytes packets errs drop fifo frame compressed multicast|bytes packets errs drop fifo colls carrier compressed\n")
    ZERO = b"00000000000000000000000000000000"
    V4_HEAD = b"Iface Destination Gateway Flags RefCnt Use Metric Mask MTU Window IRTT\n"

    def snapshot(self):
        return {
            "devices": self.DEVICE_HEAD + b" lo:" + b" 0" * 16 + b"\n",
            "ipv4": self.V4_HEAD,
            "ipv6": self.ZERO + b" 00 " + self.ZERO + b" 00 " + self.ZERO +
                    b" ffffffff 00000001 00000000 00200200 lo\n" +
                    self.ZERO[:-1] + b"1 80 " + self.ZERO + b" 00 " + self.ZERO +
                    b" 00000000 00000002 00000000 80200001 lo\n",
            "fib": b"Main:\n  +-- 127.0.0.0/8 2 0 2\n     |-- 127.0.0.1\n        /32 host LOCAL\n"
                   b"Local:\n  +-- 127.0.0.0/8 2 0 2\n     |-- 127.0.0.1\n        /32 host LOCAL\n",
            "loopback_flags": b"0x9\n",
        }

    def observe(self, snapshots, platform="linux"):
        def read(path):
            label = next(key for key, candidate in shards.OFFLINE_PROC.items() if candidate == path)
            if label not in snapshots:
                raise PermissionError("fixture unreadable")
            return snapshots[label]
        return shards.offline_preflight(read, platform)

    def test_explicitly_up_loopback_only_and_rejected_ipv6_placeholder_is_an_observation(self):
        self.assertEqual(shards.OFFLINE_READY, self.observe(self.snapshot())["status"])

    def test_any_other_interface_blocks_even_without_routes_or_traffic(self):
        snapshot = self.snapshot()
        snapshot["devices"] += b" eth0:" + b" 0" * 16 + b"\n"
        self.assertEqual("BLOCKED", self.observe(snapshot)["status"])

    def test_ipv4_default_or_other_route_and_active_ipv6_default_are_blocked(self):
        clean = self.snapshot()
        examples = (
            ("ipv4", clean["ipv4"] + b"lo 00000000 00000000 0001 0 0 0 00000000 0 0 0\n"),
            ("ipv4", clean["ipv4"] + b"lo 0000000A 00000000 0001 0 0 0 000000FF 0 0 0\n"),
            ("ipv4", clean["ipv4"] + b"eth0 0000007F 00000000 0001 0 0 0 000000FF 0 0 0\n"),
            ("ipv6", clean["ipv6"].replace(b"00200200 lo", b"00000001 lo")),
            ("ipv6", clean["ipv6"].replace(b"80200001 lo", b"80200001 tun0")),
            ("fib", clean["fib"].replace(b"127.0.0.0/8", b"0.0.0.0/0")),
        )
        for field, hostile in examples:
            with self.subTest(field=field):
                self.assertEqual("BLOCKED", self.observe({**clean, field: hostile})["status"])

    def test_missing_down_unreadable_or_unrecognized_observations_fail_closed(self):
        clean = self.snapshot()
        for field in clean:
            with self.subTest(field=field):
                self.assertEqual("BLOCKED", self.observe({k: v for k, v in clean.items() if k != field})["status"])
        for sample in (b"0x8\n", b"0x1\n", b"not flags", b"0x9\n" + b" " * shards.MAX_OFFLINE_OBSERVATION):
            self.assertEqual("BLOCKED", self.observe({**clean, "loopback_flags": sample})["status"])
        for fib in (clean["fib"].replace(b"127.0.0.1", b"127.0.0.2"), b"Kernel changed shape\n"):
            self.assertEqual("BLOCKED", self.observe({**clean, "fib": fib})["status"])
        self.assertEqual("BLOCKED", self.observe(clean, "win32")["status"])

    def test_standalone_preflight_dispatch_never_enters_discovery_or_merge(self):
        for status, exit_code in ((shards.OFFLINE_READY, 0), ("BLOCKED", 1)):
            with self.subTest(status=status), patch.object(shards, "offline_preflight",
                    return_value={"status": status, "reason": "synthetic"}), \
                    patch.object(shards, "run", side_effect=AssertionError("must not dispatch")), \
                    patch("builtins.print") as output:
                self.assertEqual(exit_code, shards.main(["--offline-preflight"]))
                self.assertEqual(status, json.loads(output.call_args.args[0])["status"])
        with patch.object(shards, "offline_preflight", side_effect=AssertionError("must reject mixed mode")), \
                patch.object(shards, "run", side_effect=AssertionError("must not dispatch")), \
                patch("sys.stderr"), self.assertRaises(SystemExit) as result:
            shards.main(["--offline-preflight", "--run"])
        self.assertEqual(2, result.exception.code)


if __name__ == "__main__":
    unittest.main()
