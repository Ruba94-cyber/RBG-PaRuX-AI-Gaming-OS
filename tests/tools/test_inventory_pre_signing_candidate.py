import hashlib
import importlib.util
import json
import os
import shutil
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/inventory-pre-signing-candidate.py"
REVISION = "a" * 40


class PreSigningInventoryTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        (self.root / "artifacts").mkdir()
        (self.root / "receipts").mkdir()
        self.plan_path = self.root / "plan.json"
        self.artifacts = {}
        self.plan = {"schemaVersion": 1, "sourceCommit": REVISION, "artifacts": self.artifacts}
        for kind, filename in (("windows-msi", "test.msi"), ("corporate-portable", "test.zip"),
                               ("android-apk", "test.apk")):
            artifact_path = f"artifacts/{filename}"
            artifact_bytes = (kind.encode() + b"\0") * 160_000
            (self.root / artifact_path).write_bytes(artifact_bytes)
            receipt_path = f"receipts/{kind}.json"
            self.artifacts[kind] = {"path": artifact_path, "receipt": receipt_path}
            receipt = {"schemaVersion": 1, "kind": kind, "fileName": filename, "sourceCommit": REVISION,
                       "sizeBytes": len(artifact_bytes), "sha256": hashlib.sha256(artifact_bytes).hexdigest()}
            if kind == "android-apk":
                for key in ("schemaVersion", "kind", "fileName"):
                    del receipt[key]
                receipt.update(apk=filename, scope="unsigned technical APK only",
                               signature="unsigned", pairedDeviceAcceptance="NOT RUN")
            (self.root / receipt_path).write_text(json.dumps(receipt), encoding="utf-8")

    def invoke(self, plan_text=None, *, rehash_artifacts=False, expected_source_commit=None):
        self.plan_path.write_text(json.dumps(self.plan) if plan_text is None else plan_text, encoding="utf-8")
        arguments = [sys.executable, "-B", str(SCRIPT), str(self.plan_path)]
        if rehash_artifacts:
            arguments.append("--rehash-artifacts")
        if expected_source_commit is not None:
            arguments.extend(("--expected-source-commit", expected_source_commit))
        run = subprocess.run(arguments, capture_output=True, text=True, timeout=10)
        self.assertEqual("", run.stderr)
        return run.returncode, json.loads(run.stdout), run.stdout

    def test_inventory_is_deterministic_but_does_not_verify_formats_or_signatures(self):
        code, result, output = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("RECEIPTS MATCHED", result["inventoryStatus"])
        for artifact in result["artifacts"]:
            self.assertEqual("MATCHED SUPPLIED RECEIPT", artifact["receiptBinding"])
            self.assertGreater(artifact["sizeBytes"], 1024 * 1024)
            self.assertEqual(64, len(artifact["sha256"]))
            self.assertEqual(64, len(artifact["receiptSha256"]))
        self.assertEqual("NOT VERIFIED", result["signatures"])
        self.assertEqual("NOT VERIFIED", result["releaseReadiness"])
        self.assertEqual("NOT VERIFIED", result["artifactFormats"])
        self.assertEqual("NOT VERIFIED", result["nativeAcceptance"])
        self.plan["artifacts"] = dict(reversed(list(self.artifacts.items())))
        self.assertEqual(output, self.invoke()[2])

    def rebuild_fixture(self):
        other = self.root / "rebuild"
        other.mkdir()
        shutil.copytree(self.root / "artifacts", other / "artifacts")
        shutil.copytree(self.root / "receipts", other / "receipts")
        self.plan_path.write_text(json.dumps(self.plan), encoding="utf-8")
        (other / "plan.json").write_text(json.dumps(self.plan), encoding="utf-8")
        return other

    def compare_cli(self, other_plan, *options):
        run = subprocess.run([sys.executable, "-B", str(SCRIPT), str(self.plan_path),
                              "--compare-rebuild", str(other_plan), *options],
                             capture_output=True, text=True, timeout=10)
        self.assertEqual("", run.stderr)
        return run.returncode, json.loads(run.stdout), run.stdout

    def test_inventory_matches_a_reviewed_commit_without_attesting_build_origin(self):
        code, result, _ = self.invoke(expected_source_commit=REVISION)
        self.assertEqual(0, code)
        self.assertEqual(REVISION, result["expectedSourceCommit"])
        self.assertEqual("RECEIPTS MATCHED", result["inventoryStatus"])
        self.assertEqual("NOT VERIFIED", result["releaseReadiness"])

        code, result, raw = self.invoke(expected_source_commit="b" * 40)
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", result["inventoryStatus"])
        self.assertNotIn("artifacts", result)
        self.assertNotIn(str(self.root), raw)
        self.assertNotIn(REVISION, raw)

        code, result, _ = self.invoke(expected_source_commit="A" * 40)
        self.assertEqual(2, code)
        self.assertEqual("INVALID", result["inventoryStatus"])

    def test_matching_assets_from_the_wrong_source_do_not_pass_reviewed_comparison(self):
        other = self.rebuild_fixture()
        code, result, _ = self.compare_cli(other / "plan.json", "--expected-source-commit", "b" * 40)
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", result["comparisonStatus"])
        self.assertNotIn("artifacts", result)
        code, result, _ = self.compare_cli(other / "plan.json", "--expected-source-commit", REVISION)
        self.assertEqual(0, code)
        self.assertEqual(REVISION, result["expectedSourceCommit"])
        self.assertEqual("MATCHED BYTES", result["comparisonStatus"])
        self.assertEqual("NOT VERIFIED", result["independentBuildOrigin"])

    def test_wrong_rebuild_source_is_refused_before_reading_any_rebuild_artifact(self):
        other = self.rebuild_fixture()
        rebuild_plan = other / "plan.json"
        rebuild_plan.write_text(json.dumps(self.plan | {"sourceCommit": "b" * 40}), encoding="utf-8")
        spec = importlib.util.spec_from_file_location("pre_signing_inventory", SCRIPT)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        measure = module.measure
        touched = []

        def observe(path, *args, **kwargs):
            if other in path.parents:
                touched.append(path)
            return measure(path, *args, **kwargs)

        with patch.object(module, "measure", side_effect=observe):
            with self.assertRaises(module.SourceCommitMismatch):
                module.compare_rebuilds(self.plan_path, rebuild_plan, expected_source_commit=REVISION)
        self.assertEqual([rebuild_plan], touched)

    def test_compare_matches_exact_bytes_not_build_origin_or_native_acceptance(self):
        other = self.rebuild_fixture()
        code, result, raw = self.compare_cli(other / "plan.json", "--rehash-artifacts")
        self.assertEqual(0, code)
        self.assertEqual("MATCHED BYTES", result["comparisonStatus"])
        self.assertEqual("CONTENT HASH", result["artifactRecheck"])
        self.assertEqual(REVISION, result["sourceCommit"])
        self.assertEqual(["MATCHING BYTES"] * 3, [row["comparison"] for row in result["artifacts"]])
        self.assertTrue(all(row["candidate"] == row["rebuild"] for row in result["artifacts"]))
        self.assertNotIn(str(self.root), raw)
        for field in ("independentBuildOrigin", "signatures", "nativeAcceptance", "artifactFormats", "releaseReadiness"):
            self.assertEqual("NOT VERIFIED", result[field])

    def test_compare_detects_real_byte_difference_even_with_matching_rebuild_receipt(self):
        other = self.rebuild_fixture()
        kind = "windows-msi"
        artifact = other / self.artifacts[kind]["path"]
        body = artifact.read_bytes()
        body = bytes([body[0] ^ 1]) + body[1:]
        artifact.write_bytes(body)
        receipt_path = other / self.artifacts[kind]["receipt"]
        receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
        receipt["sha256"] = hashlib.sha256(body).hexdigest()
        receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
        code, report, _ = self.compare_cli(other / "plan.json")
        self.assertEqual(1, code)
        self.assertEqual("MISMATCHED BYTES", report["comparisonStatus"])
        first, *others = report["artifacts"]
        self.assertEqual("DIFFERENT BYTES", first["comparison"])
        self.assertEqual(first["candidate"]["sizeBytes"], first["rebuild"]["sizeBytes"])
        self.assertNotEqual(first["candidate"]["sha256"], first["rebuild"]["sha256"])
        self.assertTrue(all(entry["comparison"] == "MATCHING BYTES" for entry in others))

    def test_compare_blocks_shared_physical_artifact_and_receipt_lanes(self):
        other = self.rebuild_fixture()
        for kind, field in (("windows-msi", "path"), ("corporate-portable", "receipt")):
            name = self.artifacts[kind][field]
            member = other / name
            member.unlink()
            try:
                os.link(self.root / name, member)
            except OSError:
                self.skipTest("hard links unavailable in test filesystem")
        code, report, _ = self.compare_cli(other / "plan.json")
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["comparisonStatus"])
        for entry in report["artifacts"][:2]:
            self.assertEqual("NOT COMPARED", entry["comparison"])
            self.assertIn("candidate and rebuild reuse a physical input file", entry["blockers"])
        self.assertEqual("MATCHING BYTES", report["artifacts"][2]["comparison"])

    def test_compare_refuses_reusing_the_same_plan(self):
        self.rebuild_fixture()
        code, report, _ = self.compare_cli(self.plan_path)
        self.assertEqual(2, code)
        self.assertEqual("INVALID", report["comparisonStatus"])
        self.assertIn("physically distinct plan", report["error"])

    def test_compare_refuses_different_claimed_revisions_even_with_equal_bytes(self):
        other = self.rebuild_fixture()
        revision = "b" * 40
        second_plan = other / "plan.json"
        second_plan.write_text(json.dumps({**self.plan, "sourceCommit": revision}), encoding="utf-8")
        for entry in self.artifacts.values():
            path = other / entry["receipt"]
            receipt = json.loads(path.read_text(encoding="utf-8"))
            receipt["sourceCommit"] = revision
            path.write_text(json.dumps(receipt), encoding="utf-8")
        code, result, _ = self.compare_cli(second_plan)
        self.assertEqual(1, code)
        self.assertIsNone(result["sourceCommit"])
        self.assertTrue(all(row["comparison"] == "NOT COMPARED" and
                            row["blockers"] == ["declared source commits do not match"] for row in result["artifacts"]))

    def test_compare_does_not_promote_a_lane_with_a_missing_receipt(self):
        other = self.rebuild_fixture()
        (other / self.artifacts["android-apk"]["receipt"]).unlink()
        code, result, _ = self.compare_cli(other / "plan.json")
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", result["comparisonStatus"])
        self.assertEqual(["MATCHING BYTES", "MATCHING BYTES", "NOT COMPARED"],
                         [row["comparison"] for row in result["artifacts"]])
        self.assertIn("rebuild inventory did not match its supplied receipt", result["artifacts"][2]["blockers"])

    def test_compare_rechecks_first_artifact_after_final_second_plan_content_read(self):
        other = self.rebuild_fixture()
        spec = importlib.util.spec_from_file_location("pre_signing_inventory", SCRIPT)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        measure = module.measure
        second_plan = other / "plan.json"
        artifact = self.root / self.artifacts["windows-msi"]["path"]
        count = 0

        def change_during_second_plan_read(path, *args, **kwargs):
            nonlocal count
            result = measure(path, *args, **kwargs)
            if path == second_plan:
                count += 1
                if count == 2:
                    replacement = artifact.with_suffix(".replacement")
                    old = artifact.read_bytes()
                    replacement.write_bytes(old[:-1] + bytes([old[-1] ^ 1]))
                    replacement.replace(artifact)
            return result

        with patch.object(module, "measure", side_effect=change_during_second_plan_read):
            result = module.compare_rebuilds(self.plan_path, second_plan, rehash_artifacts=True)
        self.assertEqual(2, count)
        self.assertEqual("BLOCKED", result["comparisonStatus"])
        self.assertEqual("NOT COMPARED", result["artifacts"][0]["comparison"])
        self.assertIn("candidate input changed before comparison completed", result["artifacts"][0]["blockers"])
        self.assertTrue(all(row["comparison"] == "MATCHING BYTES" for row in result["artifacts"][1:]))

    def inventory_with_late_replacement(self, target, *, same_size_and_timestamps=False, rehash_artifacts=False):
        self.plan_path.write_text(json.dumps(self.plan), encoding="utf-8")
        spec = importlib.util.spec_from_file_location("pre_signing_inventory", SCRIPT)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        android_receipt = self.root / self.artifacts["android-apk"]["receipt"]
        measure = module.measure

        changed = False

        def measure_and_replace(path, *args, **kwargs):
            nonlocal changed
            result = measure(path, *args, **kwargs)
            if path == android_receipt and not changed:
                changed = True
                raw = target.read_bytes()
                if same_size_and_timestamps:
                    stamp = target.stat()
                    # Keep valid JSON and the same inode, size and mtime.
                    if target == self.plan_path:
                        replacement = raw.replace(REVISION.encode(), b"b" * 40, 1)
                    elif target.suffix == ".json":
                        replacement = raw.replace(b'"sizeBytes"', b'"sizebytes"', 1)
                    else:
                        replacement = raw[:-1] + bytes([raw[-1] ^ 1])
                    self.assertNotEqual(raw, replacement)
                    self.assertEqual(len(raw), len(replacement))
                    target.write_bytes(replacement)
                    os.utime(target, ns=(stamp.st_atime_ns, stamp.st_mtime_ns))
                else:
                    staged = target.with_name(target.name + ".new")
                    staged.write_bytes(raw[:-1] + bytes([raw[-1] ^ 1]))
                    staged.replace(target)
            return result

        fingerprint = module.fingerprint

        def stable_creation_time(metadata):
            stamp = fingerprint(metadata)
            return (*stamp[:-1], 0)  # Model a filesystem without a visible change-time signal.

        with patch.object(module, "measure", side_effect=measure_and_replace):
            if same_size_and_timestamps:
                with patch.object(module, "fingerprint", side_effect=stable_creation_time):
                    return module.inventory(self.plan_path, rehash_artifacts=rehash_artifacts)
            return module.inventory(self.plan_path, rehash_artifacts=rehash_artifacts)

    def test_last_plan_read_cannot_hide_a_late_artifact_or_receipt_replacement(self):
        for lane in ("path", "receipt"):
            with self.subTest(lane=lane):
                self.plan_path.write_text(json.dumps(self.plan), encoding="utf-8")
                spec = importlib.util.spec_from_file_location("pre_signing_inventory", SCRIPT)
                module = importlib.util.module_from_spec(spec)
                spec.loader.exec_module(module)
                target = self.root / self.artifacts["windows-msi"][lane]
                original = target.read_bytes()
                measure = module.measure
                plan_reads = 0

                def replace_during_final_plan_read(path, *args, **kwargs):
                    nonlocal plan_reads
                    if path == self.plan_path:
                        plan_reads += 1
                        if plan_reads == 2:
                            staged = target.with_name(target.name + ".new")
                            staged.write_bytes(original + b"\n")
                            staged.replace(target)
                    return measure(path, *args, **kwargs)

                try:
                    with patch.object(module, "measure", side_effect=replace_during_final_plan_read):
                        result = module.inventory(self.plan_path)
                    self.assertEqual(2, plan_reads)
                    self.assertEqual("BLOCKED", result["inventoryStatus"])
                    msi, corporate, android = result["artifacts"]
                    self.assertEqual("NOT VERIFIED", msi["receiptBinding"])
                    reason = "artifact" if lane == "path" else "receipt"
                    self.assertEqual([f"{reason} changed before inventory completed"], msi["blockers"])
                    self.assertNotIn("sha256" if lane == "path" else "receiptSha256", msi)
                    self.assertEqual("MATCHED SUPPLIED RECEIPT", corporate["receiptBinding"])
                    self.assertEqual("MATCHED SUPPLIED RECEIPT", android["receiptBinding"])
                finally:
                    target.write_bytes(original)

    def test_replacing_previously_hashed_artifact_revokes_the_match(self):
        target = self.root / self.artifacts["windows-msi"]["path"]
        result = self.inventory_with_late_replacement(target)
        self.assertEqual("BLOCKED", result["inventoryStatus"])
        msi, corporate, android = result["artifacts"]
        self.assertEqual("NOT VERIFIED", msi["receiptBinding"])
        self.assertEqual(["artifact changed before inventory completed"], msi["blockers"])
        self.assertNotIn("sha256", msi)
        self.assertEqual("MATCHED SUPPLIED RECEIPT", corporate["receiptBinding"])
        self.assertEqual("MATCHED SUPPLIED RECEIPT", android["receiptBinding"])

    def test_rehash_flag_checks_unchanged_bytes_without_certifying_signing_or_formats(self):
        code, result, _ = self.invoke(rehash_artifacts=True)
        self.assertEqual(0, code)
        self.assertEqual("CONTENT HASH", result["artifactRecheck"])
        self.assertEqual("RECEIPTS MATCHED", result["inventoryStatus"])
        for field in ("signatures", "artifactFormats", "nativeAcceptance", "releaseReadiness"):
            self.assertEqual("NOT VERIFIED", result[field])

    def test_observed_same_metadata_artifact_drift_requires_opt_in_rehash(self):
        target = self.root / self.artifacts["windows-msi"]["path"]
        result = self.inventory_with_late_replacement(target, same_size_and_timestamps=True)
        self.assertEqual("METADATA ONLY", result["artifactRecheck"])
        self.assertEqual("RECEIPTS MATCHED", result["inventoryStatus"])
        # The fixture flips exactly one byte. Restore it for an independent read.
        raw = target.read_bytes()
        target.write_bytes(raw[:-1] + bytes([raw[-1] ^ 1]))

        result = self.inventory_with_late_replacement(target, same_size_and_timestamps=True, rehash_artifacts=True)
        self.assertEqual("CONTENT HASH", result["artifactRecheck"])
        self.assertEqual("BLOCKED", result["inventoryStatus"])
        msi, corporate, android = result["artifacts"]
        self.assertEqual(["artifact changed before inventory completed"], msi["blockers"])
        self.assertEqual("NOT VERIFIED", msi["receiptBinding"])
        self.assertNotIn("sha256", msi)
        self.assertEqual("MATCHED SUPPLIED RECEIPT", corporate["receiptBinding"])
        self.assertEqual("MATCHED SUPPLIED RECEIPT", android["receiptBinding"])
        self.assertEqual("NOT VERIFIED", result["nativeAcceptance"])

    def test_replacing_previously_read_receipt_revokes_the_match(self):
        target = self.root / self.artifacts["corporate-portable"]["receipt"]
        result = self.inventory_with_late_replacement(target)
        self.assertEqual("BLOCKED", result["inventoryStatus"])
        corporate = result["artifacts"][1]
        self.assertEqual("NOT VERIFIED", corporate["receiptBinding"])
        self.assertEqual(["receipt changed before inventory completed"], corporate["blockers"])
        self.assertNotIn("receiptSha256", corporate)
        self.assertIn("sha256", corporate)

    def test_replacing_the_plan_after_acceptance_invalidates_the_entire_report(self):
        with self.assertRaisesRegex(ValueError, "input plan changed"):
            self.inventory_with_late_replacement(self.plan_path)

    def test_in_place_receipt_change_without_metadata_drift_is_not_credited(self):
        target = self.root / self.artifacts["corporate-portable"]["receipt"]
        result = self.inventory_with_late_replacement(target, same_size_and_timestamps=True)
        self.assertEqual("BLOCKED", result["inventoryStatus"])
        msi, corporate, android = result["artifacts"]
        self.assertEqual("NOT VERIFIED", corporate["receiptBinding"])
        self.assertEqual(["receipt changed before inventory completed"], corporate["blockers"])
        self.assertNotIn("receiptSha256", corporate)
        self.assertEqual("MATCHED SUPPLIED RECEIPT", msi["receiptBinding"])
        self.assertEqual("MATCHED SUPPLIED RECEIPT", android["receiptBinding"])

    def test_in_place_plan_change_without_metadata_drift_invalidates_report(self):
        with self.assertRaisesRegex(ValueError, "input plan changed"):
            self.inventory_with_late_replacement(self.plan_path, same_size_and_timestamps=True)

    def test_absent_distributions_receipts_and_files_are_blockers(self):
        del self.artifacts["windows-msi"]
        del self.artifacts["corporate-portable"]["receipt"]
        (self.root / self.artifacts["android-apk"]["path"]).unlink()
        code, result, _ = self.invoke()
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", result["inventoryStatus"])
        self.assertEqual([["artifact input missing"], ["receipt missing"], ["artifact missing or unreadable"]],
                         [artifact["blockers"] for artifact in result["artifacts"]])
        self.assertIn("sha256", result["artifacts"][1])

    def test_stale_source_and_changed_bytes_and_false_unsigned_label_fail(self):
        self.plan["sourceCommit"] = "b" * 40
        code, result, _ = self.invoke()
        self.assertEqual(1, code)
        self.assertTrue(all("does not match" in item["blockers"][0] for item in result["artifacts"]))
        self.plan["sourceCommit"] = REVISION
        dest = self.root / self.artifacts["windows-msi"]["path"]
        with dest.open("r+b") as msifile:
            msifile.write(b"A")  # Same length, different hash.
        apk_receipt = self.root / self.artifacts["android-apk"]["receipt"]
        data = json.loads(apk_receipt.read_text(encoding="utf-8"))
        data["signature"] = "signed"
        apk_receipt.write_text(json.dumps(data), encoding="utf-8")
        code, result, _ = self.invoke()
        self.assertEqual(1, code)
        self.assertIn("does not match", result["artifacts"][0]["blockers"][0])
        self.assertIn("not from the unsigned", result["artifacts"][2]["blockers"][0])

    def test_invalid_relative_paths_and_wrong_extensions_fail(self):
        for path in ("../escape.msi", "artifacts//test.msi", "artifacts/test.zip", "artifacts\\test.msi",
                     "artifacts/CON.msi", "C:/artifacts/test.msi", "./artifacts/test.msi"):
            with self.subTest(path=path):
                self.artifacts["windows-msi"]["path"] = path
                code, result, _ = self.invoke()
                self.assertEqual(1, code)
                self.assertIn("invalid relative", result["artifacts"][0]["blockers"][0])

    def test_receipt_path_alias_revokes_first_and_later_claims_only(self):
        self.artifacts["android-apk"]["receipt"] = self.artifacts["windows-msi"]["receipt"]
        code, result, _ = self.invoke()
        self.assertEqual(1, code)
        msi, corporate, android = result["artifacts"]
        for affected in (msi, android):
            self.assertEqual("NOT VERIFIED", affected["receiptBinding"])
            self.assertEqual(["reused input path"], affected["blockers"])
        self.assertEqual("MATCHED SUPPLIED RECEIPT", corporate["receiptBinding"])
        self.assertEqual([], corporate["blockers"])

    def test_byte_identical_independent_files_revoke_all_duplicate_distributions_only(self):
        archive = self.root / self.artifacts["corporate-portable"]["path"]
        archive.write_bytes((self.root / self.artifacts["windows-msi"]["path"]).read_bytes())
        code, result, _ = self.invoke()
        self.assertEqual(1, code)
        msi, corporate, android = result["artifacts"]
        for affected in (msi, corporate):
            self.assertEqual("NOT VERIFIED", affected["receiptBinding"])
            self.assertEqual(["reused artifact bytes"], affected["blockers"])
        self.assertEqual("MATCHED SUPPLIED RECEIPT", android["receiptBinding"])
        self.assertEqual([], android["blockers"])

    def test_three_byte_identical_artifacts_get_no_first_reader_credit(self):
        msi = self.root / self.artifacts["windows-msi"]["path"]
        for kind in ("corporate-portable", "android-apk"):
            (self.root / self.artifacts[kind]["path"]).write_bytes(msi.read_bytes())
        code, result, original_order = self.invoke()
        self.assertEqual(1, code)
        for affected in result["artifacts"]:
            self.assertEqual("NOT VERIFIED", affected["receiptBinding"])
            self.assertEqual(["reused artifact bytes"], affected["blockers"])
        self.plan["artifacts"] = dict(reversed(list(self.artifacts.items())))
        self.assertEqual(original_order, self.invoke()[2])

    def test_a_copy_cannot_escape_an_artifact_already_reused_as_a_receipt_inode(self):
        msi_receipt = self.root / self.artifacts["windows-msi"]["receipt"]
        archive = self.root / self.artifacts["corporate-portable"]["path"]
        archive.unlink()
        os.link(msi_receipt, archive)
        apk = self.root / self.artifacts["android-apk"]["path"]
        data = msi_receipt.read_bytes()
        apk.write_bytes(data)
        receipt_path = self.root / self.artifacts["android-apk"]["receipt"]
        receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
        receipt.update(sizeBytes=len(data), sha256=hashlib.sha256(data).hexdigest())
        receipt_path.write_text(json.dumps(receipt), encoding="utf-8")

        code, result, _ = self.invoke()
        self.assertEqual(1, code)
        msi, corporate, android = result["artifacts"]
        for affected in (msi, corporate, android):
            self.assertEqual("NOT VERIFIED", affected["receiptBinding"])
        self.assertIn("reused physical input file", msi["blockers"])
        self.assertIn("reused physical input file", corporate["blockers"])
        self.assertIn("reused artifact bytes", corporate["blockers"])
        self.assertEqual(["reused artifact bytes"], android["blockers"])

    def test_linked_path_and_hard_link_are_rejected(self):
        msi = self.root / self.artifacts["windows-msi"]["path"]
        alias = self.root / "artifacts/link.msi"
        try:
            alias.symlink_to(msi)
        except (OSError, NotImplementedError):
            self.skipTest("symlinks are unavailable")
        self.artifacts["windows-msi"]["path"] = "artifacts/link.msi"
        code, result, _ = self.invoke()
        self.assertEqual(1, code)
        self.assertEqual(["linked input is not allowed"], result["artifacts"][0]["blockers"])
        self.artifacts["windows-msi"]["path"] = "artifacts/test.msi"
        archive = self.root / self.artifacts["corporate-portable"]["path"]
        archive.unlink()
        os.link(msi, archive)
        code, result, _ = self.invoke()
        self.assertEqual(1, code)
        msi_row, corporate, android = result["artifacts"]
        for affected in (msi_row, corporate):
            self.assertEqual("NOT VERIFIED", affected["receiptBinding"])
            self.assertEqual(["reused physical input file", "reused artifact bytes"], affected["blockers"])
        self.assertEqual("MATCHED SUPPLIED RECEIPT", android["receiptBinding"])

    def test_deferred_windows_plan_ancestor_receipt_and_artifact_are_never_opened(self):
        from types import SimpleNamespace
        self.plan_path.write_text(json.dumps(self.plan), encoding="utf-8")
        spec = importlib.util.spec_from_file_location("pre_signing_inventory", SCRIPT)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        original_lstat, original_open = Path.lstat, Path.open
        msi = self.root / "artifacts/test.msi"
        receipt = self.root / "receipts/windows-msi.json"

        for flags in (0x1000, 0x40000, 0x400000):
            for target in (self.root, self.plan_path, self.root / "artifacts", msi, receipt):
                with self.subTest(flags=flags, target=target.name):
                    opened = []

                    def observe(path, *args, **kwargs):
                        actual = original_lstat(path, *args, **kwargs)
                        if path != target:
                            return actual
                        fields = ("st_mode", "st_dev", "st_ino", "st_size", "st_mtime_ns", "st_ctime_ns")
                        return SimpleNamespace(**{key: getattr(actual, key) for key in fields},
                                               st_file_attributes=flags)

                    def record_open(path, *args, **kwargs):
                        opened.append(path)
                        return original_open(path, *args, **kwargs)

                    with patch.object(Path, "lstat", observe), patch.object(Path, "open", record_open):
                        if target in (self.root, self.plan_path):
                            with self.assertRaisesRegex(module.InvalidInput, "deferred input plan"):
                                module.inventory(self.plan_path)
                        else:
                            result = module.inventory(self.plan_path)
                            self.assertEqual("NOT VERIFIED", result["artifacts"][0]["receiptBinding"])
                            self.assertIn("deferred input is not allowed", result["artifacts"][0]["blockers"])
                    self.assertNotIn(target, opened)
                    if target in (self.root, self.plan_path):
                        self.assertEqual([], opened)
                    if target == self.root / "artifacts":
                        self.assertNotIn(msi, opened)

    def test_duplicate_keys_and_unsupported_distribution_are_invalid(self):
        code, result, _ = self.invoke('{"schemaVersion":1,"schemaVersion":1}')
        self.assertEqual((2, {"inventoryStatus": "INVALID", "error": "duplicate JSON property"}), (code, result))
        self.artifacts["windows-portable"] = {}
        code, result, _ = self.invoke()
        self.assertEqual(2, code)
        self.assertIn("unsupported distribution", result["error"])


if __name__ == "__main__":
    unittest.main()
