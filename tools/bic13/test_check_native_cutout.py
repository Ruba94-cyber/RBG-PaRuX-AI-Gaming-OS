from pathlib import Path
import tempfile
import unittest

from PIL import Image
from check_native_cutout import CheckError, read_png, verify


class NativeCutoutCheckerTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.source = self.root / "source.png"
        self.result = self.root / "result.png"
        self.foreground = (8, 8, 16, 16)
        self.background = (0, 0, 8, 8)
        image = Image.new("RGBA", (16, 16), (90, 130, 180, 255))
        image.putpixel((15, 2), (90, 130, 180, 42))
        image.save(self.source)
        _, self.sha = read_png(self.source, ("RGBA",))
        self.output = image.copy()
        self.output.paste((90, 130, 180, 0), self.background)

    def verify_output(self):
        self.output.save(self.result)
        return verify(self.source, self.result, self.sha, self.foreground, self.background)

    def test_exact_good_pixels(self):
        report = self.verify_output()
        self.assertEqual(report["foregroundRetained"], 1)
        self.assertEqual(report["backgroundRemoved"], 1)
        self.assertTrue(report["originalAlphaPreservationExercised"])
        self.assertEqual(report["runtimeModelAndHardware"], "NOT ATTESTED")

    def test_alpha_channel_without_cutout_fails(self):
        self.output, _ = read_png(self.source, ("RGBA",))
        with self.assertRaisesRegex(CheckError, "background turn transparent"):
            self.verify_output()

    def test_empty_cutout_fails_foreground(self):
        self.output.putalpha(0)
        with self.assertRaisesRegex(CheckError, "foreground must stay opaque"):
            self.verify_output()

    def test_original_digest_must_match(self):
        self.output.save(self.source)
        with self.assertRaisesRegex(CheckError, "SHA-256"):
            self.verify_output()

    def test_cannot_restore_opacity_outside_either_box(self):
        self.output.putpixel((15, 2), (90, 130, 180, 43))
        with self.assertRaisesRegex(CheckError, "increased alpha"):
            self.verify_output()

    def test_recolor_hidden_is_ok_recolor_visible_fails(self):
        self.output.putpixel((0, 0), (0, 0, 0, 0))
        self.verify_output()
        self.output.putpixel((15, 15), (0, 0, 0, 255))
        with self.assertRaisesRegex(CheckError, "recolored"):
            self.verify_output()

    def test_ambiguous_overlapping_reference_boxes_refused(self):
        self.background = (0, 0, 10, 10)
        with self.assertRaisesRegex(CheckError, "disjoint"):
            self.verify_output()

    def test_rgb_not_admitted_as_alpha_output(self):
        self.output = self.output.convert("RGB")
        with self.assertRaisesRegex(CheckError, "PNG mode"):
            self.verify_output()


if __name__ == "__main__":
    unittest.main()
