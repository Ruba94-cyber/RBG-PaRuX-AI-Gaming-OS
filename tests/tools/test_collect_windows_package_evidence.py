import hashlib
import json
import os
import runpy
from unittest.mock import patch
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/collect-windows-package-evidence.py"
COMMIT = "ac" * 20


class WindowsPackageEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.previous = {"sha256": hashlib.sha256(b"old").hexdigest(), "sizeBytes": 3}
        self.current = self.artifact("windows-msi", "candidate.msi", b"inert MSI")
        self.corporate = self.artifact("corporate-portable", "candidate.zip", b"inert Corporate ZIP")
        self.emit("candidate.json", {"schemaVersion": 1, "sourceCommit": COMMIT, "artifacts": {
            "windows-msi": {"path": "candidate.msi", "receipt": "windows-msi.json"},
            "corporate-portable": {"path": "candidate.zip", "receipt": "corporate-portable.json"},
        }})
        common = dict(evidenceVersion=5, startedUtc="2020-01-01T10:00:00Z", completedUtc="2020-01-01T10:30:00Z", rebootCheck="PASS", currentInput=self.current, status="PASS", uninstall="PASS",
                      statePreservation="PASS", inputRecheck="PASS", privateDiagnostic="must-not-echo")
        self.clean = common | dict(runId="20200101T100000Z-" + "1" * 32, scope="clean-install-and-uninstall", previousInput=None, upgradePair=None,
                                   cleanInstall="PASS", previousInstall="NOT RUN", upgrade="NOT RUN",
                                   downgradeGuard="NOT RUN")
        self.upgrade = common | dict(runId="20200101T100000Z-" + "2" * 32, scope="upgrade-downgrade-and-uninstall", previousInput=self.previous,
                                     upgradePair={"currentProductVersion": "4.10.1", "previousProductVersion": "4.10.0",
                                                  "upgradeCode": "{f69dacac-90ba-435d-9990-872ace68b543}"},
                                     cleanInstall="NOT RUN", previousInstall="PASS", upgrade="PASS",
                                     downgradeGuard="PASS")
        self.offline = dict(schemaVersion=1, runId="20200101T120000Z-" + "f" * 32, status="PASS",
                            scope="synthetic-corpus offline package; clean-machine certification is separate",
                            package={"sha256": self.corporate["sha256"], "manifestSourceCommit": COMMIT,
                                     "bindingStatus": "PASS", "exactArtifactVerified": True, "memberHashesVerified": True},
                            acceptanceFailureCount=0, host={"machineName": "must-not-echo"}, stages={
                                "portable_stage_killrecovery": "PASS", "portable_stage_unicode": "PASS",
                                "portable_stage_readonly": "PASS", "portable_stage_lowmemory": "PASS",
                            })
        self.clean["repairBeforeFile"] = {"sha256": "c" * 64, "sizeBytes": 12}
        self.upgrade["repairBeforeFile"] = dict(self.clean["repairBeforeFile"])
        self.emit("clean.json", self.clean)
        self.emit("upgrade.json", self.upgrade)
        self.emit("corp.json", self.offline)

    def emit(self, name, content):
        (self.root / name).write_text(json.dumps(content), encoding="utf-8-sig")

    def artifact(self, kind, name, data):
        (self.root / name).write_bytes(data)
        measured = {"sizeBytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
        self.emit(kind + ".json", measured | dict(schemaVersion=1, kind=kind, fileName=name, sourceCommit=COMMIT))
        return measured

    def run_collector(self, names=True, baseline=True, **changes):
        arguments = [sys.executable, str(SCRIPT), str(self.root / "candidate.json")]
        if names:
            for flag, default in (("msi-clean", "clean.json"), ("msi-upgrade", "upgrade.json"), ("corporate", "corp.json")):
                arguments.extend(["--" + flag, changes.get(flag, default)])
        else:
            for flag in ("msi-clean", "msi-upgrade", "corporate"):
                if flag in changes:
                    arguments.extend(["--" + flag, changes[flag]])
        for lane in changes.get("require_lanes", ()):
            arguments.extend(["--require-lane", lane])
        if "historical" in changes:
            arguments.extend(["--msi-baseline", changes["historical"]])
        if baseline:
            arguments.extend(["--previous-msi-sha256", self.previous["sha256"],
                              "--previous-msi-size-bytes", str(self.previous["sizeBytes"])])
        if "prerequisites" in changes:
            arguments.extend(["--corporate-prerequisites", changes["prerequisites"]])
        if "wrapper" in changes:
            arguments.extend(["--corporate-lane-receipt", changes["wrapper"]])
        if "cutoff" in changes:
            arguments.extend(["--corporate-not-before-utc", changes["cutoff"]])
        if "msi_cutoff" in changes:
            arguments.extend(["--msi-not-before-utc", changes["msi_cutoff"]])
        if "repair" in changes:
            arguments.extend(["--msi-repair-report", changes["repair"]])
        if "repair_lane" in changes:
            arguments.extend(["--msi-repair-lane", changes["repair_lane"]])
        if "product_version" in changes:
            arguments.extend(["--candidate-msi-product-version", changes["product_version"]])
        if "expected_source_commit" in changes:
            arguments.extend(["--expected-source-commit", changes["expected_source_commit"]])
        if changes.get("rehash_candidate_artifacts"):
            arguments.append("--rehash-candidate-artifacts")
        result = subprocess.run(arguments, capture_output=True, check=False, text=True, timeout=10)
        self.assertNotIn(str(self.root), result.stdout)
        self.assertNotIn("must-not-echo", result.stdout)
        self.assertEqual("", result.stderr)
        return result.returncode, json.loads(result.stdout)

    def test_actual_inventory_two_windows_artifacts_and_three_reports_match_without_certifying_release(self):
        code, report = self.run_collector(cutoff="2019-12-31T00:00:00Z")
        self.assertEqual(0, code)
        self.assertEqual("REPORTS MATCHED", report["collectionStatus"])
        self.assertEqual({"PASS"}, {result["status"] for result in report["lanes"].values()})
        self.assertEqual("DECLARED; NO CUTOFF REQUESTED", report["lanes"]["msiClean"]["timestampEvidence"])
        self.assertEqual("NOT VERIFIED", report["outsideScope"]["cleanOfflineCorporateHost"])
        self.assertEqual("NOT EVALUATED", report["outsideScope"]["releaseReadiness"])

    def test_reviewed_source_commit_is_reported_with_pass_without_certifying_release(self):
        code, report = self.run_collector(expected_source_commit=COMMIT)
        self.assertEqual(0, code)
        self.assertEqual(COMMIT, report["expectedSourceCommit"])
        self.assertEqual(COMMIT, report["sourceCommit"])
        self.assertEqual("NOT EVALUATED", report["outsideScope"]["releaseReadiness"])

    def prepare_windows_plan(self, msi="candidate.msi", corporate="candidate.zip", commit=COMMIT, root=None):
        script = SCRIPT.with_name("prepare-windows-candidate-plan.py")
        return subprocess.run([sys.executable, str(script), "--root", str(root or self.root),
                               "--expected-source-commit", commit, "--msi", msi, "--corporate", corporate],
                              capture_output=True, check=False, text=True, timeout=10)

    def use_adjacent_producer_receipts(self):
        for kind, name in (("windows-msi", "candidate.msi"), ("corporate-portable", "candidate.zip")):
            (self.root / (kind + ".json")).rename(self.root / (name + ".pre-signing-receipt.json"))

    def test_prepared_windows_draft_flows_unchanged_into_actual_inventory_and_scoped_collector(self):
        self.use_adjacent_producer_receipts()
        before = {path.name: path.read_bytes() for path in self.root.iterdir()}
        draft = self.prepare_windows_plan()
        self.assertEqual(0, draft.returncode, draft.stderr)
        self.assertEqual("", draft.stderr)
        self.assertEqual(before, {path.name: path.read_bytes() for path in self.root.iterdir()})
        self.assertEqual({"schemaVersion": 1, "sourceCommit": COMMIT, "artifacts": {
            "windows-msi": {"path": "candidate.msi", "receipt": "candidate.msi.pre-signing-receipt.json"},
            "corporate-portable": {"path": "candidate.zip", "receipt": "candidate.zip.pre-signing-receipt.json"},
        }}, json.loads(draft.stdout))
        (self.root / "candidate.json").write_text(draft.stdout, encoding="utf-8")

        inventory = subprocess.run([sys.executable, str(SCRIPT.with_name("inventory-pre-signing-candidate.py")),
                                    str(self.root / "candidate.json"), "--expected-source-commit", COMMIT],
                                   capture_output=True, check=False, text=True, timeout=10)
        # Android was intentionally not prepared by this Windows-only mapping.
        self.assertEqual(1, inventory.returncode)
        rows = {entry["distribution"]: entry for entry in json.loads(inventory.stdout)["artifacts"]}
        self.assertEqual(self.current["sha256"], rows["windows-msi"]["sha256"])
        self.assertEqual(self.corporate["sha256"], rows["corporate-portable"]["sha256"])
        self.assertIsNone(rows["android-apk"].get("sha256"))

        status, report = self.run_collector(names=False, baseline=False, require_lanes=["msi-clean"],
                                            expected_source_commit=COMMIT, **{"msi-clean": "clean.json"})
        self.assertEqual(0, status)
        self.assertEqual("REQUESTED REPORTS MATCHED", report["requestedExitScope"]["status"])
        self.assertEqual("NOT EVALUATED", report["outsideScope"]["releaseReadiness"])

        # Prove the plan did not bless an artifact without measuring its bytes.
        (self.root / "candidate.msi").write_bytes(b"other MSI")
        self.assertEqual(0, self.prepare_windows_plan().returncode)
        status, report = self.run_collector(names=False, baseline=False, require_lanes=["msi-clean"],
                                            expected_source_commit=COMMIT, **{"msi-clean": "clean.json"})
        self.assertEqual(1, status)
        self.assertEqual("BLOCKED", report["lanes"]["msiClean"]["status"])

    def test_windows_draft_refuses_missing_path_redirected_stale_swapped_or_wrong_receipts(self):
        self.use_adjacent_producer_receipts()
        path = self.root / "candidate.msi.pre-signing-receipt.json"
        original = path.read_bytes()
        record = json.loads(original.decode("utf-8-sig"))
        wrong_values = {
            "kind": "corporate-portable", "fileName": "elsewhere.msi", "sizeBytes": 1,
            "sourceCommit": "fe" * 20, "sha256": "must-not-echo",
        }
        cases = [
            ("missing", None), ("linked", None), ("traversal", original), ("absolute", original),
            ("wrong reviewed commit", original), ("malformed reviewed commit", original),
            ("unexpected input reuse", original),
            *((key, json.dumps(record | {key: value}).encode()) for key, value in wrong_values.items()),
            ("duplicate field", ('{"kind":"windows-msi",' + json.dumps(record)[1:]).encode()),
        ]
        for problem, content in cases:
            with self.subTest(problem=problem):
                path.unlink(missing_ok=True)
                named = {}
                if content is not None:
                    path.write_bytes(content)
                if problem == "linked":
                    try:
                        path.symlink_to(self.root / "candidate.zip.pre-signing-receipt.json")
                    except OSError:
                        continue
                if problem == "traversal":
                    named["msi"] = "../candidate.msi"
                if problem == "absolute":
                    named["msi"] = str(self.root / "candidate.msi")
                if problem in {"wrong reviewed commit", "malformed reviewed commit"}:
                    named["commit"] = "ee" * 20 if problem == "wrong reviewed commit" else "must-not-echo"
                if problem == "unexpected input reuse":
                    path.unlink()
                    try:
                        os.link(self.root / "candidate.zip.pre-signing-receipt.json", path)
                    except OSError:
                        continue
                failed = self.prepare_windows_plan(**named)
                self.assertEqual(2, failed.returncode)
                self.assertEqual("", failed.stdout)
                self.assertIn("Draft not emitted", failed.stderr)
                self.assertNotIn(str(self.root), failed.stderr)
                self.assertNotIn("must-not-echo", failed.stderr)

    def test_preparer_never_opens_payloads_and_rejects_changed_selected_metadata(self):
        self.use_adjacent_producer_receipts()
        module = runpy.run_path(str(SCRIPT.with_name("prepare-windows-candidate-plan.py")))
        actual_open = Path.open
        reads = []

        def observed_open(path, *args, **kwargs):
            reads.append(path.name)
            self.assertTrue(path.name.endswith(".pre-signing-receipt.json"))
            return actual_open(path, *args, **kwargs)

        with patch.object(Path, "open", observed_open):
            module["prepare"](self.root, COMMIT, "candidate.msi", "candidate.zip")
        self.assertEqual(["candidate.msi.pre-signing-receipt.json", "candidate.zip.pre-signing-receipt.json"], reads)

        helper = module["INVENTORY"]
        measure = helper["measure"]

        def measure_then_drift(path, *args, **kwargs):
            result = measure(path, *args, **kwargs)
            if path.name.startswith("candidate.zip"):
                (self.root / "candidate.msi").write_bytes(b"fixture changed size")
            return result

        with patch.dict(helper, measure=measure_then_drift), self.assertRaises(module["InvalidInput"]):
            module["prepare"](self.root, COMMIT, "candidate.msi", "candidate.zip")

    def test_scoped_success_cannot_credit_a_different_source_commit(self):
        expected = "bc" * 20
        code, report = self.run_collector(names=False, baseline=False, require_lanes=["msi-clean"],
                                          expected_source_commit=expected, **{"msi-clean": "clean.json"})
        self.assertEqual(2, code)
        self.assertEqual({"schemaVersion": 1, "collectionStatus": "BLOCKED",
                          "reason": "candidate plan source commit does not match the reviewed commit",
                          "expectedSourceCommit": expected}, report)

    def test_source_mismatch_reads_the_plan_but_no_candidate_artifact_or_report(self):
        module = runpy.run_path(str(SCRIPT))
        inventory = module["INVENTORY"]
        internal = inventory["_inventory_with_observations"].__globals__
        measure = internal["measure"]
        measured = []

        def observe_measures(path, *args, **kwargs):
            measured.append(path.name)
            return measure(path, *args, **kwargs)

        with patch.dict(internal, measure=observe_measures), patch.dict(inventory, measure=observe_measures):
            with self.assertRaises(inventory["SourceCommitMismatch"]):
                module["collect"](self.root / "candidate.json", "clean.json", "upgrade.json", "corp.json",
                                  self.previous, expected_source_commit="bc" * 20)
        self.assertEqual(["candidate.json"], measured)

    def test_invalid_expected_revision_is_refused_without_echoing_input(self):
        supplied = "must-not-echo"
        result = subprocess.run([sys.executable, str(SCRIPT), str(self.root / "candidate.json"),
                                 "--expected-source-commit", supplied], capture_output=True, check=False,
                                text=True, timeout=10)
        self.assertEqual(2, result.returncode)
        self.assertIn("must be a lowercase 40-hex commit", result.stderr)
        self.assertNotIn(supplied, result.stderr)
        self.assertEqual("", result.stdout)

    def test_requested_clean_report_can_gate_its_own_scope_without_completing_collection(self):
        selected = {"msi-clean": "clean.json"}
        code, report = self.run_collector(names=False, baseline=False, **selected)
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["collectionStatus"])
        self.assertNotIn("requestedExitScope", report)

        code, scoped = self.run_collector(names=False, baseline=False, require_lanes=["msi-clean"], **selected)
        self.assertEqual(0, code)
        details = scoped.pop("requestedExitScope")
        self.assertEqual(report, scoped)
        self.assertEqual(["msiClean"], details["requestedLanes"])
        self.assertEqual(["msiClean"], details["checkedLanes"])
        self.assertEqual("REQUESTED REPORTS MATCHED", details["status"])
        self.assertEqual("NOT EVALUATED", scoped["outsideScope"]["releaseReadiness"])

    def test_requested_multi_lane_scope_does_not_ignore_missing_or_unexpected_failed_reports(self):
        selections = {"msi-clean": "clean.json", "corporate": "corp.json"}
        required = ["corporate", "msi-clean"]
        code, report = self.run_collector(names=False, baseline=False, require_lanes=required, **selections)
        self.assertEqual(0, code)
        self.assertEqual(["corporateSyntheticPackage", "msiClean"], report["requestedExitScope"]["requestedLanes"])
        self.assertEqual(["msiClean", "corporateSyntheticPackage"], report["requestedExitScope"]["checkedLanes"])

        code, report = self.run_collector(names=False, baseline=False, require_lanes=required,
                                          **{"msi-clean": "clean.json"})
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["requestedExitScope"]["status"])
        self.assertEqual("NOT RUN", report["lanes"]["corporateSyntheticPackage"]["status"])

        self.emit("corp.json", self.offline | {"status": "FAIL"})
        code, report = self.run_collector(names=False, baseline=False, require_lanes=["msi-clean"], **selections)
        self.assertEqual(1, code)
        self.assertEqual("INCONSISTENT", report["requestedExitScope"]["status"])
        self.assertEqual(["msiClean", "corporateSyntheticPackage"], report["requestedExitScope"]["checkedLanes"])
        self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])

    def test_scoped_run_cannot_hide_a_supplied_blocked_sidecar(self):
        code, report = self.run_collector(names=False, baseline=False, require_lanes=["msi-clean"],
                                          repair="repair.json", repair_lane="upgrade",
                                          **{"msi-clean": "clean.json"})
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["requestedExitScope"]["status"])
        self.assertEqual(["msiClean", "msiRepairObservation"], report["requestedExitScope"]["checkedLanes"])

    def test_malformed_scoped_invocation_fails_as_argument_error(self):
        for args in (["--require-lane", "msi"],
                     ["--require-lane", "msi-clean", "--require-lane", "msi-clean"],
                     ["--require-lane", "msi-clean", "--corporate-lane-receipt", "wrapper.json"]):
            with self.subTest(args=args):
                attempt = subprocess.run([sys.executable, str(SCRIPT), str(self.root / "candidate.json"), *args],
                                         capture_output=True, check=False, text=True, timeout=10)
                self.assertEqual(2, attempt.returncode)
                self.assertEqual("", attempt.stdout)

    def test_candidate_product_version_mismatch_affects_upgrade_lane_only(self):
        for version, code in (("4.10.1", 0), ("4.10.2", 1)):
            with self.subTest(version=version):
                actual, report = self.run_collector(product_version=version)
                self.assertEqual(code, actual)
                self.assertEqual(version, report["requestedCandidateMsiProductVersion"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])
                self.assertEqual("FAIL" if code else "PASS", report["lanes"]["msiUpgrade"]["status"])

    def test_collector_does_not_credit_the_wrong_upgrade_family_or_noncanonical_version(self):
        for changes in (
            {"upgradeCode": "{f69dacac-90ba-435d-9990-872ace68b544}"},
            {"currentProductVersion": "4.10.01"},
        ):
            with self.subTest(changes=changes):
                self.emit("upgrade.json", self.upgrade | {"upgradePair": self.upgrade["upgradePair"] | changes})
                code, report = self.run_collector()
                self.assertEqual(1, code)
                self.assertEqual("FAIL", report["lanes"]["msiUpgrade"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])

    def repair_fixture(self, parent_name, body):
        raw = (self.root / parent_name).read_bytes()
        return {
            "observationVersion": 2, "status": "PASS", "runId": body["runId"],
            "candidateInput": self.current, "probe": "missing-installed-cli",
            "restoredFile": {"sha256": "c" * 64, "sizeBytes": 12},
            "lifecycleReport": {"sha256": hashlib.sha256(raw).hexdigest(), "sizeBytes": len(raw)},
            "privateDiagnostic": "must-not-echo",
        }

    def test_collector_does_not_credit_different_restored_cli_bytes(self):
        observation = self.repair_fixture("clean.json", self.clean)
        observation["restoredFile"] = {"sha256": "d" * 64, "sizeBytes": 12}
        self.emit("repair.json", observation)
        code, report = self.run_collector(repair="repair.json", repair_lane="clean")
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiRepairObservation"]["status"])
        self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
        self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])

    def test_optional_repair_only_matches_the_selected_exact_passing_lifecycle_bytes(self):
        for lane, body in (("clean", self.clean), ("upgrade", self.upgrade)):
            with self.subTest(lane=lane):
                observation = self.repair_fixture(lane + ".json", body)
                self.emit("repair.json", observation)
                code, report = self.run_collector(repair="repair.json", repair_lane=lane)
                self.assertEqual(0, code)
                self.assertEqual("REPORTS MATCHED", report["collectionStatus"])
                repair = report["lanes"]["msiRepairObservation"]
                self.assertEqual(lane, repair["lifecycleLane"])
                self.assertEqual("PASS", repair["status"])
                self.assertEqual(observation["lifecycleReport"]["sha256"], repair["lifecycleReportSha256"])
                self.assertEqual(hashlib.sha256((self.root / "repair.json").read_bytes()).hexdigest(), repair["reportSha256"])
                self.assertEqual("NOT EVALUATED", report["outsideScope"]["releaseReadiness"])

    def test_repair_with_wrong_summary_candidate_or_probe_cannot_get_credit(self):
        good = self.repair_fixture("clean.json", self.clean)
        for changes in ({"runId": self.upgrade["runId"]}, {"candidateInput": self.previous},
                        {"lifecycleReport": {"sha256": "1" * 64, "sizeBytes": 17}},
                        {"probe": "installer-launched"}, {"status": "NOT RUN"}):
            with self.subTest(field=next(iter(changes))):
                self.emit("repair.json", good | changes)
                code, report = self.run_collector(repair="repair.json", repair_lane="clean")
                self.assertEqual(1, code)
                self.assertEqual("FAIL", report["lanes"]["msiRepairObservation"]["status"])
                self.assertNotIn("lifecycleReportSha256", report["lanes"]["msiRepairObservation"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])

    def test_passing_repair_cannot_rescue_failed_lifecycle_or_hide_reused_report(self):
        self.emit("clean.json", self.clean | {"cleanInstall": "NOT RUN"})
        self.emit("repair.json", self.repair_fixture("clean.json", self.clean))
        code, report = self.run_collector(repair="repair.json", repair_lane="clean")
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["lanes"]["msiRepairObservation"]["status"])
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])

        code, report = self.run_collector(repair="upgrade.json", repair_lane="clean")
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiRepairObservation"]["status"])
        self.assertEqual("FAIL", report["lanes"]["msiUpgrade"]["status"])
        self.assertIn("one report file was supplied for multiple acceptance claims", report["lanes"]["msiUpgrade"]["reasons"])

    def test_parent_summary_rewritten_after_repair_was_read_retires_dependent_credit(self):
        self.emit("repair.json", self.repair_fixture("clean.json", self.clean))
        module = runpy.run_path(str(SCRIPT))
        measure = module["INVENTORY"]["measure"]

        def measure_then_rewrite(path, *args, **kwargs):
            result = measure(path, *args, **kwargs)
            if path.name == "repair.json" and kwargs.get("collect"):
                parent = self.root / "clean.json"
                parent.write_bytes(parent.read_bytes() + b" ")
            return result

        with patch.dict(module["INVENTORY"], measure=measure_then_rewrite):
            report = module["collect"](self.root / "candidate.json", "clean.json", "upgrade.json", "corp.json",
                                       self.previous, repair_name="repair.json", repair_lane="clean")
        self.assertEqual("INCONSISTENT", report["collectionStatus"])
        repair = report["lanes"]["msiRepairObservation"]
        self.assertEqual("FAIL", repair["status"])
        self.assertNotIn("lifecycleReportSha256", repair)
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])

    def test_noncanonical_msi_evidence_only_invalidates_the_selected_lane(self):
        for changes, expected in (
            ({"Uninstall": "FAIL"}, "FAIL"),
            ({"currentInput": self.current | {"SHA256": "e" * 64}}, "FAIL"),
            ({"previousInput": self.previous | {"SizeBytes": 1}}, "FAIL"),
            ({"upgradePair": self.upgrade["upgradePair"] | {"PreviousProductVersion": "9.0.0"}}, "FAIL"),
            ({"Extra": {"SHA256": "not evidence"}, "extra": {}}, "PASS"),
        ):
            with self.subTest(changes=changes):
                self.emit("upgrade.json", self.upgrade | changes)
                _, report = self.run_collector()
                lanes = report["lanes"]
                self.assertEqual("PASS", lanes["msiClean"]["status"])
                self.assertEqual("PASS", lanes["corporateSyntheticPackage"]["status"])
                self.assertEqual(expected, lanes["msiUpgrade"]["status"])
                if expected == "FAIL":
                    self.assertEqual(["MSI evidence field spelling is ambiguous or noncanonical"],
                                     lanes["msiUpgrade"]["reasons"])

    def test_msi_aliased_as_another_distribution_cannot_certify_any_of_its_lanes(self):
        plan = json.loads((self.root / "candidate.json").read_text(encoding="utf-8-sig"))
        data = (self.root / "candidate.msi").read_bytes()
        for alias in ("copy", "hard-link", "shared-receipt"):
            with self.subTest(alias=alias):
                apk = self.root / "candidate.apk"
                apk.unlink(missing_ok=True)
                payload = data if alias != "shared-receipt" else b"unrelated Android bytes"
                self.artifact("android-apk", apk.name, payload)
                if alias == "hard-link":
                    apk.unlink()
                    os.link(self.root / "candidate.msi", apk)
                plan["artifacts"]["android-apk"] = {
                    "path": apk.name,
                    "receipt": "windows-msi.json" if alias == "shared-receipt" else "android-apk.json",
                }
                self.emit("candidate.json", plan)
                code, report = self.run_collector()
                self.assertEqual(1, code)
                self.assertEqual("BLOCKED", report["collectionStatus"])
                for key in ("msiClean", "msiUpgrade"):
                    lane = report["lanes"][key]
                    self.assertEqual("BLOCKED", lane["status"])
                    self.assertNotIn("reportSha256", lane)
                self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])
                self.assertEqual("NOT VERIFIED", report["outsideScope"]["reportAuthenticity"])

    def test_unrelated_msi_remains_eligible_when_corporate_and_android_claim_the_same_bytes(self):
        plan = json.loads((self.root / "candidate.json").read_text(encoding="utf-8-sig"))
        self.artifact("android-apk", "candidate.apk", (self.root / "candidate.zip").read_bytes())
        plan["artifacts"]["android-apk"] = {"path": "candidate.apk", "receipt": "android-apk.json"}
        self.emit("candidate.json", plan)
        code, report = self.run_collector(rehash_candidate_artifacts=True)
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["collectionStatus"])
        for key in ("msiClean", "msiUpgrade"):
            self.assertEqual("PASS", report["lanes"][key]["status"])
        self.assertEqual("BLOCKED", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.assertEqual("CONTENT HASH", report["candidateArtifactRecheck"])

    def test_named_migration_blocks_only_mismatched_upgrade_and_records_the_named_baseline(self):
        pinned = {"sha256": "96fe09b88d5f8849d36d999f1bb956b838469e0391630b9905240b5881b54a3a",
                  "sizeBytes": 966209536}
        for previous, version, expected in (
            (pinned, "4.10.0", "PASS"),
            (self.previous, "4.10.0", "FAIL"),
            (pinned, "4.9.9", "FAIL"),
        ):
            with self.subTest(previous=previous, version=version):
                self.emit("upgrade.json", self.upgrade | {"previousInput": previous,
                    "upgradePair": self.upgrade["upgradePair"] | {"previousProductVersion": version}})
                code, report = self.run_collector(baseline=False, historical="v4.10.0")
                self.assertEqual(0 if expected == "PASS" else 1, code)
                self.assertEqual("v4.10.0", report["requestedPreviousMsiBaseline"])
                self.assertEqual(expected, report["lanes"]["msiUpgrade"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])
                self.assertEqual("NOT EVALUATED", report["outsideScope"]["releaseReadiness"])

    def test_placeholder_corporate_run_cannot_qualify_with_matching_artifacts(self):
        self.emit("corp.json", self.offline | {"runId": "20200101T120000Z-" + "0" * 32})
        code, report = self.run_collector()
        self.assertEqual(1, code)
        corporate = report["lanes"]["corporateSyntheticPackage"]
        self.assertEqual("FAIL", corporate["status"])
        self.assertIn("placeholder Corporate run identity", corporate["reasons"])
        self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])

    def test_msi_cutoff_is_independent_of_corporate_and_uses_start(self):
        code, report = self.run_collector(msi_cutoff="2020-01-01T10:00:00Z")
        self.assertEqual(0, code)
        self.assertEqual("DECLARED; MEETS CUTOFF", report["lanes"]["msiUpgrade"]["timestampEvidence"])
        code, report = self.run_collector(msi_cutoff="2020-01-01T10:00:01Z")
        self.assertEqual(1, code)
        for key in ("msiClean", "msiUpgrade"):
            self.assertEqual("DECLARED BUT STALE", report["lanes"][key]["timestampEvidence"])
            self.assertEqual("FAIL", report["lanes"][key]["status"])
        self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])

    def test_two_files_with_correct_lane_fields_but_a_shared_run_id_fail(self):
        self.emit("upgrade.json", self.upgrade | {"runId": self.clean["runId"]})
        code, report = self.run_collector()
        self.assertEqual(1, code)
        for key in ("msiClean", "msiUpgrade"):
            self.assertIn("clean and upgrade must be separate MSI runs", report["lanes"][key]["reasons"])

    def test_each_passing_windows_lane_requires_an_independent_run_token(self):
        for msi_lane, token, other_lane in (
            ("msiClean", "1" * 32, "msiUpgrade"),
            ("msiUpgrade", "2" * 32, "msiClean"),
        ):
            with self.subTest(lane=msi_lane):
                self.emit("corp.json", self.offline | {"runId": "20200101T120000Z-" + token})
                code, report = self.run_collector()
                self.assertEqual(1, code)
                self.assertEqual("INCONSISTENT", report["collectionStatus"])
                self.assertEqual("PASS", report["lanes"][other_lane]["status"])
                for key in (msi_lane, "corporateSyntheticPackage"):
                    self.assertEqual("FAIL", report["lanes"][key]["status"])
                    self.assertIn("acceptance lanes must be separate Windows runs", report["lanes"][key]["reasons"])
                    self.assertNotIn(token, json.dumps(report))

    def test_matching_wrapper_cannot_rescue_a_reused_windows_run(self):
        self.offline["runId"] = "20200101T120000Z-" + "2" * 32
        self.emit("corp.json", self.offline)
        self.emit("wrapper.json", self.wrapper_receipt())
        code, report = self.run_collector(wrapper="wrapper.json")
        self.assertEqual(1, code)
        self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
        self.assertEqual("FAIL", report["lanes"]["msiUpgrade"]["status"])
        self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
        self.assertIsNone(report["corporateWrapperSha256"])

    def test_a_bad_wrapper_cannot_conceal_reuse_by_a_passing_corporate_summary(self):
        token = "2" * 32
        self.offline["runId"] = "20200101T120000Z-" + token
        self.emit("corp.json", self.offline)
        self.emit("mismatched.json", self.wrapper_receipt() | {"byteIdentity": "FAIL"})

        for wrapper_name in ("missing.json", "mismatched.json"):
            with self.subTest(wrapper=wrapper_name):
                code, report = self.run_collector(wrapper=wrapper_name)
                self.assertEqual(1, code)
                self.assertEqual("INCONSISTENT", report["collectionStatus"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                for key in ("msiUpgrade", "corporateSyntheticPackage"):
                    self.assertEqual("FAIL", report["lanes"][key]["status"])
                    self.assertIn("acceptance lanes must be separate Windows runs",
                                  report["lanes"][key]["reasons"])
                self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
                self.assertIsNone(report["corporateWrapperSha256"])
                self.assertNotIn(token, json.dumps(report))

    def test_a_not_run_corporate_report_cannot_disqualify_an_independent_msi_lane(self):
        self.emit("corp.json", self.offline | {"runId": "20200101T120000Z-" + "1" * 32, "status": "NOT RUN"})
        _, report = self.run_collector()
        self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
        self.assertEqual("NOT RUN", report["lanes"]["corporateSyntheticPackage"]["status"])

    def test_output_binds_each_report_to_the_exact_bytes_without_echoing_its_path(self):
        self.emit("wrapper.json", self.wrapper_receipt())
        code, result = self.run_collector(wrapper="wrapper.json")
        self.assertEqual(0, code)
        for key, name in (("msiClean", "clean.json"), ("msiUpgrade", "upgrade.json"),
                          ("corporateSyntheticPackage", "corp.json")):
            self.assertEqual(hashlib.sha256((self.root / name).read_bytes()).hexdigest(),
                             result["lanes"][key]["reportSha256"])
            self.assertNotIn(name, json.dumps(result))
        self.assertEqual(hashlib.sha256((self.root / "wrapper.json").read_bytes()).hexdigest(),
                         result["corporateWrapperSha256"])

    def test_optional_prerequisites_require_exact_bytes_and_diagnostic_scope(self):
        base = {"schemaVersion": 2, "scope": "prerequisite inventory only", "platform": "Win32NT",
                "nativeTests": "NOT RUN", "windows": {"architecture": "AMD64",
                    "nativeAmd64Runner": "OBSERVED NATIVE AMD64"}, "diagnostic": "must-not-echo"}
        for label, change, bind, expect in (
            ("match", {}, True, "PASS"),
            ("later bytes", {}, False, "FAIL"),
            ("block rather than pass", {"nativeTests": "BLOCKED"}, True, "FAIL"),
            ("scope alias", {"Scope": "other"}, True, "FAIL"),
            ("other architecture", {"windows": base["windows"] | {"architecture": "ARM64"}}, True, "FAIL"),
            ("unattested x64", {"windows": base["windows"] | {"nativeAmd64Runner": "NOT VERIFIED"}}, True, "FAIL"),
            ("too large", {"padding": "x" * 65536}, True, "FAIL"),
            ("representable additive diagnostic", {"diagnostic": {"valid": True}}, True, "PASS"),
            ("empty diagnostic key", {"diagnostic": {"": {"notRepresentable": True}}}, True, "FAIL"),
            ("case-conflicting diagnostic keys", {"diagnostic": {"Label": 1, "label": 2}}, True, "FAIL"),
            ("depth beyond wrapper quota", {"diagnostic": json.loads("[" * 32 + '"leaf"' + "]" * 32)},
             True, "FAIL"),
        ):
            with self.subTest(label=label):
                self.emit("prerequisites.json", base | change)
                digest = hashlib.sha256((self.root / "prerequisites.json").read_bytes()).hexdigest()
                self.emit("wrapper.json", self.wrapper_receipt() | {"prereqSha256": digest if bind else "e" * 64})
                code, report = self.run_collector(wrapper="wrapper.json", prerequisites="prerequisites.json")
                self.assertEqual(0 if expect == "PASS" else 1, code)
                self.assertEqual(expect, report["lanes"]["corporateSyntheticPackage"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
                self.assertEqual(digest if expect == "PASS" else None, report["corporatePrerequisiteInventorySha256"])
                self.assertEqual("NOT VERIFIED", report["outsideScope"]["cleanOfflineCorporateHost"])

    def test_old_wrapper_cannot_prove_optional_prerequisite_bytes(self):
        self.emit("wrapper.json", self.wrapper_receipt())
        self.emit("prerequisites.json", {"schemaVersion": 2})
        code, report = self.run_collector(wrapper="wrapper.json", prerequisites="prerequisites.json")
        self.assertEqual(1, code)
        self.assertEqual("NOT MATCHED", report["corporatePrerequisiteInventoryReceipt"])
        code, report = self.run_collector(wrapper="wrapper.json")
        self.assertEqual(0, code)
        self.assertEqual("NOT SUPPLIED", report["corporatePrerequisiteInventoryReceipt"])

    def test_observed_report_and_wrapper_drift_revokes_only_the_affected_lane(self):
        for target in ("clean.json", "wrapper.json"):
            with self.subTest(target=target):
                self.emit("clean.json", self.clean)
                self.emit("wrapper.json", self.wrapper_receipt())
                module = runpy.run_path(str(SCRIPT))
                measure = module["INVENTORY"]["measure"]

                def measure_then_replace(path, *args, **kwargs):
                    result = measure(path, *args, **kwargs)
                    if path.name == "wrapper.json" and kwargs.get("collect"):
                        observed = self.root / target
                        newer = observed.with_suffix(".temporary")
                        # Parsed JSON is unchanged; only the bytes read by the
                        # collector differ from those left at the supplied path.
                        newer.write_bytes(observed.read_bytes() + b" ")
                        newer.replace(observed)
                    return result

                with patch.dict(module["INVENTORY"], measure=measure_then_replace):
                    result = module["collect"](self.root / "candidate.json", "clean.json", "upgrade.json",
                                               "corp.json", self.previous, corporate_wrapper_name="wrapper.json")
                self.assertEqual("INCONSISTENT", result["collectionStatus"])
                lane = "msiClean" if target == "clean.json" else "corporateSyntheticPackage"
                self.assertEqual("FAIL", result["lanes"][lane]["status"])
                self.assertEqual("PASS", result["lanes"]["msiUpgrade"]["status"])
                if target == "clean.json":
                    self.assertNotIn("reportSha256", result["lanes"][lane])
                else:
                    self.assertEqual("NOT MATCHED", result["corporateWrapperReceipt"])
                    self.assertIsNone(result.get("corporateWrapperSha256"))

    def test_final_inventory_read_cannot_leave_a_replaced_report_or_wrapper_credited(self):
        for target in ("clean.json", "corp.json", "wrapper.json"):
            with self.subTest(target=target):
                self.emit("clean.json", self.clean)
                self.emit("corp.json", self.offline)
                self.emit("wrapper.json", self.wrapper_receipt())
                module = runpy.run_path(str(SCRIPT))
                observe = module["INVENTORY"]["_reobserve_inventory"]

                def inventory_then_replace(*args, **kwargs):
                    result = observe(*args, **kwargs)
                    observed = self.root / target
                    replacement = observed.with_suffix(".temporary")
                    replacement.write_bytes(observed.read_bytes() + b" ")
                    replacement.replace(observed)
                    return result

                with patch.dict(module["INVENTORY"], _reobserve_inventory=inventory_then_replace):
                    result = module["collect"](self.root / "candidate.json", "clean.json", "upgrade.json",
                                               "corp.json", self.previous, corporate_wrapper_name="wrapper.json")
                lane = "msiClean" if target == "clean.json" else "corporateSyntheticPackage"
                other = "corporateSyntheticPackage" if lane == "msiClean" else "msiClean"
                self.assertEqual("INCONSISTENT", result["collectionStatus"])
                self.assertEqual("FAIL", result["lanes"][lane]["status"])
                self.assertEqual("PASS", result["lanes"]["msiUpgrade"]["status"])
                self.assertEqual("PASS", result["lanes"][other]["status"])
                if target != "wrapper.json":
                    self.assertNotIn("reportSha256", result["lanes"][lane])
                if lane == "corporateSyntheticPackage":
                    self.assertEqual("NOT MATCHED", result["corporateWrapperReceipt"])
                    self.assertIsNone(result["corporateWrapperSha256"])

    def collect_after_final_report(self, mutation, *, ignore_change_time=False, rehash_candidate_artifacts=False):
        self.emit("wrapper.json", self.wrapper_receipt())
        module = runpy.run_path(str(SCRIPT))
        inventory = module["INVENTORY"]
        measure = inventory["measure"]
        touched = False

        def measure_then_mutate(path, *args, **kwargs):
            nonlocal touched
            result = measure(path, *args, **kwargs)
            if not touched and path.name == "wrapper.json":
                mutation()
                touched = True
            return result

        internal = inventory["_inventory_with_observations"].__globals__
        replacements = {}
        if ignore_change_time:
            # Simulate a file system where creation, rather than change, time is
            # observed and an in-place edit restores the original mtime.
            fingerprint = internal["fingerprint"]
            replacements["fingerprint"] = lambda info: fingerprint(info)[:-1]
        with patch.dict(internal, **replacements), patch.dict(inventory, measure=measure_then_mutate, **replacements):
            try:
                return module["collect"](self.root / "candidate.json", "clean.json", "upgrade.json",
                                         "corp.json", self.previous, corporate_wrapper_name="wrapper.json",
                                         rehash_candidate_artifacts=rehash_candidate_artifacts)
            finally:
                self.assertTrue(touched, "selected failure must happen after the wrapper was read")

    def test_changed_report_bytes_with_unchanged_observed_metadata_invalidate_only_the_bound_lane(self):
        for target in ("clean.json", "wrapper.json"):
            with self.subTest(target=target):
                self.emit("clean.json", self.clean)

                def mutate():
                    observed = self.root / target
                    stat = observed.stat()
                    original = observed.read_bytes()
                    changed = original.replace(b'"PASS"', b'"FAIL"', 1)
                    self.assertNotEqual(original, changed)
                    self.assertEqual(len(original), len(changed))
                    observed.write_bytes(changed)
                    os.utime(observed, ns=(stat.st_atime_ns, stat.st_mtime_ns))

                result = self.collect_after_final_report(mutate, ignore_change_time=True)
                self.assertEqual("INCONSISTENT", result["collectionStatus"])
                lane = "msiClean" if target == "clean.json" else "corporateSyntheticPackage"
                other = "corporateSyntheticPackage" if target == "clean.json" else "msiClean"
                self.assertEqual("PASS", result["lanes"]["msiUpgrade"]["status"])
                self.assertEqual("PASS", result["lanes"][other]["status"])
                self.assertEqual("FAIL", result["lanes"][lane]["status"])
                if target == "clean.json":
                    self.assertNotIn("reportSha256", result["lanes"][lane])
                else:
                    self.assertEqual("NOT MATCHED", result["corporateWrapperReceipt"])
                    self.assertIsNone(result["corporateWrapperSha256"])

    def test_same_bytes_and_mtime_at_a_replaced_package_path_invalidate_only_its_lanes(self):
        package = self.root / "candidate.msi"

        def replace():
            before = package.stat()
            staged = self.root / "replacement.msi"
            staged.write_bytes(package.read_bytes())
            os.utime(staged, ns=(before.st_atime_ns, before.st_mtime_ns))
            staged.replace(package)

        report = self.collect_after_final_report(replace)
        self.assertEqual("INCONSISTENT", report["collectionStatus"])
        for key in ("msiClean", "msiUpgrade"):
            result = report["lanes"][key]
            self.assertEqual("FAIL", result["status"])
            self.assertIn("candidate artifact changed before collection completed", result["reasons"])
            self.assertNotIn("reportSha256", result)
            self.assertEqual("NOT AVAILABLE", result["timestampEvidence"])
        self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.assertEqual("MATCHED SUPPLIED RECEIPT", report["corporateWrapperReceipt"])
        self.assertNotIn(package.name, json.dumps(report))
        self.assertNotIn(str(self.root), json.dumps(report))

    def test_wrapper_enforces_producer_depth_including_arrays_objects_and_scalar_leaves(self):
        for leaf in ("leaf", None, {}, []):
            value = leaf
            # The report root and the leaf also count toward the producer quota.
            for level in range(30):
                value = [value] if level % 2 == 0 else {"trace": value}
            for accepted, field in ((True, value), (False, [value])):
                with self.subTest(leaf=leaf, accepted=accepted):
                    self.emit("corp.json", self.offline | {"additiveFixture": field})
                    self.emit("wrapper.json", self.wrapper_receipt())
                    _, report = self.run_collector(wrapper="wrapper.json")
                    lane = report["lanes"]["corporateSyntheticPackage"]
                    self.assertEqual("PASS" if accepted else "FAIL", lane["status"])
                    self.assertEqual("MATCHED SUPPLIED RECEIPT" if accepted else "NOT MATCHED",
                                     report["corporateWrapperReceipt"])
                    if not accepted:
                        self.assertEqual(["Corporate summary exceeds the wrapper's JSON depth bound"], lane["reasons"])
                    self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                    self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])

        _, bare = self.run_collector()
        self.assertEqual("PASS", bare["lanes"]["corporateSyntheticPackage"]["status"])
        self.assertEqual("NOT SUPPLIED", bare["corporateWrapperReceipt"])

    def test_wrapper_cannot_match_summary_with_unrepresentable_metadata_properties(self):
        cases = (
            ({"InternalLabel": 1, "internallabel": 2}, "case-conflicting"),
            ({"meta": {"Label": 1, "label": 2}}, "case-conflicting"),
            ({"meta": [{"Label": 1, "label": 2}]}, "case-conflicting"),
            ({"meta": {"": "ignored detail"}}, "empty JSON"),
        )
        for metadata, reason in cases:
            with self.subTest(metadata=metadata):
                self.emit("corp.json", self.offline | metadata)
                self.emit("wrapper.json", self.wrapper_receipt())
                _, report = self.run_collector(wrapper="wrapper.json")
                self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
                self.assertIsNone(report["corporateWrapperSha256"])
                lane = report["lanes"]["corporateSyntheticPackage"]
                self.assertEqual("FAIL", lane["status"])
                self.assertIn(reason, lane["reasons"][0])
                self.assertNotIn("InternalLabel", json.dumps(report))
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])

                _, bare = self.run_collector()
                self.assertEqual("NOT SUPPLIED", bare["corporateWrapperReceipt"])
                self.assertEqual("PASS", bare["lanes"]["corporateSyntheticPackage"]["status"])

    def test_wrapper_allows_independent_metadata_properties_in_separate_objects(self):
        self.emit("corp.json", self.offline | {"meta": [{"Label": 1}, {"label": 2, "é": "ok"}]})
        self.emit("wrapper.json", self.wrapper_receipt())
        code, report = self.run_collector(wrapper="wrapper.json")
        self.assertEqual(0, code)
        self.assertEqual("MATCHED SUPPLIED RECEIPT", report["corporateWrapperReceipt"])
        self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])

    def test_overdeep_summary_keeps_the_supplied_incompatible_wrapper_alias_visible(self):
        nested = "leaf"
        for _ in range(31):
            nested = [nested]
        self.emit("corp.json", self.offline | {"additiveFixture": nested})
        _, report = self.run_collector(wrapper="clean.json")
        self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
        self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])

    def test_receipt_digest_catches_same_stat_edit_and_resets_outer_corporate_receipt(self):
        receipt = self.root / "corporate-portable.json"

        def edit():
            before = receipt.stat()
            raw = receipt.read_bytes()
            receipt.write_bytes(raw[:-1] + b" ")
            os.utime(receipt, ns=(before.st_atime_ns, before.st_mtime_ns))

        report = self.collect_after_final_report(edit, ignore_change_time=True)
        self.assertEqual("INCONSISTENT", report["collectionStatus"])
        corporate = report["lanes"]["corporateSyntheticPackage"]
        self.assertEqual("FAIL", corporate["status"])
        self.assertEqual(["candidate producer receipt changed before collection completed"], corporate["reasons"])
        self.assertNotIn("reportSha256", corporate)
        self.assertEqual("NOT AVAILABLE", corporate["timestampEvidence"])
        self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
        self.assertIsNone(report["corporateWrapperSha256"])
        self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
        self.assertNotIn(receipt.name, json.dumps(report))

    def test_same_stat_plan_edit_invalidates_the_whole_collection(self):
        plan = self.root / "candidate.json"

        def edit():
            before = plan.stat()
            plan.write_bytes(plan.read_bytes().replace(COMMIT.encode(), b"b" * 40))
            os.utime(plan, ns=(before.st_atime_ns, before.st_mtime_ns))

        with self.assertRaisesRegex(ValueError, "^input plan changed before collection completed$"):
            self.collect_after_final_report(edit, ignore_change_time=True)

    def test_late_symlink_is_not_an_exact_corporate_package(self):
        package = self.root / "candidate.zip"
        identical = self.root / "identical.zip"
        identical.write_bytes(package.read_bytes())
        link = self.root / "replacement.zip"
        try:
            link.symlink_to(identical)
        except (OSError, NotImplementedError):
            self.skipTest("symlinks are unavailable")

        report = self.collect_after_final_report(lambda: link.replace(package))
        self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
        self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
        self.assertIsNone(report["corporateWrapperSha256"])
        self.assertNotIn(identical.name, json.dumps(report))

    def test_final_recheck_hashes_small_inputs_without_rehashing_large_candidates(self):
        self.emit("wrapper.json", self.wrapper_receipt())
        module = runpy.run_path(str(SCRIPT))
        inventory = module["INVENTORY"]
        internal = inventory["_inventory_with_observations"].__globals__
        measure = internal["measure"]
        inputs = []

        def count_measures(path, *args, **kwargs):
            inputs.append(path.name)
            return measure(path, *args, **kwargs)

        with patch.dict(internal, measure=count_measures), patch.dict(inventory, measure=count_measures):
            report = module["collect"](self.root / "candidate.json", "clean.json", "upgrade.json",
                                       "corp.json", self.previous, corporate_wrapper_name="wrapper.json")
        self.assertEqual("REPORTS MATCHED", report["collectionStatus"])
        for name in ("candidate.msi", "candidate.zip"):
            self.assertEqual(1, inputs.count(name))
        for name in ("candidate.json", "windows-msi.json", "corporate-portable.json",
                     "clean.json", "upgrade.json", "corp.json", "wrapper.json"):
            self.assertEqual(2, inputs.count(name))

    def test_explicit_content_recheck_has_a_distinct_label_without_certifying_native_acceptance(self):
        code, report = self.run_collector()
        self.assertEqual(0, code)
        self.assertEqual("METADATA ONLY", report["candidateArtifactRecheck"])
        code, report = self.run_collector(rehash_candidate_artifacts=True)
        self.assertEqual(0, code)
        self.assertEqual("CONTENT HASH", report["candidateArtifactRecheck"])
        self.assertEqual("NOT VERIFIED", report["outsideScope"]["cleanOfflineCorporateHost"])
        self.assertEqual("NOT EVALUATED", report["outsideScope"]["releaseReadiness"])
        code, report = self.run_collector(names=False, rehash_candidate_artifacts=True)
        self.assertEqual(1, code)
        self.assertEqual("NOT RUN", report["candidateArtifactRecheck"])

    def test_exact_artifact_recheck_detects_same_metadata_byte_edits_in_only_its_windows_lanes(self):
        for target, rejected in (("candidate.msi", {"msiClean", "msiUpgrade"}),
                                 ("candidate.zip", {"corporateSyntheticPackage"})):
            with self.subTest(target=target):
                package = self.root / target
                original = package.read_bytes()

                def mutate():
                    before = package.stat()
                    raw = package.read_bytes()
                    package.write_bytes(bytes([raw[0] ^ 1]) + raw[1:])
                    os.utime(package, ns=(before.st_atime_ns, before.st_mtime_ns))

                cheap = self.collect_after_final_report(mutate, ignore_change_time=True)
                self.assertEqual("REPORTS MATCHED", cheap["collectionStatus"])
                self.assertEqual("METADATA ONLY", cheap["candidateArtifactRecheck"])
                package.write_bytes(original)
                checked = self.collect_after_final_report(
                    mutate, ignore_change_time=True, rehash_candidate_artifacts=True
                )
                package.write_bytes(original)
                self.assertEqual("INCONSISTENT", checked["collectionStatus"])
                self.assertEqual("CONTENT HASH", checked["candidateArtifactRecheck"])
                for key, lane in checked["lanes"].items():
                    self.assertEqual("FAIL" if key in rejected else "PASS", lane["status"])
                    self.assertEqual(key not in rejected, "reportSha256" in lane)
                    if key in rejected:
                        self.assertIn("candidate artifact changed before collection completed", lane["reasons"])
                if target.endswith(".zip"):
                    self.assertEqual("NOT MATCHED", checked["corporateWrapperReceipt"])
                    self.assertIsNone(checked["corporateWrapperSha256"])
                else:
                    self.assertEqual("MATCHED SUPPLIED RECEIPT", checked["corporateWrapperReceipt"])

    def test_final_content_recheck_hashes_each_bound_windows_candidate_once_and_never_android(self):
        _android = self.artifact("android-apk", "candidate.apk", b"inert Android APK")
        plan_path = self.root / "candidate.json"
        document = json.loads(plan_path.read_text(encoding="utf-8-sig"))
        document["artifacts"]["android-apk"] = {"path": "candidate.apk", "receipt": "android-apk.json"}
        self.emit("candidate.json", document)
        module = runpy.run_path(str(SCRIPT))
        inventory = module["INVENTORY"]
        measure = inventory["measure"]
        reads = []

        def count_measurements(path, *args, **kwargs):
            reads.append(path.name)
            return measure(path, *args, **kwargs)

        internal = inventory["_inventory_with_observations"].__globals__
        with patch.dict(internal, measure=count_measurements), patch.dict(inventory, measure=count_measurements):
            report = module["collect"](plan_path, "clean.json", "upgrade.json", "corp.json",
                                       self.previous, rehash_candidate_artifacts=True)
        self.assertEqual("REPORTS MATCHED", report["collectionStatus"])
        self.assertEqual(2, reads.count("candidate.msi"))
        self.assertEqual(2, reads.count("candidate.zip"))
        self.assertEqual(1, reads.count("candidate.apk"))
        final_hash = max(i for i, name in enumerate(reads) if name in ("candidate.msi", "candidate.zip"))
        self.assertLess(final_hash, max(i for i, name in enumerate(reads) if name == "corp.json"))

    def test_absent_candidate_on_rehash_cancels_only_reports_that_depended_on_it(self):
        report = self.collect_after_final_report(
            lambda: (self.root / "candidate.zip").unlink(), rehash_candidate_artifacts=True
        )
        self.assertEqual("INCONSISTENT", report["collectionStatus"])
        self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
        corporate = report["lanes"]["corporateSyntheticPackage"]
        self.assertEqual("FAIL", corporate["status"])
        self.assertNotIn("reportSha256", corporate)
        self.assertEqual(["candidate artifact changed before collection completed"], corporate["reasons"])
        self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])

    def test_upgrade_waits_for_a_distinct_baseline_before_reading_its_report(self):
        module = runpy.run_path(str(SCRIPT))
        inventory = module["INVENTORY"]
        measure = inventory["measure"]
        measured = []

        def observe_measures(path, *args, **kwargs):
            measured.append(path.name)
            return measure(path, *args, **kwargs)

        with patch.dict(inventory, measure=observe_measures):
            for prior in (None, self.current):
                for name in ("upgrade.json", "missing-upgrade.json"):
                    with self.subTest(previous_is_current=prior == self.current, report=name):
                        measured.clear()
                        report = module["collect"](self.root / "candidate.json", "clean.json", name,
                                                   "corp.json", prior)
                        self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                        self.assertEqual({"status": "BLOCKED",
                                          "reasons": ["trusted distinct previous MSI identity is required"],
                                          "timestampEvidence": "NOT AVAILABLE"}, report["lanes"]["msiUpgrade"])
                        self.assertNotIn(name, measured)

    def test_absent_reports_do_not_pass_and_upgrade_needs_independent_previous_identity(self):
        code, report = self.run_collector(names=False)
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["collectionStatus"])
        self.assertEqual({"NOT RUN"}, {result["status"] for result in report["lanes"].values()})
        code, report = self.run_collector(baseline=False)
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["lanes"]["msiUpgrade"]["status"])

    def test_same_report_reuse_and_failed_msi_checks_are_not_pooled(self):
        code, report = self.run_collector(**{"msi-upgrade": "clean.json"})
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiUpgrade"]["status"])
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])
        self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.emit("clean.json", self.clean | {"statePreservation": "UNCONFIRMED"})
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])

    def test_declared_path_reuse_cannot_hide_behind_a_blocked_corporate_artifact(self):
        (self.root / "corporate-portable.json").unlink()
        for name in ("clean.json", "CLEAN.JSON"):
            with self.subTest(name=name):
                code, report = self.run_collector(corporate=name)
                self.assertEqual(1, code)
                self.assertEqual("INCONSISTENT", report["collectionStatus"])
                for key in ("msiClean", "corporateSyntheticPackage"):
                    lane = report["lanes"][key]
                    self.assertEqual("FAIL", lane["status"])
                    self.assertIn("one report file was supplied for multiple acceptance claims", lane["reasons"])
                    self.assertNotIn("reportSha256", lane)
                self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])

        _, control = self.run_collector(corporate="corp.json")
        self.assertEqual("PASS", control["lanes"]["msiClean"]["status"])
        self.assertEqual("BLOCKED", control["lanes"]["corporateSyntheticPackage"]["status"])

    def test_declared_wrapper_path_reuse_cannot_hide_behind_a_not_run_summary(self):
        self.emit("corp.json", self.offline | {"status": "NOT RUN"})
        code, report = self.run_collector(wrapper="clean.json")
        self.assertEqual(1, code)
        self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
        self.assertIsNone(report["corporateWrapperSha256"])
        for key in ("msiClean", "corporateSyntheticPackage"):
            lane = report["lanes"][key]
            self.assertEqual("FAIL", lane["status"])
            self.assertIn("one report file was supplied for multiple acceptance claims", lane["reasons"])
            self.assertNotIn("reportSha256", lane)
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])

    def test_hard_link_report_alias_cannot_qualify_the_first_claim_either(self):
        os.link(self.root / "clean.json", self.root / "copy.json")
        code, report = self.run_collector(**{"msi-upgrade": "copy.json"})
        self.assertEqual(1, code)
        self.assertEqual("INCONSISTENT", report["collectionStatus"])
        for key in ("msiClean", "msiUpgrade"):
            result = report["lanes"][key]
            self.assertEqual("FAIL", result["status"])
            self.assertIn("one report file was supplied for multiple acceptance claims", result["reasons"])
            self.assertNotIn("reportSha256", result)
            self.assertEqual("NOT AVAILABLE", result["timestampEvidence"])
        self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])

    def test_wrapper_alias_revokes_earlier_msi_claim_but_not_independent_upgrade(self):
        os.link(self.root / "clean.json", self.root / "wrapper.json")
        code, report = self.run_collector(wrapper="wrapper.json")
        self.assertEqual(1, code)
        for key in ("msiClean", "corporateSyntheticPackage"):
            self.assertEqual("FAIL", report["lanes"][key]["status"])
            self.assertNotIn("reportSha256", report["lanes"][key])
        self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
        self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
        self.assertIsNone(report["corporateWrapperSha256"])

    def test_upgrade_must_have_a_strict_product_version_increase(self):
        for pair in (None, {"currentProductVersion": "4.10.0", "previousProductVersion": "4.10.0",
                            "upgradeCode": "{f69dacac-90ba-435d-9990-872ace68b543}"}):
            self.emit("upgrade.json", self.upgrade | {"upgradePair": pair})
            code, report = self.run_collector()
            self.assertEqual(1, code)
            self.assertEqual("FAIL", report["lanes"]["msiUpgrade"]["status"])
            self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])

    def test_reboot_required_or_old_schema_cannot_match(self):
        for changed in (self.clean | {"rebootCheck": "FAIL"},
                        {key: value for key, value in (self.clean | {"evidenceVersion": 2}).items()
                         if key != "rebootCheck"}):
            with self.subTest(changed=changed):
                self.emit("clean.json", changed)
                code, report = self.run_collector()
                self.assertEqual(1, code)
                self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])

    def test_stale_candidate_bytes_and_old_bound_msi_report_cannot_pass(self):
        (self.root / "candidate.msi").write_bytes(b"other bytes")
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["lanes"]["msiClean"]["status"])
        self.assertEqual("BLOCKED", report["lanes"]["msiUpgrade"]["status"])
        self.artifact("windows-msi", "candidate.msi", b"new inert candidate")
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])

    def test_old_wrong_commit_and_stage_incomplete_corporate_reports_do_not_pass(self):
        code, report = self.run_collector(cutoff="2020-01-02T00:00:00Z")
        self.assertEqual(1, code)
        self.assertEqual("DECLARED BUT STALE", report["lanes"]["corporateSyntheticPackage"]["timestampEvidence"])
        self.emit("corp.json", self.offline | {"package": self.offline["package"] | {"manifestSourceCommit": "ff" * 20}})
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.emit("corp.json", self.offline | {"stages": {"portable_stage_killrecovery": "PASS"}})
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])

    def wrapper_receipt(self):
        measured = (self.root / "corp.json").read_bytes()
        return dict(schemaVersion=1, scope="strict Windows Corporate synthetic package only",
                    status="PASS", byteIdentity="PASS", prereqFile="prerequisites.json",
                    expectedZipSha256=self.corporate["sha256"],
                    expectedSourceCommit=COMMIT, failure=None, corporate=dict(
                        runId=self.offline["runId"],
                        summaryFile=f"corporate-lite-measurements-{self.offline['runId']}.json",
                        summarySha256=hashlib.sha256(measured).hexdigest(),
                        stages=self.offline["stages"],
                    ))

    def test_supplied_wrapper_requires_the_exact_prerequisite_inventory_declaration(self):
        for value in (None, "missing", "PREREQUISITES.JSON", "another.json", "../prerequisites.json",
                      False, {"file": "prerequisites.json"}):
            with self.subTest(value=value):
                receipt = self.wrapper_receipt()
                if value == "missing":
                    del receipt["prereqFile"]
                else:
                    receipt["prereqFile"] = value
                self.emit("wrapper.json", receipt)
                code, report = self.run_collector(wrapper="wrapper.json")
                self.assertEqual(1, code)
                self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
                self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])

        self.emit("wrapper.json", self.wrapper_receipt())
        code, report = self.run_collector(wrapper="wrapper.json")
        self.assertEqual(0, code)
        self.assertEqual("MATCHED SUPPLIED RECEIPT", report["corporateWrapperReceipt"])
        self.assertEqual("NOT VERIFIED", report["outsideScope"]["corporatePrerequisiteInventoryContents"])
        self.assertFalse((self.root / "prerequisites.json").exists())

    def test_corporate_summary_rejects_case_aliases_of_admitted_fields(self):
        for location, alias, value in (
            (None, "Status", "FAIL"),
            (None, "RunID", "not a run ID"),
            (None, "Package", {}),
            ("package", "SHA256", "0" * 64),
            ("package", "MemberHashesVerified", False),
            ("stages", "Portable_Stage_Unicode", "FAIL"),
            ("stages", "PORTABLE_STAGE_LOWMEMORY", "NOT RUN"),
        ):
            with self.subTest(location=location, alias=alias):
                data = self.offline | ({alias: value} if location is None
                                       else {location: self.offline[location] | {alias: value}})
                self.emit("corp.json", data)
                self.emit("wrapper.json", self.wrapper_receipt())

                for options in ({}, {"wrapper": "wrapper.json"}):
                    code, report = self.run_collector(**options)
                    self.assertEqual(1, code)
                    self.assertEqual("INCONSISTENT", report["collectionStatus"])
                    self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
                    self.assertIn("ambiguous Corporate", report["lanes"]["corporateSyntheticPackage"]["reasons"][0])
                    self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                    self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
                    self.assertEqual("NOT MATCHED" if options else "NOT SUPPLIED", report["corporateWrapperReceipt"])
                    self.assertIsNone(report["corporateWrapperSha256"])

    def test_only_the_requested_wrapper_is_rejected_for_ambiguous_evidence(self):
        for location, alias, value in (
            (None, "Status", "FAIL"),
            (None, "Corporate", {}),
            (None, "ByteIdentity", "FAIL"),
            (None, "PrereqFile", "prerequisites.json"),
            ("corporate", "SummarySHA256", "0" * 64),
            ("corporate", "Stages", {}),
            ("stages", "Portable_Stage_Unicode", "FAIL"),
        ):
            with self.subTest(location=location, alias=alias):
                receipt = self.wrapper_receipt()
                if location is None:
                    receipt[alias] = value
                else:
                    group = receipt["corporate"]
                    if location == "corporate":
                        group[alias] = value
                    else:
                        group["stages"] = group["stages"] | {alias: value}
                self.emit("wrapper.json", receipt)

                code, report = self.run_collector(wrapper="wrapper.json")
                self.assertEqual(1, code)
                self.assertEqual("INCONSISTENT", report["collectionStatus"])
                self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
                self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
                self.assertIsNone(report["corporateWrapperSha256"])

                code, report = self.run_collector()
                self.assertEqual(0, code)
                self.assertEqual("PASS", report["lanes"]["corporateSyntheticPackage"]["status"])
                self.assertEqual("NOT SUPPLIED", report["corporateWrapperReceipt"])

    def test_unrelated_extension_fields_are_not_case_folded_or_interpreted_as_evidence(self):
        extension = {"Status": "FAIL", "status": "PASS", "Package": {"MemberHashesVerified": False}}
        self.emit("corp.json", self.offline | {
            "future": extension,
            "Future": None,
            "package": self.offline["package"] | {"extension": extension, "Status": "diagnostic"},
            "stages": self.offline["stages"] | {"Future_Stage": "NOT RUN"},
        })
        code, bare = self.run_collector()
        self.assertEqual(0, code)
        self.assertEqual("PASS", bare["lanes"]["corporateSyntheticPackage"]["status"])
        self.assertEqual("NOT SUPPLIED", bare["corporateWrapperReceipt"])

        # Additive fields still have no release-gate meaning when the
        # supplied summary is representable by the wrapper's own reader.
        metadata = {"Status": "FAIL", "Package": {"MemberHashesVerified": False}}
        self.emit("corp.json", self.offline | {
            "future": metadata,
            "package": self.offline["package"] | {"extension": metadata, "Status": "diagnostic"},
            "stages": self.offline["stages"] | {"Future_Stage": "NOT RUN"},
        })
        wrapper = self.wrapper_receipt() | {"Future": extension, "future": 0}
        wrapper["corporate"]["extension"] = extension
        self.emit("wrapper.json", wrapper)

        code, report = self.run_collector(wrapper="wrapper.json")

        self.assertEqual(0, code)
        self.assertEqual("REPORTS MATCHED", report["collectionStatus"])
        self.assertEqual("MATCHED SUPPLIED RECEIPT", report["corporateWrapperReceipt"])
        self.assertEqual("NOT VERIFIED", report["outsideScope"]["reportAuthenticity"])
        self.assertEqual("NOT EVALUATED", report["outsideScope"]["releaseReadiness"])

    def test_corporate_pass_requires_affirmative_exact_package_binding(self):
        for changes in ({"bindingStatus": "FAIL"}, {"bindingStatus": None},
                        {"exactArtifactVerified": False}, {"exactArtifactVerified": "true"},
                        {"exactArtifactVerified": 1}, {"exactArtifactVerified": None}):
            with self.subTest(changes=changes):
                self.emit("corp.json", self.offline | {"package": self.offline["package"] | changes})
                code, report = self.run_collector()
                self.assertEqual(1, code)
                self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])

    def test_corporate_member_hashes_must_be_verified_even_with_matching_wrapper(self):
        for value in (None, False, "true", 1, "absent"):
            with self.subTest(value=value):
                package = self.offline["package"] | {"memberHashesVerified": value}
                if value == "absent":
                    package.pop("memberHashesVerified")
                self.emit("corp.json", self.offline | {"package": package})
                self.emit("wrapper.json", self.wrapper_receipt())
                code, report = self.run_collector(wrapper="wrapper.json")
                self.assertEqual(1, code)
                lane = report["lanes"]["corporateSyntheticPackage"]
                self.assertEqual("FAIL", lane["status"])
                self.assertIn("Corporate harness did not confirm individual ZIP member hashes", lane["reasons"])
                self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])

    def test_explicit_corporate_not_run_is_never_promoted_to_pass(self):
        self.emit("corp.json", self.offline | {"status": "NOT RUN", "package":
                                             self.offline["package"] | {"bindingStatus": "NOT RUN",
                                                                       "exactArtifactVerified": False}})
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("NOT RUN", report["lanes"]["corporateSyntheticPackage"]["status"])

    def test_optional_wrapper_cross_checks_exact_summary_bytes_and_candidate(self):
        receipt = self.wrapper_receipt()
        self.emit("wrapper.json", receipt)
        code, report = self.run_collector(wrapper="wrapper.json")
        self.assertEqual(0, code)
        self.assertEqual("MATCHED SUPPLIED RECEIPT", report["corporateWrapperReceipt"])
        self.assertEqual("NOT VERIFIED", report["outsideScope"]["reportAuthenticity"])
        # Parsing the same data is not the same as verifying the same run-summary bytes.
        self.emit("corp.json", dict(reversed(list(self.offline.items()))))
        code, report = self.run_collector(wrapper="wrapper.json")
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])

    def test_corporate_wrapper_can_bind_a_summary_at_its_exact_byte_limit(self):
        path = self.root / "corp.json"
        payload = path.read_bytes()
        path.write_bytes(payload.ljust(64 * 1024, b" "))
        self.assertEqual(64 * 1024, path.stat().st_size)
        self.emit("wrapper.json", self.wrapper_receipt())

        code, report = self.run_collector(wrapper="wrapper.json")

        self.assertEqual((0, "REPORTS MATCHED"), (code, report["collectionStatus"]))
        self.assertEqual("MATCHED SUPPLIED RECEIPT", report["corporateWrapperReceipt"])
        self.assertEqual("NOT VERIFIED", report["outsideScope"]["reportAuthenticity"])

    def test_oversized_corporate_summary_cannot_have_a_native_wrapper_receipt(self):
        path = self.root / "corp.json"
        payload = path.read_bytes()
        path.write_bytes(payload.ljust(64 * 1024 + 1, b" "))
        self.assertEqual(64 * 1024 + 1, path.stat().st_size)
        self.emit("wrapper.json", self.wrapper_receipt())

        # Bare summary-only consistency is intentionally a different claim.
        bare_code, bare = self.run_collector()
        self.assertEqual((0, "REPORTS MATCHED"), (bare_code, bare["collectionStatus"]))
        self.assertEqual("NOT SUPPLIED", bare["corporateWrapperReceipt"])
        code, report = self.run_collector(wrapper="wrapper.json")

        self.assertEqual((1, "INCONSISTENT"), (code, report["collectionStatus"]))
        self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
        self.assertIsNone(report["corporateWrapperSha256"])
        self.assertEqual("NOT EVALUATED", report["outsideScope"]["releaseReadiness"])
        self.assertEqual("NOT VERIFIED", report["outsideScope"]["cleanOfflineCorporateHost"])
        lanes = report["lanes"]
        self.assertEqual("PASS", lanes["msiClean"]["status"])
        self.assertEqual("PASS", lanes["msiUpgrade"]["status"])
        self.assertEqual("FAIL", lanes["corporateSyntheticPackage"]["status"])
        self.assertEqual(["Corporate summary exceeds the wrapper's 64 KiB input bound"],
                         lanes["corporateSyntheticPackage"]["reasons"])

    def test_oversized_corporate_summary_does_not_hide_wrapper_report_reuse(self):
        path = self.root / "corp.json"
        path.write_bytes(path.read_bytes().ljust(64 * 1024 + 1, b" "))
        alias = self.root / "clean-alias.json"
        os.link(self.root / "clean.json", alias)
        for wrapper in ("clean.json", alias.name):
            with self.subTest(wrapper=wrapper):
                code, report = self.run_collector(wrapper=wrapper)

                self.assertEqual((1, "INCONSISTENT"), (code, report["collectionStatus"]))
                self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
                lanes = report["lanes"]
                for key in ("msiClean", "corporateSyntheticPackage"):
                    self.assertEqual("FAIL", lanes[key]["status"])
                    self.assertIn("one report file was supplied for multiple acceptance claims", lanes[key]["reasons"])
                    self.assertNotIn("reportSha256", lanes[key])
                self.assertEqual("PASS", lanes["msiUpgrade"]["status"])

    def test_wrapper_cannot_upgrade_a_failed_or_missing_native_result(self):
        for delta in ({"status": "BLOCKED"}, {"byteIdentity": "NOT RUN"},
                      {"expectedZipSha256": "0" * 64}, {"expectedSourceCommit": "0" * 40},
                      {"failure": "must-not-echo"}, {"schemaVersion": True},
                      {"corporate": {"runId": self.offline["runId"]}}):
            with self.subTest(delta=delta):
                self.emit("wrapper.json", self.wrapper_receipt() | delta)
                code, report = self.run_collector(wrapper="wrapper.json")
                self.assertEqual(1, code)
                self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.emit("wrapper.json", self.wrapper_receipt())
        code, report = self.run_collector(wrapper="wrapper.json", corporate="absent.json")
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])

    def test_wrapper_run_id_filename_and_stages_must_match(self):
        for delta in ({"runId": self.offline["runId"][:-1] + "a"},
                      {"summaryFile": "other-summary.json"},
                      {"stages": self.offline["stages"] | {"portable_stage_lowmemory": "NOT RUN"}}):
            with self.subTest(delta=delta):
                receipt = self.wrapper_receipt()
                receipt["corporate"] |= delta
                self.emit("wrapper.json", receipt)
                code, report = self.run_collector(wrapper="wrapper.json")
                self.assertEqual(1, code)
                self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
                self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])

    def test_bad_optional_wrapper_does_not_discard_the_already_observed_summary_identity(self):
        (self.root / "malformed-wrapper.json").write_bytes(b"{")
        digest = hashlib.sha256((self.root / "corp.json").read_bytes()).hexdigest()
        for wrapper in ("missing-wrapper.json", "malformed-wrapper.json"):
            with self.subTest(wrapper=wrapper):
                code, report = self.run_collector(wrapper=wrapper, cutoff="2019-12-31T00:00:00Z")
                self.assertEqual(1, code)
                self.assertEqual("INCONSISTENT", report["collectionStatus"])
                self.assertEqual("NOT MATCHED", report["corporateWrapperReceipt"])
                self.assertIsNone(report["corporateWrapperSha256"])
                result = report["lanes"]["corporateSyntheticPackage"]
                self.assertEqual("FAIL", result["status"])
                self.assertEqual(["Corporate wrapper is missing, unreadable, reused, or malformed"],
                                 result["reasons"])
                self.assertEqual("DECLARED; MEETS CUTOFF", result["timestampEvidence"])
                self.assertEqual(digest, result["reportSha256"])
                self.assertEqual("PASS", report["lanes"]["msiClean"]["status"])
                self.assertEqual("PASS", report["lanes"]["msiUpgrade"]["status"])
                self.assertNotIn(wrapper, json.dumps(report))

    def test_wrapper_report_cannot_reuse_summary_or_be_missing_when_requested(self):
        for name in ("corp.json", "absent.json"):
            with self.subTest(name=name):
                code, report = self.run_collector(wrapper=name)
                self.assertEqual(1, code)
                self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
        code, report = self.run_collector()
        self.assertEqual(0, code)
        self.assertEqual("NOT SUPPLIED", report["corporateWrapperReceipt"])

    def test_non_json_constants_cannot_certify_selected_reports(self):
        for name, lane_key, source, value in (
            ("clean.json", "msiClean", self.clean, float("nan")),
            ("upgrade.json", "msiUpgrade", self.upgrade, float("inf")),
            ("corp.json", "corporateSyntheticPackage", self.offline, float("-inf")),
        ):
            with self.subTest(lane=lane_key):
                # Even an ignored extra field cannot make nonstandard JSON valid.
                self.emit(name, source | {"unusedCounter": value})
                code, report = self.run_collector()
                self.emit(name, source)
                self.assertEqual(1, code)
                self.assertEqual("FAIL", report["lanes"][lane_key]["status"])
                self.assertNotIn("reportSha256", report["lanes"][lane_key])
                self.assertTrue(all(result["status"] == "PASS"
                                    for key, result in report["lanes"].items() if key != lane_key))

    def test_missing_selected_report_and_duplicate_properties_do_not_pass_or_echo(self):
        code, report = self.run_collector(**{"msi-clean": "missing.json"})
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])
        clean = (self.root / "clean.json").read_text(encoding="utf-8-sig")
        (self.root / "clean.json").write_text('{"status":"must-not-echo",' + clean[1:], encoding="utf-8")
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])


if __name__ == "__main__":
    unittest.main()
