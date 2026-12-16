"""Portable synthetic tests; they never run PaRuX or certify Windows."""
from pathlib import Path
import shutil
import tempfile
import unittest

from check_synthetic_clip import CheckError, create_fixture, encode_scenes, run_ffmpeg, scene_inputs, verify


FFMPEG = shutil.which("ffmpeg")


@unittest.skipUnless(FFMPEG and shutil.which("ffprobe"), "FFmpeg and FFprobe are required")
class SyntheticClipTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.root = Path(temp.name).resolve()
        cls.fixture = create_fixture(FFMPEG, cls.root / "fixture")
        for name, scenes in {
            "candidate": (("red", 440), ("blue", 880)),
            "reversed": (("blue", 880), ("red", 440)),
            "wrong_tone": (("red", 440), ("blue", 660)),
            "silent": (("red", 0), ("blue", 0)),
        }.items():
            encode_scenes(FFMPEG, cls.root / f"{name}.mp4", scene_inputs(scenes))
        run_ffmpeg(FFMPEG, ["-n", "-i", str(cls.root / "fixture" / "source.mp4"),
            "-filter_complex_threads", "1", "-filter_complex",
            "[0:v]split[v0][v1];[0:a]asplit[a0][a1];"
            "[v0]trim=start=0:end=1,setpts=PTS-STARTPTS[red];"
            "[v1]trim=start=2:end=3,setpts=PTS-STARTPTS[blue];"
            "[a0]atrim=start=0:end=1,asetpts=PTS-STARTPTS[lo];"
            "[a1]atrim=start=2:end=3,asetpts=PTS-STARTPTS[hi];"
            "[red][lo][blue][hi]concat=n=2:v=1:a=1[v][a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-threads:v", "1",
            "-c:a", "aac", str(cls.root / "selected.mp4")])
        run_ffmpeg(FFMPEG, ["-n", "-i", str(cls.root / "candidate.mp4"),
            "-c:v", "copy", "-an", str(cls.root / "no_track.mp4")])

    def test_correct_order_and_tones(self):
        report = verify(FFMPEG, self.root / "candidate.mp4", "tones")
        self.assertEqual(report, {"videoSamples": 16, "audio": "tones", "nativePublication": "NOT RUN"})

    def test_independently_cut_candidate_from_fixture(self):
        self.assertEqual(verify(FFMPEG, self.root / "selected.mp4", "tones")["videoSamples"], 16)

    def test_source_has_omitted_middle_and_is_not_candidate(self):
        self.assertEqual(self.fixture["retainSeconds"], [[0, 1], [2, 3]])
        with self.assertRaisesRegex(CheckError, "sixteen"):
            verify(FFMPEG, self.root / "fixture" / "source.mp4", "tones")

    def test_fixture_refuses_to_replace_directory(self):
        before = (self.root / "fixture" / "source.mp4").read_bytes()
        with self.assertRaises(FileExistsError):
            create_fixture(FFMPEG, self.root / "fixture")
        self.assertEqual(before, (self.root / "fixture" / "source.mp4").read_bytes())

    def test_reversed_order_fails_at_video(self):
        with self.assertRaisesRegex(CheckError, "red then blue"):
            verify(FFMPEG, self.root / "reversed.mp4", "tones")

    def test_right_colors_wrong_audio_fails(self):
        with self.assertRaisesRegex(CheckError, "440 Hz then 880 Hz"):
            verify(FFMPEG, self.root / "wrong_tone.mp4", "tones")

    def test_absence_is_not_silence(self):
        self.assertEqual(verify(FFMPEG, self.root / "no_track.mp4", "absent")["audio"], "absent")
        self.assertEqual(verify(FFMPEG, self.root / "silent.mp4", "silent")["audio"], "silent")
        with self.assertRaisesRegex(CheckError, "no audio stream"):
            verify(FFMPEG, self.root / "silent.mp4", "absent")
        with self.assertRaises(CheckError):
            verify(FFMPEG, self.root / "no_track.mp4", "silent")
        with self.assertRaisesRegex(CheckError, "silent audio track"):
            verify(FFMPEG, self.root / "candidate.mp4", "silent")

    def test_link_does_not_decode(self):
        link = self.root / "link.mp4"
        try:
            link.symlink_to(self.root / "candidate.mp4")
        except OSError:
            self.skipTest("The current user cannot create a test symlink.")
        with self.assertRaisesRegex(CheckError, "regular local synthetic MP4"):
            verify(FFMPEG, link, "tones")


if __name__ == "__main__":
    unittest.main()
