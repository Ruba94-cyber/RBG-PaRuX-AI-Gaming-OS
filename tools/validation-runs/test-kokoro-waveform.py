"""Offline waveform contract cases using NumPy and in-memory model outputs."""

import ast
import base64
import contextlib
import io
import json
import sys
import time
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import numpy as np

HERE = Path(__file__).resolve().parent
SERVER = HERE.parents[1] / "src" / "PaRuX.Server"


def source(file, start, end):
    return (SERVER / file).read_text(encoding="utf-8").split(start, 1)[1].split(end, 1)[0].strip()


def policy_namespace():
    worker = {}
    exec(source("OfflineKokoroWorkerPolicy.cs", 'PythonSource = """', '\n""";'), worker)
    # This fixture supplies waveforms, not phonemizers, model packs or downloads.
    worker["require_local_kokoro_phonemizer"] = lambda _: None
    worker["is_local_kokoro_asset_failure"] = lambda _: False
    return worker


VALID = np.array([-.5, 0, .5], dtype=np.float32)


class KokoroWaveformTests(unittest.TestCase):
    def stream(self, audio_pieces):
        worker = policy_namespace()
        request = json.dumps({"apiVersion": "1", "op": "synthesize", "id": "wave-fixture", "text": "Test."})
        kokoro = SimpleNamespace(KPipeline=lambda **_: lambda *_, **_options: (
            ("test", "fixture", audio) for audio in audio_pieces))
        output = io.StringIO()
        with patch.dict("sys.modules", {"kokoro": kokoro}), patch("sys.stdin", io.StringIO(request + "\n")), contextlib.redirect_stdout(output):
            exec(source("ContinuousTtsWorker.cs", 'PythonScriptSource = """', '\n""";'), worker)
        frames = [json.loads(line) for line in output.getvalue().splitlines()]
        self.assertEqual("ready", frames.pop(0)["type"])
        return frames

    def buffered(self, audio_pieces):
        worker = policy_namespace()
        worker.update({"contextlib": contextlib, "sys": sys, "time": time})
        raw = source("SpeechService.cs", 'ScriptSource = @"', '\n";').replace('""', '"')
        func = next(item for item in ast.parse(raw).body if isinstance(item, ast.FunctionDef) and item.name == "synthesize")
        exec(compile(ast.Module(body=[func], type_ignores=[]), "<synthesis fixture>", "exec"), worker)
        written = []
        sf = SimpleNamespace(write=lambda _path, wave, rate: written.append((wave, rate)))
        pipeline = lambda **_: lambda *_, **_options: (("test", "fixture", audio) for audio in audio_pieces)
        with tempfile.TemporaryDirectory() as root:
            text_path = Path(root) / "fixture.txt"
            text_path.write_text("Test.", encoding="utf-8")
            result = worker["synthesize"](pipeline, sf, np, {}, str(text_path), "af_heart", "fixture.wav")
        return result, written

    def test_valid_audio_preserves_pcm_and_terminal_count(self):
        frames = self.stream([None, VALID, np.empty(0, dtype=np.float32)])
        self.assertEqual(["audio", "done"], [frame["type"] for frame in frames])
        self.assertEqual(3, frames[-1]["samples"])
        self.assertEqual([-16383, 0, 16383], np.frombuffer(base64.b64decode(frames[0]["base64"]), dtype="<i2").tolist())
        result, written = self.buffered([None, VALID])
        self.assertEqual(3 / 24000, result["duration"])
        np.testing.assert_array_equal(VALID, written[0][0])
        self.assertEqual(24000, written[0][1])

    def test_nonfinite_and_nonmono_never_become_playable_samples(self):
        for invalid in (
            np.array([np.nan], dtype=np.float32), np.array([np.inf], dtype=np.float32),
            np.array([1e300], dtype=np.float64), np.zeros((2, 4), dtype=np.float32),
        ):
            with self.subTest(dtype=str(invalid.dtype), shape=invalid.shape):
                self.assertEqual(["error"], [frame["type"] for frame in self.stream([invalid])])
                with self.assertRaisesRegex(ValueError, "returned"):
                    self.buffered([invalid])

    def test_no_samples_is_not_a_successful_export(self):
        self.assertEqual(["error"], [frame["type"] for frame in self.stream([None])])
        with self.assertRaisesRegex(ValueError, "no playable audio"):
            self.buffered([None, np.empty(0, dtype=np.float32)])

    def test_an_invalid_later_chunk_never_publishes_a_done_receipt(self):
        frames = self.stream([VALID, np.array([np.nan])])
        self.assertEqual(["audio", "error"], [frame["type"] for frame in frames])
        self.assertEqual([1, 2], [frame["sequence"] for frame in frames])


if __name__ == "__main__":
    unittest.main()
