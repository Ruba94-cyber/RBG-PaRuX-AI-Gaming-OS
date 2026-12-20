#!/usr/bin/env python3
"""Synthetic acceptance fixtures; no PaRuX process, Core, GPU, Windows or network."""

import importlib.util
import json
from pathlib import Path
import shutil
import tempfile
import unittest
import uuid
import wave

CLI = Path(__file__).with_name("run-storyboard-recovery.py")
spec = importlib.util.spec_from_file_location("storyboard_ac", CLI)
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)
FFMPEG = shutil.which("ffmpeg")


def fake_receipt(path, order, size=1, digest="f" * 64):
    value = {"SchemaVersion": 1, "Kind": "verified-ordered-local-clips", "Assembly": "not-run",
             "CoreReceiptVerified": True, "Clips": [{
                 "Order": order, "SceneId": uuid.uuid4().hex, "RevisionId": uuid.uuid4().hex, "JobId": uuid.uuid4().hex,
                 "MediaType": "video/mp4", "SizeBytes": size, "Sha256": digest, "StartImageSha256": uuid.uuid4().hex * 2,
             }]}
    path.write_text(json.dumps(value), encoding="utf-8")
    return value


class AcceptanceRecordTests(unittest.TestCase):
    def test_create_non_destructive_synthetic_reference_and_two_tones(self):
        with tempfile.TemporaryDirectory() as root:
            directory = Path(root, "new")
            runner.create_fixtures(directory)
            self.assertTrue((directory / "synthetic-character.png").read_bytes().startswith(b"\x89PNG\r\n\x1a\n"))
            for name in ("scene-A-440.wav", "scene-B-880.wav"):
                with wave.open(str(directory / name)) as pcm:
                    self.assertEqual((1, 2, 16000, 9600), (pcm.getnchannels(), pcm.getsampwidth(), pcm.getframerate(), pcm.getnframes()))
            with self.assertRaises(FileExistsError):
                runner.create_fixtures(directory)

    def test_native_observation_and_decoded_content_not_interchangeable(self):
        job = uuid.uuid4().hex
        states, gpu, complete, accepted = runner.record_observations(
            lambda question: job if "hidden" in question else "p", lambda _: None)
        self.assertTrue(complete)
        self.assertEqual(accepted, job)
        self.assertEqual(runner.summary({}, states, gpu, "NOT RUN")["status"], "NOT RUN")
        merged = runner.summary({}, states, "NOT RUN", "PASS")
        self.assertEqual(merged["status"], "MANUAL RECORD COMPLETE")
        self.assertEqual(merged["nativeAcceptance"], "NOT CERTIFIED")
        self.assertEqual(merged["gpuObservation"], "NOT RUN")
        states["explicitRecoveryNoRerender"] = "FAIL"
        self.assertEqual(runner.summary({}, states, "PASS", "PASS")["status"], "FAIL")

    def test_unavailable_or_retired_job_does_not_confirm_recovery(self):
        def answer(prompt):
            if "specific accepted" in prompt:
                return "b"
            if "reopening the same saved" in prompt.lower():
                return "q"
            return "p"
        states, gpu, complete, accepted = runner.record_observations(answer, lambda _: None)
        self.assertFalse(complete)
        self.assertIsNone(accepted)
        self.assertEqual(states["sameCoreFinishedBeforeRecovery"], "BLOCKED")
        self.assertEqual(states["explicitRecoveryNoRerender"], "NOT RUN")
        self.assertEqual(runner.summary({}, states, gpu, "PASS")["status"], "BLOCKED")

    def test_missing_accepted_job_cannot_be_promoted_by_a_later_recovery_claim(self):
        states, gpu, complete, job = runner.record_observations(lambda _: "p", lambda _: None)
        self.assertTrue(complete)
        self.assertIsNone(job)
        self.assertEqual(states["secondAcceptedBeforeDesktopClose"], "BLOCKED")
        self.assertEqual(states["explicitRecoveryNoRerender"], "BLOCKED")
        self.assertEqual(runner.summary({}, states, gpu, "PASS")["status"], "BLOCKED")

    def test_unverified_or_wrong_order_core_receipt_refused(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root, "scene.json")
            data = fake_receipt(path, 1)
            runner.verify_clip_receipt(path, 1, 1, "f" * 64)
            for order, size, digest in ((2, 1, "f"), (1, 2, "f"), (1, 1, "a")):
                with self.subTest(order=order, size=size, digest=digest), self.assertRaises(runner.CheckError):
                    runner.verify_clip_receipt(path, order, size, digest * 64)
            data["CoreReceiptVerified"] = False
            path.write_text(json.dumps(data), encoding="utf-8")
            with self.assertRaises(runner.CheckError):
                runner.verify_clip_receipt(path, 1, 1, "f" * 64)

    def test_duplicate_keys_are_not_normalized(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root, "scene.json")
            fake_receipt(path, 1)
            raw = path.read_text(encoding="utf-8")
            path.write_text(raw.replace('"SchemaVersion": 1', '"SchemaVersion": 1, "SchemaVersion": 1'), encoding="utf-8")
            with self.assertRaises(ValueError):
                runner.verify_clip_receipt(path, 1, 1, "f" * 64)


