from contextlib import redirect_stdout, redirect_stderr
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest
from types import SimpleNamespace
from unittest.mock import patch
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

    def invoke_cli(self, candidate, root, tool):
        stdout, stderr = io.StringIO(), io.StringIO()
        argv = ["inspect", str(candidate), "--source-commit", COMMIT, "--build-tools", str(root),
                "--java", "inert-java"]
        with patch("sys.argv", argv), patch.object(INSPECTOR, "run", tool), redirect_stdout(stdout), redirect_stderr(stderr):
            try:
                code = INSPECTOR.main()
            except SystemExit as failure:
                code = failure.code
        return code, stdout.getvalue(), stderr.getvalue()

    def test_tools_share_a_private_byte_exact_copy_and_leave_no_temporary_artifact(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            candidate = root / "unsigned-fixture.apk"
            self.fixture(candidate, COMMIT)
            original = candidate.read_bytes()
            paths = []

            def tool(arguments):
                observed = Path(arguments[-1])
                self.assertEqual(original, observed.read_bytes())
                paths.append(observed)
                if len(paths) == 1:
                    return SimpleNamespace(returncode=0, stdout=self.badging, stderr="")
                return SimpleNamespace(returncode=1, stdout="DOES NOT VERIFY",
                                       stderr="Missing META-INF/MANIFEST.MF")

            code, text, error = self.invoke_cli(candidate, root, tool)
            self.assertEqual(0, code, error)
            report = json.loads(text)
            self.assertEqual(2, len(paths))
            self.assertEqual(paths[0], paths[1])
            self.assertNotEqual(candidate, paths[0])
            self.assertFalse(paths[0].exists())
            self.assertEqual(candidate.name, report["apk"])
            self.assertEqual(hashlib.sha256(original).hexdigest(), report["sha256"])
            self.assertEqual("NOT RUN", report["pairedDeviceAcceptance"])

    def test_invalid_source_marker_does_not_reach_either_tool(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            candidate = root / "unsigned-fixture.apk"
            self.fixture(candidate, "b" * 40)

            def unreachable(_):
                self.fail("Invalid source reached a tool")

            code, text, error = self.invoke_cli(candidate, root, unreachable)
            self.assertEqual(2, code)
            self.assertEqual("", text)
            self.assertIn("marker was not found", error)
            self.assertNotIn(str(root), error)

    @property
    def badging(self):
        return ("package: name='com.parux.android' versionCode='33' versionName='4.10.0'\n"
                "sdkVersion:'26'\ntargetSdkVersion:'35'\n")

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
