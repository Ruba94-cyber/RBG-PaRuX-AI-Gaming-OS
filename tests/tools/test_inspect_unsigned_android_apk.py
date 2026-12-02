import importlib.util
import io
from pathlib import Path
import tempfile
import unittest
import zipfile


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/inspect-unsigned-android-apk.py"
SPEC = importlib.util.spec_from_file_location("inspect_unsigned_android_apk", SCRIPT)
INSPECTOR = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(INSPECTOR)
COMMIT = "a14ef0b" * 5 + "91f48"


class UnsignedAndroidEvidenceTests(unittest.TestCase):
    def fixture(self, path, marker):
        with zipfile.ZipFile(path, "w") as archive:
            archive.writestr("AndroidManifest.xml", b"synthetic ZIP fixture, not an APK manifest")
            archive.writestr("classes.dex", b"\0" * (INSPECTOR.CHUNK - 4) + marker.encode("ascii"))

    def test_dex_source_corroboration_handles_a_chunk_boundary(self):
        with tempfile.TemporaryDirectory() as temp:
            p = Path(temp) / "technical.apk"
            self.fixture(p, COMMIT)
            e = INSPECTOR.read_artifact(p, COMMIT)
            self.assertEqual(e["sourceCommit"], COMMIT)
            self.assertEqual(e["sizeBytes"], p.stat().st_size)
            self.assertEqual(len(e["sha256"]), 64)

    def test_unrelated_dex_marker_does_not_confirm_source(self):
        with tempfile.TemporaryDirectory() as temp:
            p = Path(temp) / "technical.apk"
            self.fixture(p, COMMIT)
            with self.assertRaisesRegex(ValueError, "marker was not found"):
                INSPECTOR.read_artifact(p, "b" * 40)

    def test_unsigned_is_not_equivalent_to_any_signer_error(self):
        missing = "DOES NOT VERIFY\nERROR: Missing META-INF/MANIFEST.MF"
        INSPECTOR.verify_unsigned(1, missing)
        for code, msg in ((0, missing), (2, missing), (1, "DOES NOT VERIFY: I/O error")):
            with self.subTest(code=code, msg=msg), self.assertRaises(ValueError):
                INSPECTOR.verify_unsigned(code, msg)

    def test_short_or_growing_inputs_never_produce_a_measured_hash(self):
        for content in (b"12", b"1234"):
            with self.subTest(content=content), self.assertRaisesRegex(ValueError, "during inspection"):
                INSPECTOR.sha256_stream(io.BytesIO(content), 3)

    def test_exact_package_and_sdk_levels(self):
        badging = ("package: name='com.parux.android' versionCode='33' versionName='4.10.0'\n"
                   "sdkVersion:'26'\ntargetSdkVersion:'35'\n")
        e = INSPECTOR.parse_badging(badging, "com.parux.android")
        self.assertEqual((e["versionCode"], e["minSdk"], e["targetSdk"]), (33, 26, 35))
        with self.assertRaises(ValueError):
            INSPECTOR.parse_badging(badging, "other.app")


if __name__ == "__main__":
    unittest.main()
