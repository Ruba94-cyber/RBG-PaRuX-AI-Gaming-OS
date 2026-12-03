import hashlib
import json
import runpy
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import zipfile


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/compare-android-native-aar-cache.py"
SOURCE = "a" * 40
COORD_A = {"group": "sample.one", "name": "native-one", "version": "1.0"}
COORD_B = {"group": "sample.two", "name": "native-two", "version": "1.0"}


class CompareNativeAarCacheTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        self.apk = root / "candidate.apk"
        self.graph = root / "graph.json"
        self.receipt = root / "receipt.json"
        self.cache = root / "files-2.1"
        self.cache.mkdir()

    def fill_apk(self, entries):
        self.zip(self.apk, [("AndroidManifest.xml", b"manifest fixture"), *entries])
        apk = self.apk.read_bytes()
        self.receipt.write_text(json.dumps({
            "apk": "app-release-unsigned.apk", "scope": "unsigned technical APK only", "signature": "unsigned",
            "package": "com.parux.android", "sourceCommit": SOURCE, "sha256": hashlib.sha256(apk).hexdigest(),
            "sizeBytes": len(apk)}), encoding="utf-8")

    def fill_graph(self, modules, revision=SOURCE):
        self.graph.write_text(json.dumps({
            "scope": "releaseRuntimeClasspath", "sourceCommit": revision, "roots": modules,
            "components": [{"id": module, "dependencies": []} for module in modules],
        }), encoding="utf-8")

    @staticmethod
    def zip(path, entries):
        with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            for name, data in entries:
                archive.writestr(zipfile.ZipInfo(name), data, compress_type=zipfile.ZIP_DEFLATED)

    def aar(self, coord, entries, bucket="a" * 39, name="actual-release.aar"):
        folder = self.cache / coord["group"] / coord["name"] / coord["version"] / bucket
        folder.mkdir(parents=True, exist_ok=True)
        artifact = folder / name
        self.zip(artifact, entries)
        return artifact

    def invoke(self):
        completed = subprocess.run([sys.executable, "-B", str(SCRIPT), str(self.apk), "--apk-evidence",
                                    str(self.receipt), "--source-commit", SOURCE, "--runtime-graph", str(self.graph),
                                    "--gradle-module-cache", str(self.cache)], capture_output=True, text=True, timeout=10)
        self.assertFalse(completed.stderr)
        return completed.returncode, json.loads(completed.stdout), completed.stdout

    def test_unique_digest_ignores_filename_and_unrelated_cache_modules(self):
        payload = b"benign native payload fixture" * 128
        self.fill_apk([("lib/x86_64/libactual.so", payload)])
        self.fill_graph([COORD_A])
        cached = self.aar(COORD_A, [("jni/x86_64/libupstream.so", payload)])
        self.aar(COORD_B, [("jni/x86_64/libnotinruntimegraph.so", payload)])
        code, report, rendered = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("COMPARED", report["status"])
        self.assertEqual({"MATCHED ONE CACHED ENTRY": 1}, report["matchCounts"])
        self.assertEqual(1, report["scopeCounts"]["archives"])
        row = report["libraries"][0]
        self.assertEqual(hashlib.sha256(payload).hexdigest(), row["sha256"])
        candidate = row["candidates"][0]
        self.assertEqual("sample.one:native-one:1.0", candidate["component"])
        self.assertEqual("jni/x86_64/libupstream.so", candidate["entry"])
        self.assertEqual(hashlib.sha256(cached.read_bytes()).hexdigest(), candidate["aarSha256"])
        self.assertEqual(hashlib.sha256(self.graph.read_bytes()).hexdigest(), report["runtimeGraphSha256"])
        self.assertEqual(rendered, self.invoke()[2])

    def test_two_cached_entries_make_a_match_ambiguous(self):
        payload = b"same fixture"
        self.fill_apk([("lib/arm64-v8a/liba.so", payload)])
        self.fill_graph([COORD_A, COORD_B])
        self.aar(COORD_A, [("jni/arm64-v8a/liba.so", payload)])
        self.aar(COORD_B, [("jni/arm64-v8a/liba.so", payload)])
        code, report, _ = self.invoke()
        self.assertEqual(0, code)
        row = report["libraries"][0]
        self.assertEqual("AMBIGUOUS", row["status"])
        self.assertEqual(2, len(row["candidates"]))
        self.assertEqual(1, len({candidate["aarSha256"] for candidate in row["candidates"]}))

    def test_duplicate_packaged_payload_does_not_assign_unique_identity(self):
        payload = b"inert duplicate"
        self.fill_apk([("lib/arm64-v8a/liba.so", payload), ("lib/x86/liba.so", payload)])
        self.fill_graph([COORD_A])
        self.aar(COORD_A, [("jni/arm64-v8a/liba.so", payload)])
        code, report, _ = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual({"AMBIGUOUS": 2}, report["matchCounts"])
        self.assertTrue(all(row["apkEntriesWithSameBytes"] == 2 for row in report["libraries"]))

    def test_different_bytes_with_same_name_are_not_attributed(self):
        self.fill_apk([("lib/x86/liba.so", b"one")])
        self.fill_graph([COORD_A, COORD_B])
        self.aar(COORD_A, [("jni/x86/liba.so", b"two")])
        code, report, _ = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual({"NO IDENTICAL CACHED MATCH": 1}, report["matchCounts"])
        self.assertEqual([], report["libraries"][0]["candidates"])
        self.assertEqual(1, report["scopeCounts"]["componentsWithoutCachedAar"])

    def test_wrong_graph_revision_or_missing_receipt_blocks_without_results(self):
        self.fill_apk([])
        self.fill_graph([COORD_A], "b" * 40)
        code, report, _ = self.invoke()
        self.assertEqual(2, code)
        self.assertIn("exact-source", report["reason"])
        self.assertNotIn("libraries", report)
        self.receipt.unlink()
        code, report, _ = self.invoke()
        self.assertEqual(2, code)
        self.assertEqual("BLOCKED", report["status"])

    def test_scans_and_ambiguous_report_fanout_are_bounded(self):
        payload = b"ordinary fixture"
        self.fill_apk([("lib/arm64-v8a/liba.so", payload), ("lib/x86/liba.so", payload)])
        self.fill_graph([COORD_A])
        self.aar(COORD_A, [("jni/x86/libb.so", payload), ("jni/arm64-v8a/libb.so", payload)])
        tool = runpy.run_path(str(SCRIPT))
        compare = tool["compare"]
        for limit, value, message in (("JNI_COUNT_CAP", 1, "native entry count"),
                                      ("JNI_TOTAL_BYTES_CAP", len(payload), "expanded size budget"),
                                      ("RESULT_LINK_CAP", 3, "projection exceeds report budget")):
            with self.subTest(limit=limit):
                original = compare.__globals__[limit]
                compare.__globals__[limit] = value
                try:
                    with self.assertRaisesRegex(tool["InventoryError"], message):
                        compare(self.apk, self.receipt, SOURCE, self.graph, self.cache)
                finally:
                    compare.__globals__[limit] = original

    def test_symbolic_cache_bucket_is_rejected(self):
        self.fill_apk([])
        self.fill_graph([COORD_A])
        path = self.aar(COORD_A, [("AndroidManifest.xml", b"fixture")])
        alias = path.parent.parent / ("b" * 40)
        try:
            alias.symlink_to(path.parent, target_is_directory=True)
        except (OSError, NotImplementedError):
            self.skipTest("symlinks unavailable")
        code, report, _ = self.invoke()
        self.assertEqual(2, code)
        self.assertIn("nonlinked", report["reason"])


if __name__ == "__main__":
    unittest.main()
