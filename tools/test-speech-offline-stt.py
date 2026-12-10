"""Exercise the shipped local resolver without running Transformers or fetching a model."""
import contextlib
import hashlib
import io
import os
from pathlib import Path
import tempfile
from types import ModuleType, SimpleNamespace
import unittest
from unittest.mock import patch

SOURCE = Path(__file__).resolve().parents[1] / "src/PaRuX.Server/SpeechService.cs"
script = SOURCE.read_text(encoding="utf-8").split('const string ScriptSource = @"', 1)[1]
script = script.split('\n";', 1)[0].replace('""', '"')
fragment, modes = script.split("if mode == 'transcribe':", 1)
modes = "if mode == 'transcribe':" + modes


class MissingCache(Exception):
    pass


class SpeechLocalCacheTest(unittest.TestCase):
    def setUp(self):
        tree = tempfile.TemporaryDirectory()
        self.addCleanup(tree.cleanup)
        self.snapshot = Path(tree.name)
        self.scope = {}
        with patch("sys.argv", ["fixture", "transcribe"]):
            exec(compile(fragment, str(SOURCE), "exec"), self.scope)
        exact = self.scope["_STT_CACHE_FILES"]
        self.assertIn("model.safetensors", exact)
        self.assertIn("processor_config.json", exact)
        self.assertNotIn("parakeet-tdt-0.6b-v3.nemo", exact)
        payload = b"fixture data"
        self.assertEqual((2508311120, "sha256", "3a2026366188c8c68598edbbff92f8d11590a08e0ae2e6775544e7b07d6a5e11"),
                         exact["model.safetensors"])
        self.assets = {}
        for name, (_, kind, _) in exact.items():
            value = (hashlib.sha256(payload) if kind == "sha256"
                     else hashlib.sha1(b"blob 12\0" + payload, usedforsecurity=False))
            self.assets[name] = (len(payload), kind, value.hexdigest())
            (self.snapshot / name).write_bytes(payload)
        self.scope["_STT_CACHE_FILES"] = self.assets

    def runtime(self, available=True, cuda=True):
        hub = ModuleType("huggingface_hub")
        errors = ModuleType("huggingface_hub.errors")
        transformers = ModuleType("transformers")
        torch = ModuleType("torch")
        errors.LocalEntryNotFoundError = MissingCache
        self.downloads, self.loads = [], []

        def snapshot_download(**options):
            self.downloads.append(options)
            self.assertEqual({
                "repo_id": "nvidia/parakeet-tdt-0.6b-v3",
                "revision": self.scope["_STT_COMPATIBILITY_REVISION"],
                "local_files_only": True, "token": False, "allow_patterns": list(self.assets)
            }, options)
            if not available:
                raise MissingCache()
            return str(self.snapshot)

        def pipeline(task, **options):
            self.loads.append((task, options))
            return "fixture recognizer"

        hub.snapshot_download = snapshot_download
        transformers.pipeline = pipeline
        torch.cuda = SimpleNamespace(is_available=lambda: cuda)
        return patch.dict("sys.modules", {
            "huggingface_hub": hub, "huggingface_hub.errors": errors,
            "transformers": transformers, "torch": torch
        })

    def test_existing_local_snapshot_uses_cuda_or_prioritizes_compatibility_on_cpu(self):
        for cuda in (True, False):
            with self.subTest(cuda=cuda), self.runtime(cuda=cuda):
                self.assertEqual("fixture recognizer", self.scope["load_stt"]())
                self.assertEqual([("automatic-speech-recognition", {
                    "model": str(self.snapshot),
                    "device": 0 if cuda else -1,
                    "trust_remote_code": False, "token": False,
                    "model_kwargs": {"local_files_only": True, "use_safetensors": True},
                })], self.loads)

    def test_neither_a_miss_nor_a_partial_cache_tries_to_load_or_download_a_model(self):
        for available in (False, True):
            with self.subTest(available=available), self.runtime(available=available):
                if available:
                    (self.snapshot / "processor_config.json").unlink()
                with self.assertRaisesRegex(RuntimeError, "compatible local speech-to-text model is unavailable"):
                    self.scope["load_stt"]()
                self.assertEqual([], self.loads)
                self.assertEqual(1, len(self.downloads))

    def test_same_size_corruption_refuses_weights_and_regular_git_metadata(self):
        for name in ("model.safetensors", "tokenizer.json"):
            with self.subTest(asset=name), self.runtime():
                file = self.snapshot / name
                before = file.stat()
                file.write_bytes(b"fixture Data")
                os.utime(file, ns=(before.st_atime_ns, before.st_mtime_ns))
                with self.assertRaisesRegex(RuntimeError, "compatible local speech-to-text model is unavailable"):
                    self.scope["load_stt"]()
                self.assertEqual([], self.loads)
                file.write_bytes(b"fixture data")

    def test_valid_symlinked_hub_blob_is_accepted_when_supported(self):
        asset = self.snapshot / "model.safetensors"
        blob = self.snapshot / "cache-blob"
        asset.rename(blob)
        try:
            asset.symlink_to(blob.name)
        except (OSError, NotImplementedError):
            self.skipTest("local filesystem does not support symlinks")
        with self.runtime():
            self.assertEqual("fixture recognizer", self.scope["load_stt"]())

    def test_warm_worker_emits_only_typed_redacted_refusal(self):
        out = io.StringIO()
        err = io.StringIO()
        self.scope["mode"] = "worker-transcribe"
        with self.runtime(available=False), contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            with self.assertRaises(SystemExit) as failure:
                exec(compile(modes, str(SOURCE), "exec"), self.scope)
        self.assertEqual(1, failure.exception.code)
        self.assertEqual('{"ready": false, "code": "local_stt_assets_unavailable"}\n', out.getvalue())
        self.assertEqual("", err.getvalue())
        self.assertEqual([], self.loads)

    def test_digest_can_stream_across_multiple_blocks(self):
        payload = b"a" * (1024 * 1024) + b"tail"
        asset = self.snapshot / "model.safetensors"
        asset.write_bytes(payload)
        self.assets[asset.name] = (len(payload), "sha256", hashlib.sha256(payload).hexdigest())
        with self.runtime():
            self.assertEqual("fixture recognizer", self.scope["load_stt"]())


if __name__ == "__main__":
    unittest.main()
