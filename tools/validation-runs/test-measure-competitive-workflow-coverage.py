import copy
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

module_path = Path(__file__).with_name("measure-competitive-workflow-coverage.py")
spec = importlib.util.spec_from_file_location("coverage", module_path)
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)


class CompetitiveCoverageTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        payload = b"synthetic local receipt"
        (self.root / "result.txt").write_bytes(payload)
        self.receipt = {"file": "result.txt", "sha256": hashlib.sha256(payload).hexdigest()}
        self.manifest = {"schema": 1, "runProfile": "win11-reference",
                         "providers": {"reference": "2.0.1", "parux": "5.1.0-rc.1"}, "scenarios": [
            {"id": "media.generate", "area": "media", "workloadSha256": "1" * 64, "acceptance": "Generate a bounded image from supplied input",
             "results": {}},
            {"id": "media.edit", "area": "media", "workloadSha256": "2" * 64, "acceptance": "Change a selected region without altering the source",
             "results": {"reference": {"implementation": "UNKNOWN", "native": "NOT APPLICABLE",
                                       "reason": "Reference scope excludes editing"}}},
            {"id": "coding.review", "area": "coding", "workloadSha256": "3" * 64, "acceptance": "Review an exact local diff",
             "results": {"reference": {"implementation": "PARTIAL", "native": "BLOCKED"}}},
        ]}

    def record(self):
        return {"implementation": "IMPLEMENTED", "native": "PASS",
                "implementationEvidence": self.receipt.copy(), "evidence": self.receipt.copy()}

    def report(self):
        return mod.summarize(self.manifest, self.root)

    def test_unknown_is_included_and_exclusion_only_affects_appropriate_scope(self):
        a = self.report()
        self.manifest["scenarios"][0]["results"]["parux"] = self.record()
        b = self.report()
        self.assertEqual(a["cohortSha256"], b["cohortSha256"])
        self.assertEqual(3, b["coverage"]["parux"]["total"]["applicable"])
        self.assertEqual(1, b["coverage"]["parux"]["byArea"]["media"]["nativePasses"])
        self.assertEqual(2, b["overlap"]["reference"]["parux"]["applicable"])
        self.assertEqual(1, b["overlap"]["reference"]["reference"]["notRun"])

    def test_review_distinguishes_missing_blocked_and_excluded_from_comparable(self):
        row = self.manifest["scenarios"][0]
        row["results"] = {
            "parux": self.record() | {"evidence": self.native_receipt("parux-run")},
            "reference": self.record() | {"evidence": self.native_receipt("peer-run"), "native": "FAIL"},
        }
        report = self.report()
        review = report["scenarioReview"]
        self.assertEqual(["coding.review", "media.edit", "media.generate"], list(review))
        self.assertEqual({"outcome": "paruxPassPeerFail", "reasons": []},
                         review["media.generate"]["comparisons"]["reference"])
        self.assertEqual({"implementation": "IMPLEMENTED", "native": "FAIL"},
                         review["media.generate"]["providers"]["reference"])
        self.assertEqual({"implementation": "UNKNOWN", "native": "NOT RUN"},
                         review["coding.review"]["providers"]["parux"])
        self.assertEqual({"implementation": "PARTIAL", "native": "BLOCKED"},
                         review["coding.review"]["providers"]["reference"])
        self.assertEqual({"outcome": "unpaired", "reasons": ["nativeResultMissing"]},
                         review["coding.review"]["comparisons"]["reference"])
        self.assertEqual({"outcome": "excluded", "reasons": ["outsideSharedScope"]},
                         review["media.edit"]["comparisons"]["reference"])
        rendered = json.dumps(review)
        for private in (row["acceptance"], row["workloadSha256"], "parux-run.txt",
                        self.receipt["sha256"], "Reference scope excludes editing"):
            self.assertNotIn(private, rendered)

    def test_review_explains_overlapping_receipt_reasons_without_double_counting(self):
        first, third = (self.manifest["scenarios"][index] for index in (0, 2))
        first["results"] = {"parux": self.record(), "reference": self.record()}
        third["results"] = {"parux": self.record()}
        report = self.report()
        review = report["scenarioReview"]
        self.assertEqual({"outcome": "unpaired", "reasons": ["sharedEvidence", "reusedEvidence"]},
                         review["media.generate"]["comparisons"]["reference"])
        self.assertEqual({"outcome": "unpaired",
                          "reasons": ["sharedEvidence", "reusedEvidence", "nativeResultMissing"]},
                         review["coding.review"]["comparisons"]["reference"])
        self.assertEqual(2, report["pairedNative"]["reference"]["total"]["unpaired"])

    def test_paired_native_counts_require_both_results_from_the_same_scenario(self):
        for index, (pa, peer) in enumerate((
            ("PASS", "PASS"), ("PASS", "FAIL"), ("FAIL", "PASS"),
            ("FAIL", "FAIL"), ("PASS", "BLOCKED"), ("NOT RUN", "PASS"),
        )):
            row = copy.deepcopy(self.manifest["scenarios"][0])
            row["id"] = f"synthetic-pair-{index}"
            row["results"] = {}
            for provider, status in (("parux", pa), ("reference", peer)):
                if status in {"PASS", "FAIL"}:
                    row["results"][provider] = self.record() | {"native": status}
                elif status == "BLOCKED":
                    row["results"][provider] = {"implementation": "UNKNOWN", "native": status}
            for provider in ("parux", "reference"):
                cell = row["results"].get(provider)
                if cell is not None and cell["native"] in {"PASS", "FAIL"}:
                    cell["evidence"] = self.native_receipt(f"{provider}-{index}")
            self.manifest["scenarios"].append(row)
        before = self.report()
        measured = before["pairedNative"]["reference"]
        self.assertEqual({"bothPass": 1, "paruxPassPeerFail": 1, "paruxFailPeerPass": 1,
                          "bothFail": 1, "unpaired": 4}, measured["total"])
        self.assertEqual(3, measured["byArea"]["media"]["unpaired"])
        self.assertEqual(1, measured["byArea"]["coding"]["unpaired"])
        self.assertEqual(before["overlap"]["reference"]["parux"]["applicable"],
                         sum(measured["total"].values()))

    def test_shared_native_evidence_is_not_an_independent_comparison(self):
        same = self.root / "different-name.txt"
        same.write_bytes((self.root / "result.txt").read_bytes())
        row = self.manifest["scenarios"][0]
        row["results"]["parux"] = self.record()
        row["results"]["reference"] = self.record() | {"native": "FAIL"}
        row["results"]["reference"]["evidence"]["file"] = same.name
        report = self.report()
        native = report["pairedNative"]["reference"]
        self.assertEqual(0, native["total"]["paruxPassPeerFail"])
        self.assertEqual(2, native["total"]["unpaired"])
        self.assertEqual(1, native["sharedEvidenceCount"])
        self.assertEqual(1, report["coverage"]["parux"]["total"]["nativePasses"])
        self.assertEqual(1, report["coverage"]["reference"]["total"]["nativeFailures"])
        self.assertNotIn(self.receipt["sha256"], json.dumps(report))

    def test_cross_scenario_native_receipt_swap_cannot_pass_as_independent(self):
        rows = [self.manifest["scenarios"][0], self.manifest["scenarios"][2]]
        peer_bytes = b"synthetic second receipt"
        (self.root / "peer.txt").write_bytes(peer_bytes)
        peer_receipt = {"file": "peer.txt", "sha256": hashlib.sha256(peer_bytes).hexdigest()}
        (self.root / "copy.txt").write_bytes((self.root / "result.txt").read_bytes())
        cross_copy = self.receipt | {"file": "copy.txt"}
        rows[0]["results"] = {"parux": self.record(), "reference": self.record() | {"evidence": peer_receipt}}
        rows[1]["results"] = {"parux": self.record() | {"evidence": peer_receipt},
                              "reference": self.record() | {"evidence": cross_copy, "native": "FAIL"}}
        report = self.report()
        native = report["pairedNative"]["reference"]
        self.assertEqual(0, native["total"]["bothPass"])
        self.assertEqual(0, native["total"]["paruxPassPeerFail"])
        self.assertEqual(2, native["total"]["unpaired"])
        self.assertEqual(2, native["sharedEvidenceCount"])
        self.assertEqual(1, native["byArea"]["coding"]["unpaired"])
        self.assertEqual(2, report["coverage"]["parux"]["total"]["nativePasses"])
        self.assertEqual(1, report["coverage"]["reference"]["total"]["nativeFailures"])

    def test_shared_receipt_in_excluded_row_taints_only_the_affected_provider_pair(self):
        self.manifest["providers"]["independent"] = "1.0"
        paired = self.manifest["scenarios"][0]
        excluded = self.manifest["scenarios"][1]
        excluded["results"]["parux"] = self.record()
        for provider in ("parux", "independent"):
            payload = (provider + " synthetic result").encode()
            name = provider + ".txt"
            (self.root / name).write_bytes(payload)
            paired["results"][provider] = self.record() | {
                "evidence": {"file": name, "sha256": hashlib.sha256(payload).hexdigest()}}
        paired["results"]["reference"] = self.record()
        report = self.report()
        reference = report["pairedNative"]["reference"]
        independent = report["pairedNative"]["independent"]
        self.assertEqual(1, reference["sharedEvidenceCount"])
        self.assertEqual(0, reference["total"]["bothPass"])
        self.assertEqual(0, independent["sharedEvidenceCount"])
        self.assertEqual(1, independent["total"]["bothPass"])

    def native_receipt(self, tag, *, payload_tag=None):
        payload = f"synthetic native receipt {payload_tag if payload_tag is not None else tag}".encode()
        name = f"{tag}.txt"
        (self.root / name).write_bytes(payload)
        return {"file": name, "sha256": hashlib.sha256(payload).hexdigest()}

    def test_provider_reusing_native_receipt_withholds_only_its_affected_workloads(self):
        self.manifest["providers"]["independent"] = "1.0"
        duplicate, other = self.manifest["scenarios"][0], self.manifest["scenarios"][2]
        clean = copy.deepcopy(duplicate)
        clean["id"] = "media.other"
        clean["workloadSha256"] = "4" * 64
        clean["acceptance"] = "Use another independent model and input"
        self.manifest["scenarios"].append(clean)
        for i, row in enumerate((duplicate, other, clean)):
            for provider in ("parux", "reference", "independent"):
                cell = self.record()
                digest_tag = "same-native" if provider == "reference" and i < 2 else None
                cell["evidence"] = self.native_receipt(f"{provider}-{i}", payload_tag=digest_tag)
                row["results"][provider] = cell
        other["results"]["reference"]["native"] = "FAIL"
        report = self.report()
        measured = report["pairedNative"]["reference"]
        self.assertEqual(1, measured["total"]["bothPass"])
        self.assertEqual(0, measured["total"]["paruxPassPeerFail"])
        self.assertEqual(0, measured["sharedEvidenceCount"])
        self.assertEqual(2, measured["reusedEvidenceCount"])
        self.assertEqual(1, measured["byArea"]["coding"]["unpaired"])
        self.assertEqual(3, report["pairedNative"]["independent"]["total"]["bothPass"])
        self.assertEqual(2, report["coverage"]["reference"]["total"]["nativePasses"])
        self.assertEqual(1, report["coverage"]["reference"]["total"]["nativeFailures"])
        self.assertNotIn("reference-0.txt", json.dumps(report))
        self.assertNotIn(duplicate["results"]["reference"]["evidence"]["sha256"], json.dumps(report))
        self.manifest["scenarios"].reverse()
        self.assertEqual(report, self.report())

    def test_pa_ru_x_reusing_native_receipt_on_excluded_workload_taints_all_affected_pairs(self):
        self.manifest["providers"]["independent"] = "1.0"
        paired, excluded = self.manifest["scenarios"][:2]
        excluded["results"]["independent"] = copy.deepcopy(excluded["results"]["reference"])
        for row in (paired, excluded):
            row["results"]["parux"] = self.record() | {"evidence": self.native_receipt("same-run")}
        for provider in ("reference", "independent"):
            paired["results"][provider] = self.record() | {"evidence": self.native_receipt(provider)}
        report = self.report()
        for provider in ("reference", "independent"):
            with self.subTest(provider=provider):
                self.assertEqual(0, report["pairedNative"][provider]["total"]["bothPass"])
                self.assertEqual(1, report["pairedNative"][provider]["reusedEvidenceCount"])
        self.assertEqual(2, report["coverage"]["parux"]["total"]["nativePasses"])

    def test_native_and_implementation_receipts_do_not_create_cross_scenario_native_reuse(self):
        rows = [self.manifest["scenarios"][0], self.manifest["scenarios"][2]]
        for i, row in enumerate(rows):
            for provider in ("parux", "reference"):
                row["results"][provider] = self.record() | {"evidence": self.native_receipt(f"{provider}-{i}")}
        rows[0]["results"]["parux"]["implementationEvidence"] = rows[1]["results"]["parux"]["evidence"]
        report = self.report()
        pair = report["pairedNative"]["reference"]
        self.assertEqual(2, pair["total"]["bothPass"])
        self.assertEqual(0, pair["sharedEvidenceCount"])
        self.assertEqual(0, pair.get("reusedEvidenceCount", 0))

    def test_taint_reasons_may_overlap_but_the_cli_counts_each_paired_row_only_once(self):
        from contextlib import redirect_stdout
        from io import StringIO
        from unittest.mock import patch
        frozen = self.report()["cohortSha256"]
        first, second = [self.manifest["scenarios"][i] for i in (0, 2)]
        for row in (first, second):
            row["results"]["parux"] = self.record() | {"evidence": self.native_receipt("parux-shared")}
        first["results"]["reference"] = self.record() | {
            "evidence": self.native_receipt("copy-name", payload_tag="parux-shared")}
        second["results"]["reference"] = self.record() | {"evidence": self.native_receipt("peer-clean")}

        manifest = self.root / "manifest.json"
        manifest.write_text(json.dumps(self.manifest), encoding="utf-8")
        out = StringIO()
        with patch("sys.argv", ["coverage", str(manifest), "--evidence-root", str(self.root),
                                "--expected-cohort", frozen]), redirect_stdout(out):
            self.assertEqual(0, mod.main())
        report = json.loads(out.getvalue())
        pair = report["pairedNative"]["reference"]
        self.assertEqual(2, pair["total"]["unpaired"])
        self.assertEqual(2, sum(pair["total"].values()))
        self.assertEqual(2, pair["sharedEvidenceCount"])
        self.assertEqual(2, pair.get("reusedEvidenceCount", 0))
        self.assertEqual(frozen, report["cohortSha256"])
        self.assertNotIn("parux-shared", out.getvalue())
        self.assertNotIn(str(self.root), out.getvalue())

    def test_changing_acceptance_or_exclusion_changes_the_cohort(self):
        expected = self.report()["cohortSha256"]
        duplicate = copy.deepcopy(self.manifest)
        self.manifest["scenarios"][1]["results"].clear()
        self.assertNotEqual(expected, self.report()["cohortSha256"])
        self.manifest = duplicate
        self.manifest["scenarios"][0]["acceptance"] += " at a different target size"
        self.assertNotEqual(expected, self.report()["cohortSha256"])

    def test_workload_environment_and_reference_version_are_part_of_the_cohort(self):
        original = copy.deepcopy(self.manifest)
        expected = self.report()["cohortSha256"]
        self.manifest["scenarios"][0]["workloadSha256"] = "4" * 64
        self.assertNotEqual(expected, self.report()["cohortSha256"])
        self.manifest = copy.deepcopy(original)
        self.manifest["runProfile"] = "win11-other"
        self.assertNotEqual(expected, self.report()["cohortSha256"])
        self.manifest = original
        self.manifest["providers"]["reference"] = "2.0.2"
        self.assertNotEqual(expected, self.report()["cohortSha256"])

    def test_duplicate_scenarios_and_unjustified_exclusions_fail_closed(self):
        self.manifest["scenarios"].append(self.manifest["scenarios"][0])
        with self.assertRaises(ValueError):
            self.report()
        self.manifest["scenarios"].pop()
        del self.manifest["scenarios"][1]["results"]["reference"]["reason"]
        with self.assertRaises(ValueError):
            self.report()

    def test_native_pass_requires_implementation_and_existing_evidence(self):
        cell = self.record()
        self.manifest["scenarios"][0]["results"]["parux"] = cell
        del cell["implementationEvidence"]
        with self.assertRaises(ValueError):
            self.report()
        cell["implementationEvidence"] = self.receipt
        (self.root / "result.txt").write_text("unexpected change", encoding="utf-8")
        with self.assertRaises(ValueError):
            self.report()

    def test_paths_outside_root_are_refused_before_opening(self):
        cell = self.record()
        self.manifest["scenarios"][0]["results"]["parux"] = cell
        for path in ("../receipt.txt", "/receipt.txt", "C:\\receipt.txt", "nested/../receipt.txt"):
            with self.subTest(path=path):
                cell["evidence"]["file"] = path
                with self.assertRaises(ValueError):
                    self.report()

    def test_symbolic_link_receipt_is_refused_even_if_its_target_matches(self):
        link = self.root / "linked.txt"
        try:
            link.symlink_to(self.root / "result.txt")
        except OSError:
            self.skipTest("symbolic links unavailable")
        cell = self.record()
        self.manifest["scenarios"][0]["results"]["parux"] = cell
        cell["evidence"]["file"] = "linked.txt"
        with self.assertRaises(ValueError):
            self.report()

    def test_duplicate_json_fields_are_not_silently_merged(self):
        target = self.root / "workflow.json"
        target.write_text('{"providers":[],"providers":["parux"]}', encoding="utf-8")
        with self.assertRaises(ValueError):
            mod.bounded_json(target)

    def test_cli_keeps_evidence_paths_and_content_out_of_a_valid_report(self):
        from contextlib import redirect_stdout
        from io import StringIO
        from unittest.mock import patch
        expected = self.report()["cohortSha256"]
        self.manifest["scenarios"][0]["results"]["parux"] = self.record()
        target = self.root / "workflow.json"
        target.write_text(json.dumps(self.manifest), encoding="utf-8")
        out = StringIO()
        with patch("sys.argv", ["coverage", str(target), "--evidence-root", str(self.root),
                                "--expected-cohort", expected]), redirect_stdout(out):
            self.assertEqual(0, mod.main())
        report = json.loads(out.getvalue())
        self.assertEqual(1, report["coverage"]["parux"]["total"]["nativePasses"])
        self.assertNotIn("result.txt", out.getvalue())
        self.assertNotIn("synthetic local receipt", out.getvalue())
        self.assertNotIn(str(self.root), out.getvalue())

    def test_cli_refuses_changed_frozen_cohort_without_reporting_a_score(self):
        from contextlib import redirect_stderr, redirect_stdout
        from io import StringIO
        from unittest.mock import patch
        target = self.root / "workflow.json"
        target.write_text(json.dumps(self.manifest), encoding="utf-8")
        out, err = StringIO(), StringIO()
        with patch("sys.argv", ["coverage", str(target), "--evidence-root", str(self.root),
                                "--expected-cohort", "0" * 64]), redirect_stdout(out), redirect_stderr(err):
            self.assertEqual(2, mod.main())
        self.assertEqual("", out.getvalue())
        self.assertIn("Coverage not reported", err.getvalue())



    def test_planned_cohort_lists_denominators_but_cannot_claim_a_result(self):
        plan = module_path.resolve().parents[2] / "PARUX_EXECUTION_PLAN.md"
        scope = mod.planned_scope(plan)
        self.assertFalse(scope["frozen"])
        self.assertEqual("NOT RUN", scope["initialNativeStatus"])
        self.assertEqual(scope["scenarioCount"], sum(scope["scenarioCountByArea"].values()))
        self.assertGreaterEqual(scope["scenarioCount"], 17)
        self.assertTrue({"training", "gaming", "corporate", "android"}.issubset(scope["scenarioCountByArea"]))
        self.assertTrue(all(not row["results"] and row["workloadSha256"] is None
                            for row in scope["starterScenarios"]))
        self.assertNotIn("coverage", scope)
        self.manifest["scenarios"] = scope["starterScenarios"]
        with self.assertRaises(ValueError):
            self.report()

    def test_canonical_scope_keeps_distinct_creation_editing_and_recovery_outcomes(self):
        plan = module_path.resolve().parents[2] / "PARUX_EXECUTION_PLAN.md"
        scope = mod.planned_scope(plan)
        areas = {row["id"]: row["area"] for row in scope["starterScenarios"]}
        expected = {
            "chat-interrupt-reopen": "local-ai",
            "media-image-local": "media",
            "media-mask-local": "media",
            "media-image-crop-copy": "media",
            "media-video-from-reference": "media",
            "media-video-from-speech": "media",
            "media-video-trim-copy": "media",
            "media-print-revision": "media",
            "media-interactive-artifact-edit": "media",
            "automation-visual-editor": "automation",
            "automation-stop-recover": "automation",
            "corporate-role-revoke": "corporate",
            "gaming-ai-resource-handoff": "gaming",
            "android-paired-control": "android",
            "android-paired-recover": "android",
        }
        self.assertEqual(expected, {identifier: areas.get(identifier) for identifier in expected})

    def test_planned_scope_refuses_duplicates_and_trailing_rows_after_a_gap(self):
        header = "### Initial Windows breadth cohort\n| Outcome ID | Area | Plan | Comparable outcome |\n|---|---|---|---|\n"
        row = "| feature-one | media | BIC-13 | Produce an exact image. |\n"
        target = self.root / "plan.md"
        for malformed in (header + row + row,
                          header + row + "\n| feature-two | media | BIC-13 | Edit an image. |\n",
                          header):
            with self.subTest(malformed=malformed):
                target.write_text(malformed, encoding="utf-8")
                with self.assertRaises(ValueError):
                    mod.planned_scope(target)

    def test_listing_planned_scope_runs_without_a_manifest_or_evidence(self):
        from contextlib import redirect_stdout
        from io import StringIO
        from unittest.mock import patch
        out = StringIO()
        with patch("sys.argv", ["coverage", "--list-planned"]), redirect_stdout(out):
            self.assertEqual(0, mod.main())
        self.assertEqual("initial Windows cohort only", json.loads(out.getvalue())["scope"])


if __name__ == "__main__":
    unittest.main()
