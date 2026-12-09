#!/usr/bin/env python3
"""Synthetic preparation and rejection fixtures; never runs a native runtime."""
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import stat
import struct
import tempfile
import unittest
from unittest.mock import patch
import wave
import zipfile

spec = importlib.util.spec_from_file_location(
    "native_asr_preparation", Path(__file__).with_name("prepare-native-asr-pilot.py"))
prepare = importlib.util.module_from_spec(spec)
spec.loader.exec_module(prepare)


def pe_header():
    result = bytearray(128)
    result[:2] = b"MZ"
    struct.pack_into("<I", result, 60, 64)
    result[64:70] = b"PE\0\0\x64\x86"
    return bytes(result)


def wav_bytes():
    sink = io.BytesIO()
    with wave.open(sink, "wb") as w:
        w.setparams((1, 2, 16000, 0, "NONE", "not compressed"))
        w.writeframes(b"\0\0" * 24)
    return sink.getvalue()


def sample_archive(extra=None):
    raw = io.BytesIO()
    root = prepare.pins.RUNTIME_STEM + "/"
    with zipfile.ZipFile(raw, "w") as archive:
        archive.writestr(root, b"")
        archive.writestr(root + "bin/nemo-speech.exe", pe_header())
        archive.writestr(root + "share/licenses/nemo-speech/LICENSE", b"fixture only")
        archive.writestr(root + "share/licenses/nemo-speech/NOTICE", b"fixture only")
        for i in range(78):
            archive.writestr(root + f"bin/fixture-{i}.dll", b"fixture only")
        if extra is not None:
            extra(archive, root)
    return raw.getvalue()


class PreparationTests(unittest.TestCase):
    def setUp(self):
        self.parent = tempfile.TemporaryDirectory()
        self.addCleanup(self.parent.cleanup)
        self.root = Path(self.parent.name).resolve()
        self.runtime = self.root / "source.zip"
        self.model = self.root / "source.gguf"
        self.audio = self.root / "source.wav"
        self.out = self.root / "prepared"
        self.runtime.write_bytes(sample_archive())
        self.model.write_bytes(b"GGUF\x03\0\0\0" + b"fixture only")
        self.audio.write_bytes(wav_bytes())
        for field, asset in (("MODEL_PIN", self.model), ("RUNTIME_PIN", self.runtime)):
            data = asset.read_bytes()
            p = patch.object(prepare.pins, field, (len(data), hashlib.sha256(data).hexdigest()))
            p.start()
            self.addCleanup(p.stop)

    def test_exact_inputs_are_staged_with_no_execution_or_source_paths(self):
        evidence = prepare.prepare(self.runtime, self.model, self.audio, self.out)
        self.assertEqual(evidence["status"], "PREPARED")
        self.assertEqual(evidence["nativeValidation"], "NOT RUN")
        self.assertEqual(evidence["osEgressValidation"], "NOT RUN")
        self.assertFalse(evidence["downloadsStarted"])
        self.assertEqual((self.out / "input.wav").read_bytes(), self.audio.read_bytes())
        self.assertEqual((self.out / "model.gguf").read_bytes(), self.model.read_bytes())
        self.assertEqual((self.out / "runtime/bin/nemo-speech.exe").read_bytes(), pe_header())
        self.assertFalse((self.out / "transcript.txt").exists())
        self.assertEqual(json.loads((self.out / "prepared.json").read_text()), evidence)
        self.assertNotIn(str(self.root), json.dumps(evidence))
        self.assertIn("./model.gguf", evidence["windowsCommand"])

    def test_existing_destination_is_unchanged(self):
        self.out.mkdir()
        (self.out / "sentinel.txt").write_text("unchanged")
        with self.assertRaises(FileExistsError):
            prepare.prepare(self.runtime, self.model, self.audio, self.out)
        self.assertEqual([x.name for x in self.out.iterdir()], ["sentinel.txt"])
        self.assertEqual((self.out / "sentinel.txt").read_text(), "unchanged")

    def test_same_size_model_change_never_produces_a_prepared_receipt(self):
        data = bytearray(self.model.read_bytes())
        data[-1] ^= 1
        self.model.write_bytes(data)
        with self.assertRaisesRegex(ValueError, "digest"):
            prepare.prepare(self.runtime, self.model, self.audio, self.out)
        self.assertFalse((self.out / "prepared.json").exists())
        self.assertFalse((self.out / "runtime").exists())

    def test_truncated_wav_fails_before_creating_output(self):
        self.audio.write_bytes(self.audio.read_bytes()[:-2])
        with self.assertRaisesRegex(ValueError, "PCM16"):
            prepare.prepare(self.runtime, self.model, self.audio, self.out)
        self.assertFalse(self.out.exists())

    def test_reparse_or_linked_output_parent_is_refused(self):
        alias = self.root / "alias"
        try:
            alias.symlink_to(self.root, target_is_directory=True)
        except OSError as exc:
            self.skipTest(f"link creation unavailable: {type(exc).__name__}")
        with self.assertRaisesRegex(ValueError, "ordinary directories|ordinary local"):
            prepare.prepare(self.runtime, self.model, self.audio, alias / "new")
        self.assertFalse((self.root / "new").exists())

    def test_runtime_aliases_reserved_names_and_traversal_are_refused(self):
        extras = [
            lambda z, root: z.writestr(root + "../outside.dll", b"x"),
            lambda z, root: z.writestr(root + "bin/CON.txt", b"x"),
            lambda z, root: z.writestr(root + "BIN/another.dll", b"x"),
            lambda z, root: z.writestr(root + "bin/fixture-0.dll/child.txt", b"x"),
        ]
        for add in extras:
            with self.subTest(add=add), zipfile.ZipFile(io.BytesIO(sample_archive(add))) as archive:
                with self.assertRaises(ValueError):
                    prepare.runtime_members(archive, prepare.pins.RUNTIME_STEM)

    def test_runtime_symbolic_links_are_refused(self):
        def add(archive, root):
            row = zipfile.ZipInfo(root + "bin/link.dll")
            row.create_system = 3
            row.external_attr = (stat.S_IFLNK | 0o777) << 16
            archive.writestr(row, "elsewhere.dll")
        with zipfile.ZipFile(io.BytesIO(sample_archive(add))) as archive:
            with self.assertRaisesRegex(ValueError, "nonregular"):
                prepare.runtime_members(archive, prepare.pins.RUNTIME_STEM)


if __name__ == "__main__":
    unittest.main()
