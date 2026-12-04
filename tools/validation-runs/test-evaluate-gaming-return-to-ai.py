#!/usr/bin/env python3
"""Inert, local-only tests; no Core/Windows/driver/credential calls."""
import contextlib
from hashlib import sha256
import importlib.util
import io
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("receipt_evaluator", Path(__file__).with_name("evaluate-gaming-return-to-ai.py"))
evaluator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(evaluator)
SOURCE, ARTIFACT, MODEL, ADAPTER = "a" * 40, "b" * 64, "c" * 64, "d" * 64


def fixture():
    return {
        "schemaVersion": 1, "sourceCommit": SOURCE, "artifactSha256": ARTIFACT, "edition": "standard",
        "gpuMode": "discrete", "modelSha256": MODEL,
        "vram": {
            "settleMs": 2000, "toleranceMib": 100,
            "samples": [
                {"phase": phase, "adapterId": ADAPTER, "driverClass": "nvidia-wddm",
                 "at": at, "usedMib": used, "totalMib": 8192}
                for phase, at, used in (("baseline", 2000, 500), ("loaded", 4000, 3500), ("settled", 7500, 580))
            ]},
        "transition": {"activeAt": 5100, "oldExit": "exited", "oldExitObservedAt": 5000, "returnAt": 8500,
                       "stopBoundary": "confirmed", "clearedAt": 9500, "clearState": "cleared"},
        "oldRuntime": {"pid": 10, "birthAt": 2500, "observedAt": 3900, "modelSha256": MODEL},
        "newRuntime": {"pid": 11, "birthAt": 9100, "observedAt": 9600, "modelSha256": MODEL},
        "challenge": {"pid": 11, "birthAt": 9100, "observedAt": 9800, "modelSha256": MODEL,
                      "transport": "local", "outcome": "success"},
    }


