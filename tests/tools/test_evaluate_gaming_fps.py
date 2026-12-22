import copy
import csv
from decimal import Decimal, localcontext
from fractions import Fraction
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/evaluate-gaming-fps.py"
HEADER = ["APPLICATION", "processid", "SwapChainAddress", "MsBetweenPresents", "Dropped"]
CONTEXT = {"scenario": "synthetic computation fixture", "hardware": "no hardware used",
           "driver": "fixture driver", "preset": "fixture preset", "resolution": "3840x2160",
           "application": "game.exe", "capture_profile": "presentmon-v1-all-presents"}


class EvaluateGamingFpsTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        (self.root / "captures").mkdir()
        self.manifest = self.root / "evidence.json"
        self.data = {"version": 1, "source_commit": "a" * 40, "parux_artifact_sha256": "b" * 64, "pairs": []}
        for index in range(5):
            pair = {"id": f"pair-{index}"}
            for offset, role in enumerate(("baseline", "parux")):
                pair[role] = {"path": f"captures/{index}-{role}.csv", "context": copy.deepcopy(CONTEXT)}
                self.capture(pair[role], pid=101 + 2 * index + offset)
            self.data["pairs"].append(pair)

    def capture(self, record, pid=777, duration=32, first="NA", intervals=1000, rows=(), header=HEADER,
                with_timeline=None):
        dest = self.root / record["path"]
        if with_timeline is None:
            with_timeline = dest.parent.name.startswith("presentmon-")
        with dest.open("w", newline="", encoding="utf-8-sig") as file:
            csv_writer = csv.writer(file)
            csv_writer.writerow([*header, "TimeInSeconds"] if with_timeline else header)
            frames = [("GAME.exe", pid, "0xABC", first, "0"),
                      *(("game.exe", pid, "ABC", duration, str(index % 2)) for index in range(intervals)), *rows]
            clocks = {}
            for frame in frames:
                if not with_timeline:
                    csv_writer.writerow(frame)
                    continue
                chain = frame[2].upper().removeprefix("0X")
                elapsed = clocks[chain] + Decimal(frame[3]) if chain in clocks else Decimal(2) * 1000
                clocks[chain] = elapsed
                csv_writer.writerow([*frame, format(elapsed / 1000, ".14f")])
        record["sha256"] = hashlib.sha256(dest.read_bytes()).hexdigest()

    def invoke(self, manifest=None, *options):
        self.manifest.write_text(json.dumps(self.data) if manifest is None else manifest, encoding="utf-8")
        proc = subprocess.run([sys.executable, "-B", str(SCRIPT), str(self.manifest), *options], capture_output=True,
                              text=True, timeout=10)
        self.assertEqual("", proc.stderr)
        return proc.returncode, json.loads(proc.stdout)

    def assert_invalid(self, phrase):
        code, result = self.invoke()
        self.assertEqual(2, code)
        self.assertEqual("INVALID", result["status"])
        self.assertIn(phrase, result["error"])
        self.assertNotIn("pairs", result)

    def bind_receipts(self, requested=45, frame_ms=45):
        tool = "d" * 64
        self.data.update(version=2, presentmon_sha256=tool, duration_seconds=requested)
        for i, pair in enumerate(self.data["pairs"]):
            for offset, role in enumerate(("baseline", "parux")):
                record = pair[role]
                pid = 101 + 2 * i + offset
                self.capture(record, pid=pid, duration=frame_ms, with_timeline=True)
                run = self.root / ("presentmon-" + f"{pid:032x}")
                run.mkdir()
                csv_file = run / "capture.csv"
                (self.root / record["path"]).rename(csv_file)
                record["path"] = csv_file.relative_to(self.root).as_posix()
                receipt = {"schemaVersion": 1, "status": "CAPTURED", "captureProfile": CONTEXT["capture_profile"],
                           "metric": "application-present FPS input only, not displayed FPS",
                           "targetProcessId": pid, "requestedDurationSeconds": requested, "outputFolder": run.name,
                           "capture": {"path": "capture.csv", "sizeBytes": csv_file.stat().st_size,
                                       "sha256": record["sha256"]},
                           "presentMonSha256": tool, "performanceAcceptance": "NOT RUN"}
                (run / "receipt.json").write_text(json.dumps(receipt), encoding="utf-8")
        return (self.root / self.data["pairs"][0]["baseline"]["path"]).with_name("receipt.json")

    def prepare(self, *expected):
        self.manifest.write_text(json.dumps(self.data), encoding="utf-8")
        return subprocess.run(
            [sys.executable, "-B", str(SCRIPT), str(self.manifest), "--prepare-manifest", *expected],
            capture_output=True, text=True, timeout=10,
        )

    def prepared_candidate_args(self):
        return ("--expected-source-commit", "a" * 40, "--expected-artifact-sha256", "b" * 64)

    def drift_capture(self, record, pid, segments, *, another_chain=False):
        rows = [("game.exe", pid, "ABC", interval, "0")
                for count, interval in segments for _ in range(count)]
        if another_chain:
            rows.insert(1, ("game.exe", pid, "D00D", "90000", "0"))
            rows.append(("game.exe", pid, "D00D", "90000", "0"))
            record["swap_chain"] = "0xABC"
        self.capture(record, pid=pid, first="4000", intervals=0, rows=rows)

    def test_capture_drift_exposes_late_loss_even_with_identical_paired_mean_and_gate(self):
        pair = self.data["pairs"][0]
        self.drift_capture(pair["baseline"], 101, [(1200, 30)])
        self.drift_capture(pair["parux"], 102, [(600, 20), (400, 30), (200, 60)], another_chain=True)
        code, result = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("PASS", result["status"])
        first = result["pairs"][0]
        self.assertEqual("0/1", first["loss_percent_exact_ratio"])
        self.assertEqual(2, first["parux"]["other_chain_rows_excluded"])
        self.assertEqual(0, first["baseline"]["within_capture_drift"]["late_vs_early_fps_change_percent"])
        drift = first["parux"]["within_capture_drift"]
        self.assertEqual("MEASURED", drift["status"])
        self.assertEqual({"intervals": 600, "covered_ms": 12000.0, "application_present_fps": 50.0}, drift["early"])
        self.assertEqual(200, drift["late"]["intervals"])
        self.assertEqual(12000.0, drift["late"]["covered_ms"])
        self.assertAlmostEqual(50 / 3, drift["late"]["application_present_fps"])
        self.assertAlmostEqual(-200 / 3, drift["late_vs_early_fps_change_percent"])
        self.assertIn("not clock, temperature, causality or an acceptance gate", result["within_capture_drift_scope"])

    def test_drift_never_partitions_a_long_stall_into_synthetic_early_or_late_intervals(self):
        pair = self.data["pairs"][0]
        segments = [(200, 20), (1, 28000), (200, 20)]
        self.drift_capture(pair["baseline"], 101, segments)
        self.drift_capture(pair["parux"], 102, segments)
        code, result = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("PASS", result["status"])
        drift = result["pairs"][0]["parux"]["within_capture_drift"]
        self.assertEqual("INSUFFICIENT WINDOW", drift["status"])
        self.assertEqual({"intervals": 200, "covered_ms": 4000.0}, drift["early"])
        self.assertEqual(drift["early"], drift["late"])
        self.assertNotIn("late_vs_early_fps_change_percent", drift)

    def test_drift_needs_enough_intervals_even_when_elapsed_coverage_is_complete(self):
        pair = self.data["pairs"][0]
        segments = [(20, 600), (800, 30)]
        self.drift_capture(pair["baseline"], 101, segments)
        self.drift_capture(pair["parux"], 102, segments)
        code, result = self.invoke()
        self.assertEqual(0, code)
        drift = result["pairs"][0]["parux"]["within_capture_drift"]
        self.assertEqual("INSUFFICIENT WINDOW", drift["status"])
        self.assertEqual({"intervals": 20, "covered_ms": 12000.0}, drift["early"])
        self.assertEqual({"intervals": 400, "covered_ms": 12000.0}, drift["late"])
        self.assertNotIn("late_vs_early_fps_change_percent", drift)

    def test_prepare_copies_only_omitted_digests_into_reusable_manifest(self):
        self.declare_attempts()
        known = copy.deepcopy(self.data)
        untouched = self.data["pairs"][1]["baseline"]
        untouched["sha256"] = untouched["sha256"].upper()
        known["pairs"][1]["baseline"]["sha256"] = untouched["sha256"]
        for pair in self.data["pairs"]:
            del pair["parux"]["sha256"]
        result = self.prepare(*self.prepared_candidate_args())
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("", result.stderr)
        self.assertEqual(known, json.loads(result.stdout))
        self.assertEqual(self.data, json.loads(self.manifest.read_bytes()))
        code, evaluated = self.invoke(result.stdout, "--physical-acceptance", *self.prepared_candidate_args())
        self.assertEqual(0, code)
        self.assertEqual("PASS", evaluated["status"])

    def test_prepare_keeps_uncaptured_attempt_and_reports_no_verdict(self):
        self.declare_attempts()
        lost = self.data["pairs"].pop()
        self.assertEqual(lost["id"], self.data["attempts"][-1]["id"])
        self.data["attempts"][-1]["outcome"] = "not-captured"
        del self.data["pairs"][0]["baseline"]["sha256"]
        prepared = self.prepare(*self.prepared_candidate_args())
        self.assertEqual(0, prepared.returncode, prepared.stderr)
        manifest = json.loads(prepared.stdout)
        self.assertNotIn("status", manifest)
        self.assertEqual(self.data["attempts"], manifest["attempts"])
        code, evaluated = self.invoke(prepared.stdout, "--physical-acceptance", *self.prepared_candidate_args())
        self.assertEqual(2, code)
        self.assertEqual("INCOMPLETE", evaluated["status"])

    def test_prepare_is_not_a_performance_pass_even_with_every_attempt_captured(self):
        self.declare_attempts()
        capture = self.data["pairs"][0]["parux"]
        receipt_path = (self.root / capture["path"]).with_name("receipt.json")
        self.capture(capture, pid=102, duration=47)
        receipt = json.loads(receipt_path.read_bytes())
        receipt["capture"].update(sha256=capture.pop("sha256"),
                                  sizeBytes=(self.root / capture["path"]).stat().st_size)
        receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
        prepared = self.prepare(*self.prepared_candidate_args())
        self.assertEqual(0, prepared.returncode, prepared.stderr)
        self.assertNotIn("status", json.loads(prepared.stdout))
        code, evaluated = self.invoke(prepared.stdout, "--physical-acceptance", *self.prepared_candidate_args())
        self.assertEqual(1, code)
        self.assertEqual(["pair-0"], evaluated["paired_summary"]["failed_pair_ids"])

    def test_prepare_validates_expected_candidate_before_capture_paths(self):
        self.declare_attempts()
        self.data["pairs"][0]["parux"]["path"] = "absent.csv"
        for flags, problem in (
            ((), "independently reviewed expected candidate identifiers"),
            (("--expected-source-commit", "c" * 40, "--expected-artifact-sha256", "b" * 64),
             "does not match the expected candidate"),
        ):
            with self.subTest(problem=problem):
                result = self.prepare(*flags)
                self.assertEqual(2, result.returncode)
                self.assertEqual("", result.stdout)
                self.assertIn(problem, result.stderr)

    def test_prepare_refuses_overwritten_bytes_even_if_digest_is_omitted(self):
        self.declare_attempts()
        capture = self.data["pairs"][-1]["parux"]
        path = self.root / capture["path"]
        raw = path.read_bytes()
        path.write_bytes(raw[:-3] + (b"1" if raw[-3:-2] == b"0" else b"0") + raw[-2:])
        del capture["sha256"]
        result = self.prepare(*self.prepared_candidate_args())
        self.assertEqual(2, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn("receipt does not match exact CSV bytes", result.stderr)

    def test_prepare_never_repairs_supplied_wrong_or_null_digest(self):
        self.declare_attempts()
        capture = self.data["pairs"][0]["baseline"]
        for digest, message in (("9" * 64, "capture SHA-256 mismatch"), (None, "invalid declared SHA-256")):
            with self.subTest(digest=digest):
                capture["sha256"] = digest
                result = self.prepare(*self.prepared_candidate_args())
                self.assertEqual(2, result.returncode)
                self.assertEqual("", result.stdout)
                self.assertIn(message, result.stderr)

    def test_prepare_does_not_relax_legacy_or_normal_evaluation_requirements(self):
        result = self.prepare(*self.prepared_candidate_args())
        self.assertEqual(2, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn("version-3 draft", result.stderr)
        self.declare_attempts()
        del self.data["pairs"][0]["parux"]["sha256"]
        self.assert_invalid("missing or unknown manifest properties")

    def test_expected_candidate_matches_with_ordinary_hex_case_and_no_native_claim(self):
        self.declare_attempts()
        code, result = self.invoke(None, "--expected-source-commit", "A" * 40,
                                   "--expected-artifact-sha256", "B" * 64)
        self.assertEqual(0, code)
        self.assertEqual("MATCHED EXPECTED IDENTIFIERS", result["candidate_pin_binding"])
        self.assertEqual("MATCHED SUPPLIED RECEIPTS", result["capture_receipt_binding"])
        self.assertIn("unverified", result["scope"])

    def test_candidate_pin_mismatches_reject_before_any_capture_open(self):
        self.manifest.write_text(json.dumps(self.data), encoding="utf-8")
        evaluate = runpy.run_path(str(SCRIPT))["evaluate"]
        fields = {"expected_source_commit": "a" * 40, "expected_artifact_sha256": "b" * 64}
        for key, value, message in (
            ("expected_source_commit", "c" * 40, "declared source commit does not match"),
            ("expected_artifact_sha256", "d" * 64, "declared artifact SHA-256 does not match"),
        ):
            with self.subTest(key=key):
                with patch.dict(evaluate.__globals__, {"identify_capture": lambda *_: self.fail("read a capture")}):
                    with self.assertRaisesRegex(ValueError, message):
                        evaluate(self.manifest, **(fields | {key: value}))

    def test_candidate_pin_mismatch_returns_invalid_without_metrics(self):
        code, result = self.invoke(None, "--expected-source-commit", "a" * 40,
                                   "--expected-artifact-sha256", "c" * 64)
        self.assertEqual(2, code)
        self.assertEqual("INVALID", result["status"])
        self.assertNotIn("pairs", result)
        self.assertNotIn("c" * 64, json.dumps(result))

    def test_expected_candidate_requires_both_flags(self):
        for flag, value in (("--expected-source-commit", "a" * 40), ("--expected-artifact-sha256", "b" * 64)):
            with self.subTest(flag=flag):
                code, result = self.invoke(None, flag, value)
                self.assertEqual(2, code)
                self.assertIn("supply both", result["error"])

    def test_invalid_expected_candidate_is_rejected_before_the_manifest_read(self):
        evaluate = runpy.run_path(str(SCRIPT))["evaluate"]
        for commit, digest in (("x" * 40, "b" * 64), ("0" * 40, "b" * 64),
                               ("a" * 40, "b" * 63), ("a" * 40, "0" * 64),
                               ("a" * 40 + "\n", "b" * 64), ("a" * 40, "b" * 64 + " ")):
            with self.subTest(commit=commit, digest=digest):
                with self.assertRaisesRegex(ValueError, "invalid expected candidate"):
                    evaluate(self.root / "no-manifest.json", expected_source_commit=commit,
                             expected_artifact_sha256=digest)

    def test_matching_pin_does_not_override_an_incomplete_attempt(self):
        self.declare_attempts()
        self.data["attempts"].append({"id": "missing", "first": "parux", "outcome": "not-captured"})
        code, result = self.invoke(None, "--expected-source-commit", "a" * 40,
                                   "--expected-artifact-sha256", "b" * 64)
        self.assertEqual(2, code)
        self.assertEqual("INCOMPLETE", result["status"])
        self.assertEqual("MATCHED EXPECTED IDENTIFIERS", result["candidate_pin_binding"])

    def test_receipt_bound_comparison_reports_exact_receipt_digest(self):
        receipt = self.bind_receipts()
        code, result = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("MATCHED SUPPLIED RECEIPTS", result["capture_receipt_binding"])
        self.assertEqual("d" * 64, result["declared_presentmon_sha256"])
        self.assertEqual(45, result["requested_duration_seconds"])
        self.assertEqual(hashlib.sha256(receipt.read_bytes()).hexdigest(),
                         result["pairs"][0]["baseline"]["receipt_sha256"])
        self.assertIn("unverified", result["scope"])

    def test_official_console_fractional_precision_is_accepted_from_receipt_bound_csv(self):
        self.bind_receipts(requested=45, frame_ms="45.00000000012345")
        code, result = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("PASS", result["status"])
        self.assertEqual("MATCHED SUPPLIED RECEIPTS", result["capture_receipt_binding"])
        self.assertAlmostEqual(45000.00000012345, result["pairs"][0]["baseline"]["duration_ms"], places=8)
        self.assertIn("unverified", result["scope"])

    def test_fourteenth_decimal_place_does_not_round_the_strict_two_percent_gate(self):
        baseline, candidate = [self.data["pairs"][0][role] for role in ("baseline", "parux")]
        self.capture(baseline, pid=101, duration="49.00000000000000")
        for interval, expected in (("49.99999999999999", "PASS"),
                                   ("50.00000000000000", "FAIL"),
                                   ("50.00000000000001", "FAIL")):
            with self.subTest(interval=interval):
                self.capture(candidate, pid=102, duration=interval)
                code, result = self.invoke()
                self.assertEqual(0 if expected == "PASS" else 1, code)
                self.assertEqual(expected, result["status"])
                self.assertEqual(expected, result["pairs"][0]["status"])

    def test_receipt_bound_loss_rounded_to_two_still_exposes_which_side_of_the_exact_limit(self):
        self.declare_attempts(requested=50, frame_ms=50)
        baseline, candidate = [self.data["pairs"][0][role] for role in ("baseline", "parux")]

        def renew_receipt(record):
            csv_file = self.root / record["path"]
            receipt_file = csv_file.with_name("receipt.json")
            receipt = json.loads(receipt_file.read_text(encoding="utf-8"))
            receipt["capture"]["sizeBytes"] = csv_file.stat().st_size
            receipt["capture"]["sha256"] = record["sha256"]
            receipt_file.write_text(json.dumps(receipt), encoding="utf-8")

        self.capture(baseline, pid=101, duration=49)
        renew_receipt(baseline)
        for last, status, comparison in (
            ("49.99999999999999", "PASS", "BELOW"),
            ("50.00000000000000", "FAIL", "AT"),
            ("50.00000000000001", "FAIL", "ABOVE"),
        ):
            with self.subTest(last=last):
                self.capture(candidate, pid=102, duration=50, intervals=999,
                             rows=[("game.exe", 102, "ABC", last, "0")])
                renew_receipt(candidate)
                code, result = self.invoke(None, "--expected-source-commit", "a" * 40,
                                           "--expected-artifact-sha256", "b" * 64)
                self.assertEqual(0 if status == "PASS" else 1, code)
                self.assertEqual("MATCHED SUPPLIED RECEIPTS", result["capture_receipt_binding"])
                self.assertEqual("MATCHED EXPECTED IDENTIFIERS", result["candidate_pin_binding"])
                pair = result["pairs"][0]
                self.assertEqual(status, pair["status"])
                self.assertEqual(2.0, pair["loss_percent"])
                self.assertEqual(comparison, pair["loss_limit_comparison"])
                elapsed = 49950 + Fraction(last)
                self.assertEqual(100 * (elapsed - 49000) / elapsed, Fraction(pair["loss_percent_exact_ratio"]))
                self.assertIn("approximate", result["loss_reporting"])
                strict_code, strict = self.invoke(None, "--physical-acceptance",
                                                  "--expected-source-commit", "a" * 40,
                                                  "--expected-artifact-sha256", "b" * 64)
                self.assertEqual(code, strict_code)
                self.assertEqual(result["pairs"], strict["pairs"])

    def test_beyond_official_fractional_precision_is_not_silently_truncated(self):
        record = self.data["pairs"][0]["baseline"]
        self.capture(record, pid=101, duration="32.000000000000001")
        self.assert_invalid("invalid present interval")

    def test_requested_duration_cannot_credit_a_shorter_or_longer_measured_window(self):
        for frame_ms in (32, 49):
            with self.subTest(frame_ms=frame_ms), tempfile.TemporaryDirectory() as root:
                original_root, original_manifest, original_data = self.root, self.manifest, self.data
                try:
                    self.root = Path(root)
                    (self.root / "captures").mkdir()
                    self.manifest = self.root / "evidence.json"
                    self.data = copy.deepcopy(original_data)
                    self.bind_receipts(frame_ms=frame_ms)
                    self.assert_invalid("measured capture window differs from requested duration")
                finally:
                    self.root, self.manifest, self.data = original_root, original_manifest, original_data

    def test_minimum_requested_window_allows_five_percent_measured_tolerance(self):
        self.bind_receipts(requested=30, frame_ms="28.5")
        code, result = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual(28500, result["pairs"][0]["baseline"]["duration_ms"])

    def test_native_evidence_modes_do_not_redirect_the_selected_campaign_through_links(self):
        self.declare_attempts()
        self.manifest.write_text(json.dumps(self.data), encoding="utf-8")
        selected_area = self.root / "selected-area"
        selected_area.mkdir()
        leaf_link = selected_area / "fixture-link.json"
        linked_directory = selected_area / "linked-directory"
        try:
            leaf_link.symlink_to(self.manifest)
            linked_directory.symlink_to(self.root, target_is_directory=True)
        except (NotImplementedError, OSError) as exc:
            self.skipTest(f"test host cannot create an ordinary fixture link: {type(exc).__name__}")

        for selected, problem in (
            (leaf_link, "campaign manifest must be an ordinary, nonlinked file"),
            (linked_directory / self.manifest.name, "campaign manifest ancestor is linked"),
        ):
            with self.subTest(path=selected.name):
                for flag in ("--physical-acceptance", "--prepare-manifest"):
                    with self.subTest(mode=flag):
                        process = subprocess.run(
                            [sys.executable, "-B", str(SCRIPT), str(selected), flag, *self.prepared_candidate_args()],
                            capture_output=True, text=True, timeout=10,
                        )
                        self.assertEqual(2, process.returncode)
                        text = process.stderr if flag == "--prepare-manifest" else process.stdout
                        self.assertIn(problem, text)
                        if flag == "--prepare-manifest":
                            self.assertEqual("", process.stdout)
                        else:
                            self.assertEqual("INVALID", json.loads(text)["status"])
                diagnostic = subprocess.run(
                    [sys.executable, "-B", str(SCRIPT), str(selected)],
                    capture_output=True, text=True, timeout=10,
                )
                self.assertEqual(0, diagnostic.returncode, diagnostic.stderr)
                self.assertEqual("PASS", json.loads(diagnostic.stdout)["status"])

    def test_native_evidence_modes_accept_ordinary_relative_campaign_selection(self):
        self.declare_attempts()
        self.manifest.write_text(json.dumps(self.data), encoding="utf-8")
        ordinary_subdir = self.root / "working-directory"
        ordinary_subdir.mkdir()
        for flag in ("--physical-acceptance", "--prepare-manifest"):
            with self.subTest(mode=flag):
                process = subprocess.run(
                    [sys.executable, "-B", str(SCRIPT), f"../{self.manifest.name}", flag,
                     *self.prepared_candidate_args()],
                    cwd=ordinary_subdir, capture_output=True, text=True, timeout=10,
                )
                self.assertEqual(0, process.returncode, process.stderr)
                result = json.loads(process.stdout)
                if flag == "--prepare-manifest":
                    self.assertNotIn("status", result)
                else:
                    self.assertEqual("PASS", result["status"])

    def test_physical_acceptance_requires_exact_measured_window_without_changing_diagnostic_receipts(self):
        original_root, original_manifest, original_data = self.root, self.manifest, self.data
        for frame_ms, qualified in (("28.5", False), ("29.99999999999999", False),
                                    ("30.00000000000000", True), ("30.00000000000001", True)):
            with self.subTest(frame_ms=frame_ms), tempfile.TemporaryDirectory() as root:
                try:
                    self.root = Path(root)
                    (self.root / "captures").mkdir()
                    self.manifest = self.root / "evidence.json"
                    self.data = copy.deepcopy(original_data)
                    self.declare_attempts(requested=30, frame_ms=frame_ms)
                    diagnostic_code, diagnostic = self.invoke()
                    self.assertEqual(0, diagnostic_code)
                    self.assertEqual("MATCHED SUPPLIED RECEIPTS", diagnostic["capture_receipt_binding"])
                    self.assertNotIn("minimum_measured_window_seconds", diagnostic)

                    code, result = self.invoke(None, "--physical-acceptance",
                                               "--expected-source-commit", "a" * 40,
                                               "--expected-artifact-sha256", "b" * 64)
                    if qualified:
                        self.assertEqual(0, code)
                        self.assertEqual("PASS", result["status"])
                        self.assertEqual(30, result["minimum_measured_window_seconds"])
                        self.assertEqual("MATCHED EXPECTED IDENTIFIERS", result["candidate_pin_binding"])
                    else:
                        self.assertEqual(2, code)
                        self.assertEqual("INVALID", result["status"])
                        self.assertIn("less than 30 measured seconds", result["error"])
                        self.assertNotIn("pairs", result)
                finally:
                    self.root, self.manifest, self.data = original_root, original_manifest, original_data

    def test_timestamp_corroboration_tolerance_cannot_relax_physical_minimum(self):
        self.declare_attempts(requested=30, frame_ms=30)
        record = self.data["pairs"][0]["parux"]
        capture = self.root / record["path"]
        receipt_file = capture.with_name("receipt.json")
        receipt = json.loads(receipt_file.read_text(encoding="utf-8"))
        with capture.open(newline="", encoding="utf-8-sig") as stream:
            rows = list(csv.reader(stream))
        last = Decimal(rows[-1][-1])
        for offset, result_code in (("0", 0), ("0.000005", 0), ("-0.000005", 2)):
            with self.subTest(offset=offset):
                # The reported interval sum remains exactly 30 s. The last
                # timestamp can disagree by 0.005 ms within the CSV tolerance.
                rows[-1][-1] = str(last + Decimal(offset))
                with capture.open("w", newline="", encoding="utf-8-sig") as stream:
                    csv.writer(stream).writerows(rows)
                record["sha256"] = hashlib.sha256(capture.read_bytes()).hexdigest()
                receipt["capture"].update(sizeBytes=capture.stat().st_size, sha256=record["sha256"])
                receipt_file.write_text(json.dumps(receipt), encoding="utf-8")

                self.assertEqual(0, self.invoke()[0])
                code, result = self.invoke(None, "--physical-acceptance", *self.prepared_candidate_args())
                self.assertEqual(result_code, code)
                if result_code:
                    self.assertEqual("INVALID", result["status"])
                    self.assertIn("less than 30 measured seconds in its present timestamp span", result["error"])
                    self.assertNotIn("pairs", result)

    def test_physical_acceptance_does_not_borrow_duration_from_another_chain_or_the_first_row(self):
        self.declare_attempts(requested=30, frame_ms=30)
        candidate = self.data["pairs"][0]["parux"]
        candidate["swap_chain"] = "ABC"
        self.capture(candidate, pid=102, duration="29.99", first="50",
                     rows=[("game.exe", 102, "DEF", "500", "0") for _ in range(150)])
        csv_file = self.root / candidate["path"]
        receipt_file = csv_file.with_name("receipt.json")
        receipt = json.loads(receipt_file.read_text(encoding="utf-8"))
        receipt["capture"]["sizeBytes"] = csv_file.stat().st_size
        receipt["capture"]["sha256"] = candidate["sha256"]
        receipt_file.write_text(json.dumps(receipt), encoding="utf-8")

        diagnostic_code, diagnostic = self.invoke()
        self.assertEqual(0, diagnostic_code)
        self.assertEqual(29990, diagnostic["pairs"][0]["parux"]["duration_ms"])
        code, result = self.invoke(None, "--physical-acceptance",
                                   "--expected-source-commit", "a" * 40,
                                   "--expected-artifact-sha256", "b" * 64)
        self.assertEqual(2, code)
        self.assertEqual("INVALID", result["status"])
        self.assertIn("pair-0: selected chain has less than 30 measured seconds", result["error"])

    def test_physical_acceptance_rejects_a_missing_or_inconsistent_selected_chain_timeline(self):
        self.declare_attempts()
        record = self.data["pairs"][0]["parux"]
        capture = self.root / record["path"]
        receipt_file = capture.with_name("receipt.json")
        receipt = json.loads(receipt_file.read_text(encoding="utf-8"))
        with capture.open(newline="", encoding="utf-8-sig") as stream:
            original = list(csv.reader(stream))

        for defect, reason in (
            ("missing", "requires the PresentMon v1 TimeInSeconds column"),
            ("repeat", "not strictly increasing"),
            ("backwards", "not strictly increasing"),
            ("bad", "invalid selected-chain present timestamp"),
            ("interval-shift", "present interval does not match its timestamp delta"),
            ("accumulated-shift", "summed intervals do not match the timestamp span"),
        ):
            with self.subTest(defect=defect):
                rows = copy.deepcopy(original)
                if defect == "missing":
                    rows = [row[:-1] for row in rows]
                elif defect == "repeat":
                    rows[3][-1] = rows[2][-1]
                elif defect == "backwards":
                    rows[4][-1] = rows[2][-1]
                elif defect == "bad":
                    rows[3][-1] = "NA"
                elif defect == "interval-shift":
                    # Overall span is unchanged; one intermediate row
                    # disagrees with the reported adjacent interval.
                    rows[3][-1] = str(Decimal(rows[3][-1]) + Decimal("0.001"))
                else:
                    for index, row in enumerate(rows[1:]):
                        # Each step is off by 0.001 ms; collectively off by 1 ms.
                        row[-1] = str(Decimal(row[-1]) + index * Decimal("0.000001"))
                with capture.open("w", newline="", encoding="utf-8-sig") as stream:
                    csv.writer(stream).writerows(rows)
                record["sha256"] = hashlib.sha256(capture.read_bytes()).hexdigest()
                receipt["capture"].update(sizeBytes=capture.stat().st_size, sha256=record["sha256"])
                receipt_file.write_text(json.dumps(receipt), encoding="utf-8")
                self.assertEqual(0, self.invoke()[0])
                code, result = self.invoke(None, "--physical-acceptance", *self.prepared_candidate_args())
                self.assertEqual((2, "INVALID"), (code, result["status"]))
                self.assertIn(reason, result["error"])

    def test_physical_timeline_stays_on_selected_chain_and_keeps_dropped_presents(self):
        self.declare_attempts()
        record = self.data["pairs"][0]["parux"]
        record["swap_chain"] = "ABC"
        capture = self.root / record["path"]
        receipt_file = capture.with_name("receipt.json")
        receipt = json.loads(receipt_file.read_text(encoding="utf-8"))
        with capture.open(newline="", encoding="utf-8-sig") as stream:
            rows = list(csv.reader(stream))
        rows.insert(500, ["game.exe", "102", "DEF", "NA", "1", "NA"])
        with capture.open("w", newline="", encoding="utf-8-sig") as stream:
            csv.writer(stream).writerows(rows)
        record["sha256"] = hashlib.sha256(capture.read_bytes()).hexdigest()
        receipt["capture"].update(sizeBytes=capture.stat().st_size, sha256=record["sha256"])
        receipt_file.write_text(json.dumps(receipt), encoding="utf-8")

        code, result = self.invoke(None, "--physical-acceptance", *self.prepared_candidate_args())
        self.assertEqual((0, "PASS"), (code, result["status"]))
        capture_result = result["pairs"][0]["parux"]
        self.assertEqual(1000, capture_result["intervals"])
        self.assertEqual(1, capture_result["other_chain_rows_excluded"])
        self.assertEqual(45000, capture_result["duration_ms"])

    def test_physical_acceptance_refuses_legacy_manifests_without_changing_diagnostics(self):
        pins = ("--expected-source-commit", "a" * 40, "--expected-artifact-sha256", "b" * 64)
        for version in (1, 2):
            with self.subTest(version=version):
                if version == 2:
                    self.bind_receipts(requested=45, frame_ms=45)
                self.assertEqual(version, self.data["version"])
                self.assertEqual(0, self.invoke(None, *pins)[0])
                code, result = self.invoke(None, "--physical-acceptance", *pins)
                self.assertEqual((2, "INVALID"), (code, result["status"]))
                self.assertIn("requires a version-3 manifest", result["error"])

    def test_physical_acceptance_requires_candidate_identifiers_for_complete_v3_evidence(self):
        self.declare_attempts()
        self.assertEqual(0, self.invoke()[0])
        code, result = self.invoke(None, "--physical-acceptance")
        self.assertEqual((2, "INVALID"), (code, result["status"]))
        self.assertIn("both independently reviewed expected candidate identifiers", result["error"])

    def test_physical_acceptance_does_not_qualify_incomplete_v3_attempt_ledgers(self):
        self.declare_attempts()
        pins = ("--expected-source-commit", "a" * 40, "--expected-artifact-sha256", "b" * 64)
        self.data["pairs"].pop()
        self.data["attempts"].pop()
        for more_uncaptured in (False, True):
            with self.subTest(more_uncaptured=more_uncaptured):
                if more_uncaptured:
                    self.data["attempts"].append({"id": "missing", "first": "baseline", "outcome": "not-captured"})
                code, result = self.invoke(None, "--physical-acceptance", *pins)
                self.assertEqual((2, "INCOMPLETE"), (code, result["status"]))
                self.assertEqual(4, result["paired_summary"]["valid_pairs"])

    def test_old_manifest_remains_unbound_diagnostic(self):
        code, result = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("NOT SUPPLIED", result["capture_receipt_binding"])
        self.assertEqual("NOT SUPPLIED", result["candidate_pin_binding"])
        self.assertNotIn("attempt_summary", result)

    def declare_attempts(self, **receipt_options):
        self.bind_receipts(**receipt_options)
        self.data.update(version=3, attempts=[
            {"id": pair["id"], "first": ("baseline", "parux")[index % 2], "outcome": "captured"}
            for index, pair in enumerate(self.data["pairs"])
        ])

    def test_complete_alternating_attempts_preserve_strict_capture_gate(self):
        self.declare_attempts()
        code, result = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("PASS", result["status"])
        self.assertEqual(5, result["attempt_summary"]["declared_attempts"])
        self.assertEqual([], result["attempt_summary"]["uncaptured_pair_ids"])
        self.assertIn("cannot be detected", result["attempt_summary"]["scope"])

    def test_uncaptured_attempt_prevents_pass_even_with_five_valid_pairs(self):
        self.declare_attempts()
        self.data["attempts"].append({"id": "blocked-attempt", "first": "parux", "outcome": "not-captured"})
        code, result = self.invoke()
        self.assertEqual(2, code)
        self.assertEqual("INCOMPLETE", result["status"])
        self.assertEqual(5, result["paired_summary"]["valid_pairs"])
        self.assertEqual(["blocked-attempt"], result["attempt_summary"]["uncaptured_pair_ids"])

    def test_all_uncaptured_attempts_report_no_measured_statistics(self):
        self.declare_attempts()
        self.data["pairs"] = []
        for attempt in self.data["attempts"]:
            attempt["outcome"] = "not-captured"
        code, result = self.invoke()
        self.assertEqual(2, code)
        self.assertEqual("INCOMPLETE", result["status"])
        self.assertEqual(0, result["paired_summary"]["valid_pairs"])
        self.assertIsNone(result["paired_summary"]["fps_loss_percent"])
        self.assertIsNone(result["paired_summary"]["p99_interval_change_percent"])

    def test_attempt_order_and_pair_binding_are_strict(self):
        self.declare_attempts()
        original = copy.deepcopy(self.data)
        first = self.data["attempts"][0]
        self.data["attempts"][1]["first"] = first["first"]
        self.assert_invalid("declared attempt order must alternate")
        self.data = copy.deepcopy(original)
        self.data["attempts"][1]["id"] = first["id"].upper()
        self.assert_invalid("duplicate attempt ID")
        self.data = copy.deepcopy(original)
        self.data["attempts"][1]["id"] = "PAIR-1"
        self.assert_invalid("exact ordered captured attempt IDs")
        self.data = copy.deepcopy(original)
        self.data["pairs"].reverse()
        self.assert_invalid("exact ordered captured attempt IDs")

    def test_real_gate_failure_not_hidden_by_uncaptured_attempt(self):
        self.bind_receipts(frame_ms=45)
        # Keep a duration-matched candidate window but reduce the average FPS beyond the limit.
        record = self.data["pairs"][0]["parux"]
        path = self.root / record["path"]
        receipt_path = path.with_name("receipt.json")
        self.capture(record, pid=102, duration=46, intervals=975)
        receipt = json.loads(receipt_path.read_text())
        receipt["capture"].update(sizeBytes=path.stat().st_size, sha256=record["sha256"])
        receipt_path.write_text(json.dumps(receipt))
        self.data.update(version=3, attempts=[
            {"id": pair["id"], "first": ("baseline", "parux")[index % 2], "outcome": "captured"}
            for index, pair in enumerate(self.data["pairs"])
        ] + [{"id": "missing", "first": "parux", "outcome": "not-captured"}])
        code, result = self.invoke()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", result["status"])
        self.assertEqual(["pair-0"], result["paired_summary"]["failed_pair_ids"])
        self.assertEqual(["missing"], result["attempt_summary"]["uncaptured_pair_ids"])

    def test_version_two_rejects_missing_or_different_tool_and_duration_receipts(self):
        path = self.bind_receipts()
        original = json.loads(path.read_text())
        for change in ({"presentMonSha256": "e" * 64}, {"requestedDurationSeconds": 46}):
            with self.subTest(change=change):
                path.write_text(json.dumps(original | change), encoding="utf-8")
                self.assert_invalid("tool or requested duration differs")
        path.unlink()
        self.assert_invalid("receipt missing")

    def test_receipt_must_match_process_folder_and_csv_bytes(self):
        path = self.bind_receipts()
        original = json.loads(path.read_text())
        for change, expected in (
            ({"targetProcessId": 999}, "process does not match"),
            ({"outputFolder": "presentmon-" + "0" * 32}, "invalid PresentMon capture receipt"),
            ({"capture": original["capture"] | {"sizeBytes": 1}}, "exact CSV bytes"),
            ({"capture": original["capture"] | {"sha256": "a" * 64}}, "exact CSV bytes"),
        ):
            with self.subTest(change=change):
                path.write_text(json.dumps(original | change), encoding="utf-8")
                self.assert_invalid(expected)

    def assert_reused_run_rejected(self, second_pair):
        first = self.root / self.data["pairs"][0]["baseline"]["path"]
        repeated = self.data["pairs"][second_pair]["parux"]
        original = self.root / repeated["path"]
        self.assertNotEqual(first.read_bytes(), original.read_bytes())
        code, result = self.invoke()
        self.assertEqual((0, "PASS"), (code, result["status"]))

        nested = self.root / "independent-location"
        nested.mkdir()
        replacement = nested / first.parent.name
        original.parent.rename(replacement)
        receipt_path = replacement / "receipt.json"
        receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
        receipt["outputFolder"] = replacement.name
        receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
        repeated["path"] = (replacement / "capture.csv").relative_to(self.root).as_posix()
        self.assert_invalid("reused PresentMon capture run ID")

    def test_distinct_nested_paths_cannot_repeat_an_original_run_in_one_pair(self):
        self.bind_receipts()
        self.assert_reused_run_rejected(0)

    def test_distinct_nested_paths_cannot_repeat_an_original_run_across_attempts(self):
        self.declare_attempts()
        self.assert_reused_run_rejected(4)

    def test_exact_fps_counts_all_presents_and_ignores_first_interval(self):
        role = self.data["pairs"][0]["baseline"]
        self.capture(role, duration=32, first="4000")
        code, result = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("PASS", result["status"])
        self.assertIn("not displayed", result["metric"])
        self.assertIn("unverified", result["scope"])
        self.assertEqual(5, len(result["pairs"]))
        base = result["pairs"][0]["baseline"]
        self.assertEqual(1000, base["intervals"])
        self.assertEqual(32_000, base["duration_ms"])
        self.assertEqual(31.25, base["application_present_fps"])
        self.assertEqual(role["sha256"], base["sha256"])

    def test_interval_tails_reveal_stalls_even_when_average_fps_passes(self):
        role = self.data["pairs"][0]["parux"]
        spikes = [("GAME.exe", 777, "ABC", 72, "1")] * 20
        self.capture(role, duration="31.183673469", first="4000", intervals=980, rows=spikes)
        code, result = self.invoke()
        self.assertEqual(0, code)
        pair = result["pairs"][0]
        self.assertEqual("PASS", pair["status"])
        self.assertLess(abs(pair["loss_percent"]), 0.00001)
        self.assertEqual(32, pair["baseline"]["application_present_interval_p99_ms"])
        self.assertEqual(31.183673469, pair["parux"]["application_present_interval_p95_ms"])
        self.assertEqual(72, pair["parux"]["application_present_interval_p99_ms"])
        self.assertEqual(72, pair["parux"]["application_present_interval_max_ms"])
        self.assertEqual(125, pair["application_present_interval_p99_change_percent"])
        self.assertIn("not displayed-frame time", result["interval_diagnostics"])
        spread = result["paired_summary"]["p99_interval_change_percent"]
        self.assertEqual({"min": 0, "median": 0, "max": 125}, spread)

    def test_exact_two_percent_is_a_failure_even_if_other_pairs_pass(self):
        role = self.data["pairs"][4]["parux"]
        self.capture(role, duration="32.653061224", intervals=980)  # Total is just below 32 seconds.
        self.assertEqual(0, self.invoke()[0])  # Strictly below the threshold before rounding.
        self.capture(role, duration="32.000000000", intervals=980)
        base = self.data["pairs"][4]["baseline"]
        self.capture(base, pid=778, duration="31.36")
        code, result = self.invoke()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", result["status"])
        self.assertEqual(2.0, result["pairs"][4]["loss_percent"])
        self.assertEqual(["PASS"] * 4 + ["FAIL"], [pair["status"] for pair in result["pairs"]])
        summary = result["paired_summary"]
        self.assertEqual(5, summary["valid_pairs"])
        self.assertEqual(4, summary["passing_pairs"])
        self.assertEqual(["pair-4"], summary["failed_pair_ids"])
        self.assertEqual({"min": 0, "median": 0, "max": 2}, summary["fps_loss_percent"])
        self.assertIn("omitted attempts are not counted", summary["scope"])

    def test_paired_gate_does_not_inherit_ambient_decimal_rounding(self):
        evaluator = runpy.run_path(str(SCRIPT))
        role = self.data["pairs"][4]["parux"]
        self.capture(role, duration="32.653061224", intervals=980)
        self.manifest.write_text(json.dumps(self.data), encoding="utf-8")
        baseline = evaluator["evaluate"](self.manifest)
        with localcontext() as context:
            context.prec = 5
            actual = evaluator["evaluate"](self.manifest)
        self.assertEqual(baseline, actual)

    def test_edited_capture_during_read_is_not_accepted_as_a_snapshot(self):
        evaluator = runpy.run_path(str(SCRIPT))
        path = self.root / "measure.csv"
        path.write_bytes(b"old capture")
        real_fstat = os.fstat
        observations = 0

        def read_metadata(fd):
            nonlocal observations
            exact = real_fstat(fd)
            observations += 1
            if observations == 1:
                path.write_bytes(b"new capture")
                os.utime(path, ns=(exact.st_atime_ns, exact.st_mtime_ns + 1_000_000_000))
            return exact

        with patch.object(os, "fstat", side_effect=read_metadata):
            with self.assertRaisesRegex(evaluator["InvalidEvidence"], "changed"):
                evaluator["file_bytes"](path, 1024)
        self.assertEqual(b"new capture", path.read_bytes())

    def test_multiple_chains_require_explicit_selection(self):
        role = self.data["pairs"][0]["parux"]
        self.capture(role, rows=[("game.exe", 777, "0xDEF", "4000", 0)])
        self.assert_invalid("multiple swap chains")
        role["swap_chain"] = "0XABC"
        code, result = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual(32, result["pairs"][0]["parux"]["application_present_interval_max_ms"])
        role["swap_chain"] = "0xDEF"
        self.assert_invalid("too short")

    def test_chain_diagnostics_explain_explicit_selection_without_crediting_excluded_rows(self):
        pair = self.data["pairs"][0]
        self.capture(pair["parux"], rows=[
            ("game.exe", 777, "0xDEF", "4000", 0), ("game.exe", 777, "0x987", "4000", 0)
        ])
        pair["parux"]["swap_chain"] = "0XABC"
        code, result = self.invoke()
        self.assertEqual(0, code)
        matches = result["pairs"][0]
        self.assertEqual("ONLY OBSERVED CHAIN", matches["baseline"]["chain_selection"])
        self.assertEqual(0, matches["baseline"]["other_chain_rows_excluded"])
        self.assertEqual("EXPLICIT", matches["parux"]["chain_selection"])
        self.assertEqual(2, matches["parux"]["other_chain_rows_excluded"])
        self.assertEqual(1001, matches["parux"]["selected_chain_rows"])
        self.assertEqual(1000, matches["parux"]["intervals"])
        self.assertEqual(0, matches["loss_percent"])
        self.assertIn("not an interval", result["chain_diagnostics"])
        self.assertIn("not measured", result["chain_diagnostics"])

    def test_invalid_capture_names_the_pair_side_without_exposing_capture_path(self):
        for side in ("baseline", "parux"):
            with self.subTest(side=side):
                record = self.data["pairs"][0][side]
                valid = record["sha256"]
                record["sha256"] = "0" * 64
                try:
                    code, result = self.invoke()
                    self.assertEqual(2, code)
                    self.assertEqual("INVALID", result["status"])
                    self.assertIn("pair-0: capture SHA-256 mismatch", result["error"])
                    self.assertTrue(result["error"].endswith(f" (capture: {side})"))
                    self.assertNotIn(record["path"], result["error"])
                    self.assertNotIn("pairs", result)
                finally:
                    record["sha256"] = valid

    def test_selected_swap_chain_does_not_hide_a_second_process(self):
        role = self.data["pairs"][0]["parux"]
        self.capture(role, rows=[("game.exe", 778, "0xDEF", "32", 0)])
        role["swap_chain"] = "0xABC"
        self.assert_invalid("mixed or invalid process IDs")
        self.capture(role, rows=[("not-game.exe", 777, "0xDEF", "32", 0)])
        self.assert_invalid("unexpected application")

    def test_declared_context_and_duration_mismatch_are_invalid(self):
        role = self.data["pairs"][1]["baseline"]
        role["context"]["driver"] = "different"
        self.assert_invalid("context does not match")
        role["context"]["driver"] = CONTEXT["driver"]
        self.capture(role, intervals=1200)
        self.assert_invalid("windows differ")

    def test_short_and_invalid_interval_and_wrong_metric_fail_closed(self):
        role = self.data["pairs"][0]["parux"]
        self.capture(role, intervals=900)
        self.assert_invalid("too short")
        self.capture(role, duration="NaN")
        self.assert_invalid("invalid present interval")
        self.capture(role, duration="0")
        self.assert_invalid("non-positive interval")
        self.capture(role, header=[*HEADER[:3], "DisplayedTime", "Dropped"])
        self.assert_invalid("PresentMon v1 metric columns")

    def test_hash_missing_file_and_relative_path_rules(self):
        role = self.data["pairs"][0]["parux"]
        role["sha256"] = "0" * 64
        self.assert_invalid("SHA-256 mismatch")
        role["path"] = "./captures/0-parux.csv"
        self.assert_invalid("relative CSV path")
        role["path"] = "captures/nope.csv"
        self.assert_invalid("unreadable")

    def test_repeated_paths_and_content_rejected_and_five_pairs_required(self):
        pair = self.data["pairs"][0]
        self.data["pairs"][4]["parux"] = copy.deepcopy(pair["baseline"])
        self.assert_invalid("reused capture path or SHA-256")
        record = self.data["pairs"][4]["parux"]
        new_file = "captures/copied.csv"
        (self.root / new_file).write_bytes((self.root / record["path"]).read_bytes())
        record["path"] = new_file
        self.assert_invalid("reused capture path or SHA-256")
        self.data["pairs"].pop()
        self.assert_invalid("expected 5")

    def test_symlink_capture_is_invalid(self):
        role = self.data["pairs"][0]["parux"]
        target = self.root / role["path"]
        link = self.root / "captures/link.csv"
        try:
            link.symlink_to(target)
        except (NotImplementedError, OSError):
            self.skipTest("symlinks are unavailable to this account")
        role["path"] = "captures/link.csv"
        self.assert_invalid("no links or aliases")

    def test_oversized_manifest_is_rejected(self):
        code, result = self.invoke(" " * 131_073)
        self.assertEqual(2, code)
        self.assertEqual("INVALID", result["status"])
        self.assertIn("oversized", result["error"])

    def test_duplicate_manifest_key_rejected(self):
        code, result = self.invoke('{"version": 1, "version": 1, "pairs": []}')
        self.assertEqual(2, code)
        self.assertIn("duplicate manifest property", result["error"])

    def test_build_identity_is_required_and_reported_as_declared(self):
        self.data["source_commit"] = "bad"
        self.assert_invalid("invalid PaRuX source commit")
        self.data["source_commit"] = "F" * 40
        self.data["parux_artifact_sha256"] = ""
        self.assert_invalid("invalid PaRuX candidate artifact digest")
        self.data["parux_artifact_sha256"] = "E" * 64
        code, report = self.invoke()
        self.assertEqual(code, 0)
        self.assertEqual(report["declared_source_commit"], "f" * 40)
        self.assertEqual(report["declared_parux_artifact_sha256"], "e" * 64)
        self.assertIn("unverified owner declarations", report["scope"])


if __name__ == "__main__":
    unittest.main()