@unittest.skipUnless(FFMPEG and shutil.which("ffprobe"), "trusted fixture FFmpeg/FFprobe are unavailable")
class ActualDecodedContentTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        home = Path(temp.name)
        self.a, self.b, self.movie = [home / f"{name}.mp4" for name in ("red", "blue", "movie")]
        self.ra, self.rb = [home / f"{name}.json" for name in ("red", "blue")]
        for color, path in (("red", self.a), ("blue", self.b)):
            runner.run_ffmpeg(FFMPEG, ["-n", "-f", "lavfi", "-i", f"color=c={color}:s=320x180:r=24:d=1",
                "-c:v", "libx264", "-threads:v", "1", "-pix_fmt", "yuv420p", str(path)])
        fake_receipt(self.ra, 2, *runner.media_identity(self.a))
        fake_receipt(self.rb, 1, *runner.media_identity(self.b))

    def movie_fixture(self, colors=("blue", "red"), tones=(880, 440), narration="short"):
        tone_duration = 0.6 if narration == "short" else 1
        graph = ";".join(
            f"color=c={color}:s=1280x720:r=24:d=1[v{i}];"
            f"sine=f={tone}:sample_rate=48000:duration={tone_duration},apad=whole_dur=1[a{i}]"
            for i, (color, tone) in enumerate(zip(colors, tones)))
        graph += ";[v0][a0][v1][a1]concat=n=2:v=1:a=1[out0][out1]"
        runner.run_ffmpeg(FFMPEG, ["-n", "-f", "lavfi", "-i", graph,
            "-c:v", "libx264", "-threads:v", "1", "-pix_fmt", "yuv420p", "-c:a", "aac", str(self.movie)])

    def test_decoded_order_and_scene_tone_alignment(self):
        self.movie_fixture()
        decoded = runner.inspect_montage(FFMPEG, self.a, self.b, self.ra, self.rb, self.movie)
        self.assertEqual(decoded, {"decodedSceneOrder": "B,A", "decodedNarrationHz": [880, 440]})

    def test_different_native_job_refuses_even_exact_output_bytes(self):
        self.movie_fixture()
        with self.assertRaisesRegex(runner.CheckError, "originally reviewed"):
            runner.inspect_montage(FFMPEG, self.a, self.b, self.ra, self.rb, self.movie,
                                   reviewed_b_job=uuid.uuid4().hex)

    def test_swapped_scenes_fail_with_identical_duration_and_valid_audio(self):
        self.movie_fixture(colors=("red", "blue"))
        with self.assertRaisesRegex(runner.CheckError, "scene order"):
            runner.inspect_montage(FFMPEG, self.a, self.b, self.ra, self.rb, self.movie)

    def test_swapped_narration_fails_with_identical_duration_and_valid_video(self):
        self.movie_fixture(tones=(440, 880))
        with self.assertRaisesRegex(runner.CheckError, "intended scene"):
            runner.inspect_montage(FFMPEG, self.a, self.b, self.ra, self.rb, self.movie)

    def test_missing_silence_padding_fails_with_correct_tone_order(self):
        self.movie_fixture(narration="long")
        with self.assertRaisesRegex(runner.CheckError, "silence"):
            runner.inspect_montage(FFMPEG, self.a, self.b, self.ra, self.rb, self.movie)


if __name__ == "__main__":
    unittest.main()