class EvaluationTests(unittest.TestCase):
    def evaluation(self, receipt, status):
        result = evaluator.evaluate(receipt, SOURCE, ARTIFACT)
        self.assertEqual(status, result["status"])
        self.assertIs(result["nativeAcceptanceVerified"], False)
        self.assertEqual({"sourceCommit": SOURCE, "artifactSha256": ARTIFACT}, result["expectedCandidate"])
        return result["checks"]

    def test_complete_inert_fixture_is_not_a_native_pass(self):
        checks = self.evaluation(fixture(), "STRUCTURALLY ADMISSIBLE")
        self.assertEqual({"CONSISTENT"}, {check["status"] for check in checks.values()})

    def test_binding_uses_independently_supplied_exact_commit_and_hash(self):
        for field, mismatched in (("sourceCommit", "d" * 40), ("artifactSha256", "e" * 64)):
            with self.subTest(field=field):
                receipt = fixture()
                receipt[field] = mismatched
                checks = self.evaluation(receipt, "FAIL")
                self.assertEqual("FAIL", checks["binding"]["status"])
                self.assertEqual("candidate-not-bound", checks["transition"]["code"])

    def test_absent_and_unknown_evidence_never_counts_as_success(self):
        empty = {key: fixture()[key] for key in ("schemaVersion", "sourceCommit", "artifactSha256", "edition")}
        self.assertEqual("NOT RUN", self.evaluation(empty, "NOT RUN")["challenge"]["status"])
        for missing in ("oldRuntime", "challenge", "transition", "vram", "modelSha256"):
            with self.subTest(missing=missing):
                receipt = fixture()
                del receipt[missing]
                self.evaluation(receipt, "BLOCKED")
        for mode in ("uma", "cpu", "unknown"):
            receipt = fixture()
            receipt["gpuMode"] = mode
            self.assertEqual("BLOCKED", self.evaluation(receipt, "BLOCKED")["vram"]["status"])
        receipt = fixture()
        receipt["challenge"]["outcome"] = "unknown"
        self.assertEqual("BLOCKED", self.evaluation(receipt, "BLOCKED")["challenge"]["status"])
        receipt = fixture()
        receipt["transition"]["oldExit"] = "unknown"
        self.assertEqual("BLOCKED", self.evaluation(receipt, "BLOCKED")["transition"]["status"])

    def test_vram_checks_reject_inconsistent_adapter_or_timing_or_amount(self):
        for index, field, value, code in (
                (2, "phase", "loaded", "sample-phase-order"),
                (2, "adapterId", "e" * 64, "adapter-or-driver-mismatch"),
                (2, "driverClass", "nvidia-tcc", "adapter-or-driver-mismatch"),
                (2, "usedMib", 800, "settled-vram-outside-tolerance"),
                (2, "usedMib", 8193, "invalid-vram-reading"),
                (2, "at", 7000, "settling-window-contradicted"),
                (2, "at", 3000, "sample-time-order")):
            with self.subTest(field=field, code=code):
                receipt = fixture()
                receipt["vram"]["samples"][index][field] = value
                self.assertEqual(code, self.evaluation(receipt, "FAIL")["vram"]["code"])
        receipt = fixture()
        receipt["vram"]["samples"][1]["usedMib"] = 600
        self.assertEqual("BLOCKED", self.evaluation(receipt, "BLOCKED")["vram"]["status"])

    def test_negative_transition_and_wrong_runtime_or_model_fail(self):
        for key, field, value, check_name in (
                ("transition", "oldExit", "running", "transition"),
                ("transition", "returnAt", 9800, "transition"),
                ("transition", "stopBoundary", "failed", "transition"),
                ("newRuntime", "modelSha256", "e" * 64, "runtime"),
                ("newRuntime", "birthAt", 8000, "runtime"),
                ("challenge", "pid", 12, "challenge"),
                ("challenge", "modelSha256", "e" * 64, "challenge"),
                ("challenge", "transport", "nonlocal", "challenge"),
                ("challenge", "outcome", "failed", "challenge")):
            with self.subTest(key=key, field=field):
                receipt = fixture()
                receipt[key][field] = value
                self.assertEqual("FAIL", self.evaluation(receipt, "FAIL")[check_name]["status"])
        receipt = fixture()
        # PID reuse is only meaningful in conjunction with a distinct positive creation time.
        receipt["newRuntime"]["pid"] = receipt["challenge"]["pid"] = receipt["oldRuntime"]["pid"]
        self.evaluation(receipt, "STRUCTURALLY ADMISSIBLE")
        receipt["newRuntime"]["birthAt"] = receipt["challenge"]["birthAt"] = receipt["oldRuntime"]["birthAt"]
        self.assertEqual("FAIL", self.evaluation(receipt, "FAIL")["runtime"]["status"])

    def test_exact_types_unknown_keys_and_nonbounded_values_reject(self):
        for key, value in (("schemaVersion", True), ("schemaVersion", 2), ("modelSha256", "x" * 64),
                           ("edition", "corporate"), ("unknown", {}), ("oldRuntime", None)):
            with self.subTest(key=key):
                receipt = fixture()
                receipt[key] = value
                with self.assertRaises(evaluator.Rejected):
                    evaluator.evaluate(receipt, SOURCE, ARTIFACT)
        for key, value in (("usedMib", -1), ("usedMib", True), ("at", 42.0), ("totalMib", 10**9)):
            receipt = fixture()
            receipt["vram"]["samples"][0][key] = value
            with self.assertRaises(evaluator.Rejected):
                evaluator.evaluate(receipt, SOURCE, ARTIFACT)


