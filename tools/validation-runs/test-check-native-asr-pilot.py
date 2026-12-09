"""Offline and synthetic tests for the fixed native ASR pilot input checker."""
from contextlib import redirect_stderr, redirect_stdout
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import struct
import tempfile
import unittest
from unittest.mock import patch
import zipfile


path = Path(__file__).with_name("check-native-asr-pilot.py")
spec = importlib.util.spec_from_file_location("check_native_asr_pilot", path)
pilot = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pilot)


def pin(data):
    return len(data), hashlib.sha256(data).hexdigest()


class CheckPilotTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)

    def verify_model(self, payload, expected):
        path = self.root / "example.gguf"
        path.write_bytes(payload)
        with patch.object(pilot, "MODEL_PIN", expected), path.open("rb") as stream:
            return pilot.verify_model(stream)

    def make_archive(self, machine=b"\x64\x86", notice=True):
        exe = bytearray(256)
        exe[:2] = b"MZ"
        struct.pack_into("<I", exe, 60, 128)
        exe[128:134] = b"PE\0\0" + machine
        path = self.root / "example.zip"
        root = pilot.RUNTIME_STEM + "/"
        with zipfile.ZipFile(path, "w") as archive:
            archive.writestr(root + "bin/nemo-speech.exe", exe)
            archive.writestr(root + "share/licenses/nemo-speech/LICENSE", "synthetic license")
            archive.writestr(root + "share/licenses/nemo-speech/NOTICE", "synthetic notice" if notice else "")
            for i in range(79):
                archive.writestr(root + f"fixtures/{i}", b"")
        return path

    def test_archive_only_check_leaves_model_and_native_validation_unrun(self):
        archive = self.make_archive()
        output = io.StringIO()
        with patch.object(pilot, "RUNTIME_PIN", pin(archive.read_bytes())), redirect_stdout(output):
            with patch("sys.argv", ["checker", "--archive", str(archive)]):
                self.assertEqual(pilot.main(), 0)
        report = json.loads(output.getvalue())
        self.assertEqual(report["runtimeInput"]["status"], "PASS")
        self.assertEqual(report["modelInput"]["status"], "NOT RUN")
        self.assertEqual(report["nativeValidation"], "NOT RUN")
        self.assertEqual(list(self.root.iterdir()), [archive])

    def test_even_pinned_wrong_machine_or_missing_notices_are_refused(self):
        for machine, notice in ((b"\x4c\x01", True), (b"\x64\x86", False)):
            with self.subTest(machine=machine, notice=notice):
                archive = self.make_archive(machine, notice)
                with patch.object(pilot, "RUNTIME_PIN", pin(archive.read_bytes())), archive.open("rb") as stream:
                    with self.assertRaises(ValueError):
                        pilot.verify_runtime(stream)

    def test_modified_archive_is_refused_without_a_success_record(self):
        archive = self.make_archive()
        data = archive.read_bytes()
        archive.write_bytes(bytes([data[0] ^ 1]) + data[1:])
        output = io.StringIO()
        with patch.object(pilot, "RUNTIME_PIN", pin(data)), redirect_stdout(output), redirect_stderr(io.StringIO()):
            with patch("sys.argv", ["checker", "--archive", str(archive)]):
                self.assertEqual(pilot.main(), 2)
        self.assertEqual(output.getvalue(), "")

    def test_model_requires_exact_bytes_and_v3_header(self):
        good = b"GGUF\x03\0\0\0synthetic"
        wrong_version = b"GGUF\x02" + good[5:]
        self.assertEqual(self.verify_model(good, pin(good))["status"], "PASS")
        for payload, expected in ((wrong_version, pin(wrong_version)), (wrong_version, pin(good)), (good + b"\0", pin(good))):
            with self.subTest(payload=payload, expected=expected):
                with self.assertRaises(ValueError):
                    self.verify_model(payload, expected)


if __name__ == "__main__":
    unittest.main()
