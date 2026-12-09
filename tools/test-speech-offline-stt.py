"""Exercise the shipped local resolver without running Transformers or fetching a model."""
from pathlib import Path
import tempfile
from types import ModuleType, SimpleNamespace
import unittest
from unittest.mock import patch

SOURCE = Path(__file__).resolve().parents[1] / "src/PaRuX.Server/SpeechService.cs"
fragment = SOURCE.read_text(encoding="utf-8").split('const string ScriptSource = @"', 1)[1]
fragment = fragment.split("if mode == 'transcribe':", 1)[0].replace('""', '"')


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
        self.sizes = {name: 12 for name in exact}
        self.scope["_STT_CACHE_FILES"] = self.sizes
        for name in self.sizes:
            (self.snapshot / name).write_bytes(b"fixture data")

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
                "local_files_only": True, "token": False, "allow_patterns": list(self.sizes)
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


if __name__ == "__main__":
    unittest.main()