class FileTests(unittest.TestCase):
    def cli(self, path, source=SOURCE, artifact=ARTIFACT):
        with contextlib.redirect_stdout(io.StringIO()) as buf:
            code = evaluator.main([str(path), "--expected-source-commit", source, "--expected-artifact-sha256", artifact])
        report = json.loads(buf.getvalue())
        self.assertIs(report["nativeAcceptanceVerified"], False)
        return code, report

    @unittest.skipUnless(os.name == "posix", "This fixture creates a POSIX symbolic link.")
    def test_link_is_refused_even_when_it_points_to_a_structurally_admissible_fixture(self):
        with tempfile.TemporaryDirectory() as root:
            src = Path(root) / "good.json"
            src.write_text(json.dumps(fixture()), encoding="utf-8")
            link = Path(root) / "linked.json"
            link.symlink_to(src)
            code, report = self.cli(link)
            self.assertEqual(2, code)
            self.assertEqual("not-regular-file", report["checks"]["receipt"]["code"])
            self.assertNotIn(link.name, json.dumps(report))

    def test_admission_reports_digest_of_the_exact_input(self):
        with tempfile.TemporaryDirectory() as root:
            receipt = Path(root) / "receipt.json"
            payload = json.dumps(fixture()).encode()
            receipt.write_bytes(payload)
            code, report = self.cli(receipt)
        self.assertEqual(0, code)
        self.assertEqual(sha256(payload).hexdigest(), report["receiptSha256"])

    @unittest.skipUnless(os.name == "posix", "Fixture edits a file while its read handle is open.")
    def test_change_during_read_rejects_even_when_captured_bytes_are_valid(self):
        real_fdopen = os.fdopen
        for change in ("same-file", "replace"):
            with self.subTest(change=change), tempfile.TemporaryDirectory() as root:
                receipt = Path(root) / "receipt.json"
                payload = json.dumps(fixture()).encode()
                receipt.write_bytes(payload)

                @contextlib.contextmanager
                def intervening_read(fd, mode):
                    with real_fdopen(fd, mode) as stream:
                        class Reading:
                            def fileno(self):
                                return stream.fileno()

                            def read(self, length):
                                data = stream.read(length)
                                if change == "same-file":
                                    with receipt.open("ab") as writer:
                                        writer.write(b" ")
                                else:
                                    replacement = receipt.with_suffix(".new")
                                    replacement.write_bytes(payload)
                                    replacement.replace(receipt)
                                return data

                        yield Reading()

                with patch.object(evaluator.os, "fdopen", intervening_read):
                    code, report = self.cli(receipt)
                self.assertEqual(2, code)
                self.assertEqual("receipt-changed", report["checks"]["receipt"]["code"])
                self.assertNotIn("receiptSha256", report)

    def test_local_file_cli_and_sanitized_rejections(self):
        with tempfile.TemporaryDirectory() as root:
            receipt = Path(root) / "private fixture-name.json"
            receipt.write_text(json.dumps(fixture()), encoding="utf-8")
            self.assertEqual(0, self.cli(receipt)[0])
            self.assertEqual(1, self.cli(receipt, artifact="e" * 64)[0])
            code, report = self.cli(receipt, source="not-a-commit")
            self.assertEqual(2, code)
            self.assertIsNone(report["expectedCandidate"])

            for payload, expected in (
                    (b'{"duplicate": 1, "duplicate": 2}', "duplicate-key"),
                    (b'{"value":NaN}', "invalid-json-number"),
                    (b'{' + b'*', "invalid-json"),
                    (b'\x80', "invalid-json"),
                    (b' ' * (evaluator.MAX_BYTES + 1), "receipt-too-large")):
                with self.subTest(expected=expected):
                    receipt.write_bytes(payload)
                    code, report = self.cli(receipt)
                    self.assertEqual(2, code)
                    self.assertEqual(expected, report["checks"]["receipt"]["code"])
                    self.assertNotIn(receipt.name, json.dumps(report))
            self.assertEqual("not-regular-file", self.cli(Path(root))[1]["checks"]["receipt"]["code"])
            self.assertEqual("receipt-unreadable", self.cli(Path(root) / "missing.json")[1]["checks"]["receipt"]["code"])


if __name__ == "__main__":
    unittest.main()
