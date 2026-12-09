"""Run the actual embedded depth staging code using only synthetic local files."""
import hashlib
from pathlib import Path
import tempfile
import unittest

SOURCE = Path(__file__).resolve().parents[1] / "src/PaRuX.Server/ThreedService.cs"
start = 'private const string DepthCacheProbeCode = """\n'
end = '\n""";'
fragment = SOURCE.read_text(encoding="utf-8").split(start, 1)[1].split(end, 1)[0]
module = {}
exec(compile(fragment, str(SOURCE), "exec"), module)
probe = module["_depth_inputs"]
stage = module["_stage_depth_snapshot"]


class DepthSnapshotTest(unittest.TestCase):
    def setUp(self):
        tree = tempfile.TemporaryDirectory()
        self.addCleanup(tree.cleanup)
        self.root = Path(tree.name)
        self.cache = self.root / "cache"
        self.repo = self.cache / module["_DEPTH_REPO_DIRECTORY"]
        self.snapshot = self.repo / "snapshots" / module["_DEPTH_REVISION"]
        self.snapshot.mkdir(parents=True)
        self.work = self.root / "job"
        self.work.mkdir()
        self.payload = {
            "config.json": b'{"fixture":true}',
            "preprocessor_config.json": b'{"fixture":1}',
            "model.safetensors": b"a synthetic weight fixture, not a model",
        }
        self.assets = {}
        for name, raw in self.payload.items():
            lfs = name == "model.safetensors"
            digest = hashlib.sha256(raw) if lfs else hashlib.sha1(f"blob {len(raw)}\0".encode() + raw, usedforsecurity=False)
            self.assets[name] = len(raw), digest.hexdigest(), lfs
            (self.snapshot / name).write_bytes(raw)

    def test_missing_and_sibling_parts_cannot_complete_a_snapshot(self):
        missing = self.snapshot / "preprocessor_config.json"
        sibling = self.repo / "snapshots" / ("b" * 40)
        sibling.mkdir()
        missing.rename(sibling / missing.name)
        self.assertIsNone(probe(self.cache, self.assets))
        self.assertIsNone(stage(self.cache, self.work, self.assets))
        self.assertEqual([], list(self.work.iterdir()))
        self.assertEqual(self.payload[missing.name], (sibling / missing.name).read_bytes())
        self.assertIsNone(probe(self.root / "no-cache", self.assets))

    def test_exact_local_bytes_are_staged_and_the_cache_stays_untouched(self):
        self.assertIsNotNone(probe(self.cache, self.assets))
        saved = stage(self.cache, self.work, self.assets)
        self.assertIsNotNone(saved)
        self.assertEqual(self.work, saved.parent)
        self.assertEqual(self.payload, {f.name: f.read_bytes() for f in saved.iterdir()})
        self.assertEqual(self.payload, {f.name: f.read_bytes() for f in self.snapshot.iterdir()})
        (self.snapshot / "config.json").write_bytes(b"later cache edit")
        self.assertEqual(self.payload["config.json"], (saved / "config.json").read_bytes())

    def test_preflight_validates_bytes_without_creating_a_stage(self):
        verify = module["_verify_depth_snapshot"]
        self.assertTrue(verify(self.cache, self.assets))
        raw = self.payload["preprocessor_config.json"]
        (self.snapshot / "preprocessor_config.json").write_bytes(b"?" + raw[1:])
        self.assertIsNotNone(probe(self.cache, self.assets))
        self.assertFalse(verify(self.cache, self.assets))
        self.assertEqual([], list(self.work.iterdir()))

    def test_same_size_corruption_is_not_sufficient_and_leaves_no_stage(self):
        target = self.snapshot / "model.safetensors"
        raw = self.payload[target.name]
        target.write_bytes(b"?" + raw[1:])
        self.assertIsNotNone(probe(self.cache, self.assets))  # deliberately only layout evidence
        self.assertIsNone(stage(self.cache, self.work, self.assets))
        self.assertEqual([], list(self.work.iterdir()))
        self.assertEqual(b"?" + raw[1:], target.read_bytes())

    def test_other_revision_and_wrong_size_are_not_selected(self):
        unsafe = self.repo / "snapshots" / ("a" * 40)
        self.snapshot.rename(unsafe)
        self.assertIsNone(probe(self.cache, self.assets))
        unsafe.rename(self.snapshot)
        (self.snapshot / "config.json").write_bytes(self.payload["config.json"] + b"\n")
        self.assertIsNone(probe(self.cache, self.assets))

    def test_exact_repo_and_shared_blob_links_are_admitted(self):
        name = "model.safetensors"
        entry = self.snapshot / name
        blob = self.repo / "blobs" / self.assets[name][1]
        blob.parent.mkdir()
        blob.write_bytes(self.payload[name])
        try:
            entry.unlink()
            entry.symlink_to(blob)
        except OSError:
            self.skipTest("local symlinks are unavailable")
        first = stage(self.cache, self.work, self.assets)
        self.assertIsNotNone(first)
        self.assertEqual(self.payload[name], (first / name).read_bytes())
        shared = self.cache / "blobs" / "ab" / ("ab" * 32)
        shared.parent.mkdir(parents=True)
        blob.rename(shared)
        blob.symlink_to(shared)
        second = stage(self.cache, self.work, self.assets)
        self.assertIsNotNone(second)
        self.assertEqual(self.payload[name], (second / name).read_bytes())
        self.assertTrue(blob.is_symlink())

    def test_parent_and_outside_cache_links_are_refused_even_for_matching_bytes(self):
        name = "model.safetensors"
        entry = self.snapshot / name
        outside = self.root / "not-the-cache.safetensors"
        outside.write_bytes(self.payload[name])
        entry.unlink()
        try:
            entry.symlink_to(outside)
        except OSError:
            self.skipTest("local symlinks are unavailable")
        self.assertIsNone(stage(self.cache, self.work, self.assets))
        self.assertEqual([], list(self.work.iterdir()))
        self.assertEqual(self.payload[name], outside.read_bytes())

    def test_publisher_manifest_contains_only_the_three_supported_local_inputs(self):
        assets = module["_DEPTH_ASSETS"]
        self.assertEqual({"config.json", "preprocessor_config.json", "model.safetensors"}, set(assets))
        for filename, (length, digest, lfs) in assets.items():
            self.assertGreater(length, 0)
            self.assertTrue(module["_hex_component"](digest, 64 if lfs else 40))
            self.assertEqual(filename.endswith(".safetensors"), lfs)
        self.assertNotIn("snapshot_download", fragment)


if __name__ == "__main__":
    unittest.main()
