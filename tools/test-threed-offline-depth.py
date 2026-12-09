"""Exercise the shipped depth cache resolver with synthetic cache files and no model inference."""
from pathlib import Path
import tempfile
from types import ModuleType
import unittest
from unittest.mock import patch

SOURCE = Path(__file__).resolve().parents[1] / "src/PaRuX.Server/ThreedService.cs"
HELPER = SOURCE.read_text(encoding="utf-8").split('const string DepthCacheProbeCode = @"', 1)[1]
PROBE = compile(HELPER.split('\n";', 1)[0].replace('""', '"'), str(SOURCE), "exec")


class LocalEntryNotFoundError(Exception):
    pass


def resolver(snapshot):
    calls = []
    hub = ModuleType("huggingface_hub")
    errors = ModuleType("huggingface_hub.errors")
    errors.LocalEntryNotFoundError = LocalEntryNotFoundError

    def snapshot_download(**options):
        calls.append(options)
        if options != {
            "repo_id": "depth-anything/Depth-Anything-V2-Small-hf",
            "local_files_only": True, "token": False,
            "allow_patterns": ["config.json", "preprocessor_config.json", "model.safetensors"]
        }:
            raise AssertionError("Cache probes must not download or use a Hub credential.")
        if snapshot is None:
            raise LocalEntryNotFoundError()
        return str(snapshot)

    hub.snapshot_download = snapshot_download
    scope = {}
    with patch.dict("sys.modules", {"huggingface_hub": hub, "huggingface_hub.errors": errors}):
        exec(PROBE, scope)
    return scope["find_cached_depth_snapshot"], calls


class DepthCacheTest(unittest.TestCase):
    def test_missing_cache_is_a_quiet_refusal(self):
        resolve, calls = resolver(None)
        self.assertIsNone(resolve())
        self.assertEqual(len(calls), 1)

    def test_requires_all_nonempty_files_in_one_read_only_snapshot(self):
        with tempfile.TemporaryDirectory() as root:
            snapshot = Path(root) / "snapshot"
            snapshot.mkdir()
            sibling = Path(root) / "old-snapshot"
            sibling.mkdir()
            (sibling / "preprocessor_config.json").write_bytes(b"fixture")
            (snapshot / "config.json").write_bytes(b"fixture")
            weights = snapshot / "model.safetensors"
            weights.write_bytes(b"")
            resolve, calls = resolver(snapshot)
            self.assertIsNone(resolve())
            (snapshot / "preprocessor_config.json").write_bytes(b"fixture")
            self.assertIsNone(resolve())
            weights.write_bytes(b"synthetic-not-a-model")
            before = {item: item.read_bytes() for item in snapshot.iterdir()}
            self.assertEqual(resolve(), snapshot)
            self.assertEqual({item: item.read_bytes() for item in snapshot.iterdir()}, before)
            self.assertEqual(len(calls), 3)


if __name__ == "__main__":
    unittest.main()
