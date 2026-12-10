"""Exercise the shipped local resolver without running Transformers or fetching a model."""
import contextlib
import hashlib
import io
import os
from pathlib import Path
import re
import tempfile
from types import ModuleType, SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "src/PaRuX.Server/SpeechService.cs"
MANIFEST = ROOT / "src/PaRuX.Contracts/LocalParakeetPack.cs"
service = SOURCE.read_text(encoding="utf-8")
script = service.split('const string ScriptSource = @"', 1)[1]
script = script.split('\n";', 1)[0].replace('""', '"')
fragment, modes = script.split("if mode == 'transcribe':", 1)
modes = "if mode == 'transcribe':" + modes


def load_manifest_fixture():
    # Keep this runner Python-only. Read the checked-in shared pin initializers,
    # not an independently maintained set. Unexpected layout is a test error.
    production_composition = r'OfflineKokoroWorkerPolicy.PythonSource+"\n"+LocalParakeetPack.RenderPythonManifest()+ScriptSource'
    if production_composition not in re.sub(r"\s+", "", service):
        raise AssertionError("SpeechService no longer composes its worker source from the shared manifest")

    source = MANIFEST.read_text(encoding="utf-8")

    def get_constant(name, pattern):
        match = re.search(rf'^\s*internal const string {name} = "({pattern})";$', source, re.MULTILINE)
        if not match:
            raise AssertionError(f"Unrecognized manifest constant: {name}")
        return match[1]

    table = re.search(r'Array\.AsReadOnly\(new LocalDepthAsset\[\]\s*\{\s*(.*?)\s*\}\);', source, re.DOTALL)
    if not table:
        raise AssertionError("Unrecognized shared pin table")
    assets = {}
    for row in table[1].splitlines():
        match = re.fullmatch(r'\s*new\("([a-z0-9._]+)", ([1-9][0-9]*), "([a-f0-9]+)", (true|false)\),?\s*', row)
        if not match:
            raise AssertionError("Unrecognized shared pin initializer")
        name, length, digest, lfs = match.groups()
        kind, width = ("sha256", 64) if lfs == "true" else ("git-blob", 40)
        if name in assets or len(digest) != width:
            raise AssertionError("Repeated or malformed shared pin")
        assets[name] = (int(length), kind, digest)
    if len(assets) != 6:
        raise AssertionError("The fixed speech worker must share exactly six pins")
    return {
        "_STT_REPO": get_constant("Repository", r"[A-Za-z0-9._-]+/[A-Za-z0-9._-]+"),
        "_STT_COMPATIBILITY_REVISION": get_constant("Revision", r"[a-f0-9]{40}"),
        "_STT_CACHE_FILES": assets,
    }


class MissingCache(Exception):
    pass


class SpeechLocalCacheTest(unittest.TestCase):
    def setUp(self):
        tree = tempfile.TemporaryDirectory()
        self.addCleanup(tree.cleanup)
        self.snapshot = Path(tree.name)
        self.scope = load_manifest_fixture()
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

    def runtime(self, available=True, cuda=True, before_open=None, run=None):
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
            if before_open is not None:
                before_open()
            return run or (lambda _: {"text": "fixture transcript"})

        hub.snapshot_download = snapshot_download
        transformers.pipeline = pipeline
        torch.cuda = SimpleNamespace(is_available=lambda: cuda)
        return patch.dict("sys.modules", {
            "huggingface_hub": hub, "huggingface_hub.errors": errors,
            "transformers": transformers, "torch": torch
        })

    def load_verified(self):
        asr = self.scope["load_stt"]()
        self.addCleanup(asr[1].close)
        return asr

    def replace_with_identical_bytes(self, name):
        path = self.snapshot / name
        replacement = self.snapshot / "replacement"
        replacement.write_bytes(path.read_bytes())
        replacement.replace(path)

    def test_equal_bytes_at_new_path_identity_while_loader_opens_config_arent_accepted(self):
        with self.runtime(before_open=lambda: self.replace_with_identical_bytes("config.json")):
            with self.assertRaisesRegex(RuntimeError, "compatible local speech-to-text model is unavailable"):
                self.scope["load_stt"]()
            self.assertEqual(1, len(self.loads))

    def test_warm_changed_tokenizer_refuses_before_recognizer_dispatch(self):
        calls = []
        with self.runtime(run=lambda path: calls.append(path)):
            asr = self.load_verified()
            self.replace_with_identical_bytes("tokenizer.json")
            with self.assertRaisesRegex(RuntimeError, "compatible local speech-to-text model is unavailable"):
                self.scope["transcribe"](asr, "fixture.wav", "")
        self.assertEqual([], calls)

    def test_edited_weight_after_dispatch_cannot_publish_transcript(self):
        def recognizer(_):
            (self.snapshot / "model.safetensors").write_bytes(b"fixture Data")
            return {"text": "must not be published"}

        with self.runtime(run=recognizer):
            asr = self.load_verified()
            with self.assertRaisesRegex(RuntimeError, "compatible local speech-to-text model is unavailable"):
                self.scope["transcribe"](asr, "fixture.wav", "")

    def test_warm_mutation_uses_typed_failure_and_never_emits_stale_text(self):
        def recognizer(_):
            self.replace_with_identical_bytes("processor_config.json")
            return {"text": "must not be published"}

        out = io.StringIO()
        err = io.StringIO()
        self.scope["mode"] = "worker-transcribe"
        request = io.StringIO('{"audioPath":"fixture.wav"}\n')
        with self.runtime(run=recognizer), patch("sys.stdin", request), contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            with self.assertRaises(SystemExit) as failure:
                exec(compile(modes, str(SOURCE), "exec"), self.scope)
        self.assertEqual(1, failure.exception.code)
        self.assertEqual('{"ready": true}\n{"ok": false, "code": "local_stt_assets_unavailable"}\n', out.getvalue())
        self.assertEqual("", err.getvalue())

    def test_successful_serving_reuses_the_opened_snapshot_without_rehashing_weights(self):
        with self.runtime():
            asr = self.load_verified()
            def forbidden_hash(*args):
                raise AssertionError("serving must not repeat the multi-GB cold digest")
            self.scope["verify_stt_stream"] = forbidden_hash
            for _ in range(2):
                self.assertEqual("fixture transcript", self.scope["transcribe"](asr, "fixture.wav", "en")["text"])

    def test_existing_local_snapshot_uses_cuda_or_prioritizes_compatibility_on_cpu(self):
        for cuda in (True, False):
            with self.subTest(cuda=cuda), self.runtime(cuda=cuda):
                self.load_verified()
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
            self.load_verified()

    def test_warm_symlink_retarget_to_equal_blob_is_not_the_opened_snapshot(self):
        asset = self.snapshot / "model.safetensors"
        blob = self.snapshot / "cache-blob"
        other = self.snapshot / "other-blob"
        asset.rename(blob)
        other.write_bytes(blob.read_bytes())
        try:
            asset.symlink_to(blob.name)
        except (OSError, NotImplementedError):
            self.skipTest("local filesystem does not support symlinks")
        calls = []
        with self.runtime(run=lambda path: calls.append(path)):
            asr = self.load_verified()
            asset.unlink()
            asset.symlink_to(other.name)
            with self.assertRaisesRegex(RuntimeError, "compatible local speech-to-text model is unavailable"):
                self.scope["transcribe"](asr, "fixture.wav", "")
        self.assertEqual([], calls)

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
            self.load_verified()


if __name__ == "__main__":
    unittest.main()
