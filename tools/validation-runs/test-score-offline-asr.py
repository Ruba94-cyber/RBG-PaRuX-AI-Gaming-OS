"""Regression cases for the private paired ASR scoring command."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).with_name("score-offline-asr.py")


class PairedAsrScoringTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.manifest_path = self.root / "private.json"
        self.manifest = {
            "conditionsSha256": "7" * 64,
            "baseline": {"id": "current", "runtimeSha256": "1" * 64, "modelSha256": "2" * 64,
                         "configSha256": "5" * 64},
            "candidate": {"id": "trial", "runtimeSha256": "3" * 64, "modelSha256": "4" * 64,
                          "configSha256": "6" * 64},
            "cases": [
                self.case("it", "L’acqua è fredda.", "L'acqua e fredda, oggi", "L'acqua e\u0300 fredda."),
                self.case("en", "The door is open", "The door is", "The door is open now"),
            ],
        }

    def run_cli(self, *args, exit_code=0):
        self.manifest_path.write_text(json.dumps(self.manifest, ensure_ascii=False), encoding="utf-8")
        result = subprocess.run([sys.executable, str(SCRIPT), str(self.manifest_path), "--evidence-root",
                                 str(self.root), *args], capture_output=True, text=True, check=False)
        self.assertEqual(exit_code, result.returncode, result.stderr)
        if exit_code:
            self.assertEqual("", result.stdout)
            self.assertNotIn(str(self.root), result.stderr)
        else:
            return json.loads(result.stdout)

    def pin(self, name, data):
        (self.root / name).write_bytes(data)
        return {"file": name, "sha256": hashlib.sha256(data).hexdigest()}

    def output(self, name, data):
        return {"status": "COMPLETE", "transcript": self.pin(name, data)}

    def case(self, language, ref, left, right):
        return {"id": language + "-clip", "language": language,
                "audio": self.pin(language + ".wav", ("inert fixture " + language).encode()),
                "reference": self.pin(language + "-ref.txt", ref.encode("utf-8")),
                "outputs": {"baseline": self.output(language + "-left.txt", left.encode("utf-8")),
                            "candidate": self.output(language + "-right.txt", right.encode("utf-8"))}}

    def test_freeze_and_score_weight_by_reference_length(self):
        frozen = self.run_cli("--freeze")
        self.assertNotIn("wordErrorRate", frozen)
        result = self.run_cli("--expected-cohort", frozen["cohortSha256"])
        self.assertEqual(result["nativeValidation"], "NOT ATTESTED")
        self.assertEqual(result["timingAndMemory"], "NOT MEASURED")
        wer = result["wordErrorRate"]
        self.assertEqual(0, wer["it"]["candidateEdits"])
        self.assertEqual(25, wer["en"]["candidateWerPercent"])
        self.assertEqual({"referenceWords": 7, "baselineEdits": 3, "candidateEdits": 1,
                          "baselineWerPercent": 42.857, "candidateWerPercent": 14.286}, wer["overall"])
        self.assertNotIn("fredda", json.dumps(result))

    def test_changed_reference_runtime_or_audio_refuses_frozen_comparison(self):
        expected = self.run_cli("--freeze")["cohortSha256"]
        self.manifest["cases"][0]["reference"] = self.pin("it-ref.txt", b"Different")
        self.run_cli("--expected-cohort", expected, exit_code=2)
        expected = self.run_cli("--freeze")["cohortSha256"]
        self.manifest["candidate"]["runtimeSha256"] = "9" * 64
        self.run_cli("--expected-cohort", expected, exit_code=2)
        expected = self.run_cli("--freeze")["cohortSha256"]
        self.manifest["conditionsSha256"] = "8" * 64
        self.run_cli("--expected-cohort", expected, exit_code=2)
        (self.root / "it.wav").write_bytes(b"Changed")
        self.run_cli("--freeze", exit_code=2)

    def test_empty_successful_output_counts_as_deletions_missing_output_never_scores(self):
        self.manifest["cases"][0]["outputs"] = None
        expected = self.run_cli("--freeze")["cohortSha256"]
        self.run_cli("--expected-cohort", expected, exit_code=2)
        self.manifest["cases"][0]["outputs"] = {
            "baseline": self.output("baseline.txt", b""), "candidate": self.output("candidate.txt", b""),
        }
        result = self.run_cli("--expected-cohort", expected)["wordErrorRate"]
        self.assertEqual(100, result["it"]["baselineWerPercent"])
        self.assertEqual(100, result["it"]["candidateWerPercent"])
        self.manifest["cases"][0]["outputs"]["candidate"]["status"] = "TIMEOUT"
        self.run_cli("--expected-cohort", expected, exit_code=2)
        self.manifest["cases"][0]["outputs"]["candidate"]["status"] = "COMPLETE"
        (self.root / "candidate.txt").write_bytes(b"Changed")
        self.run_cli("--expected-cohort", expected, exit_code=2)

    def test_repeated_recording_or_absent_language_refuses_freeze(self):
        other = self.manifest["cases"][1]
        previous_audio = other["audio"]
        other["audio"] = self.manifest["cases"][0]["audio"]
        self.run_cli("--freeze", exit_code=2)
        other["audio"] = previous_audio
        other["language"] = "it"
        self.run_cli("--freeze", exit_code=2)

    def test_traversal_and_linked_evidence_refused(self):
        record = self.manifest["cases"][0]["audio"]
        record["file"] = "../it.wav"
        self.run_cli("--freeze", exit_code=2)
        try:
            (self.root / "link.wav").symlink_to(self.root / "it.wav")
        except OSError:
            self.skipTest("symbolic links not permitted in this environment")
        record["file"] = "link.wav"
        self.run_cli("--freeze", exit_code=2)

    def test_excessive_or_invalid_utf8_and_control_text_refused(self):
        expected = self.run_cli("--freeze")["cohortSha256"]
        for invalid in (b"word " * 257, b"\xff", "ab\u200bcd".encode()):
            with self.subTest(invalid=invalid[:12]):
                self.manifest["cases"][0]["outputs"]["candidate"] = self.output("candidate.txt", invalid)
                self.run_cli("--expected-cohort", expected, exit_code=2)


if __name__ == "__main__":
    unittest.main()
