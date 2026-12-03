import hashlib
import importlib.util
import json
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest
import warnings
import zipfile


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/inventory-android-native-libraries.py"
SOURCE = "a" * 40


class AndroidNativeLibraryInventoryTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.apk = self.root / "renamed.apk"
        self.receipt = self.root / "receipt.json"

    def build(self, entries):
        with warnings.catch_warnings():
            warnings.simplefilter("ignore", UserWarning)
            with zipfile.ZipFile(self.apk, "w", compression=zipfile.ZIP_DEFLATED) as archive:
                archive.writestr("AndroidManifest.xml", b"Inert manifest fixture")
                for name, data in entries:
                    archive.writestr(name, data)
        self.write_receipt()

    def write_receipt(self, **changes):
        contents = self.apk.read_bytes()
        receipt = {"apk": "app-release-unsigned.apk", "scope": "unsigned technical APK only",
                   "signature": "unsigned", "package": "com.parux.android", "sourceCommit": SOURCE,
                   "sizeBytes": len(contents), "sha256": hashlib.sha256(contents).hexdigest()}
        receipt.update(changes)
        self.receipt.write_text(json.dumps(receipt), encoding="utf-8")

    def invoke(self, source=SOURCE):
        completed = subprocess.run(
            [sys.executable, "-B", str(SCRIPT), str(self.apk), "--source-commit", source,
             "--apk-evidence", str(self.receipt)], capture_output=True, text=True, timeout=10,
        )
        self.assertEqual("", completed.stderr)
        return completed.returncode, json.loads(completed.stdout), completed.stdout

    def assert_blocked(self, reason):
        code, report, _ = self.invoke()
        self.assertEqual(2, code)
        self.assertEqual("BLOCKED", report["status"])
        self.assertIn(reason, report["reason"])
        self.assertNotIn("nativeLibraries", report)

    def test_exact_uncompressed_hashes_and_abi_counts_are_deterministic(self):
        second = b"second inert content"
        # An ordinary uncompressed digest differs from a hash of raw ZIP bytes.
        first = b"first inert content" * 10_000
        self.build([("lib/x86_64/libb.so", second), ("assets/only-data.so", b"no"),
                    ("lib/arm64-v8a/liba.so", first)])
        code, report, serialized = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual("INVENTORIED", report["status"])
        self.assertEqual(2, report["nativeLibraryCount"])
        self.assertEqual(len(first) + len(second), report["nativeLibraryBytes"])
        self.assertEqual({"arm64-v8a": 1, "x86_64": 1}, report["countsByAbi"])
        self.assertEqual([{"abi": "arm64-v8a", "entry": "lib/arm64-v8a/liba.so", "sizeBytes": len(first),
                           "sha256": hashlib.sha256(first).hexdigest()},
                          {"abi": "x86_64", "entry": "lib/x86_64/libb.so", "sizeBytes": len(second),
                           "sha256": hashlib.sha256(second).hexdigest()}], report["nativeLibraries"])
        self.assertEqual("renamed.apk", report["apk"])
        self.assertEqual("app-release-unsigned.apk", report["receipt"]["apkName"])
        self.assertEqual("MATCHED SUPPLIED RECEIPT", report["receipt"]["binding"])
        self.assertEqual(hashlib.sha256(self.receipt.read_bytes()).hexdigest(), report["receipt"]["sha256"])
        self.assertEqual("NOT VERIFIED", report["attribution"])
        self.assertEqual("NOT VERIFIED", report["signature"])
        self.assertEqual("NOT RUN", report["nativeAcceptance"])
        self.assertEqual(serialized, self.invoke()[2])
        self.assertEqual({self.apk, self.receipt}, set(self.root.iterdir()))

    def test_no_native_entries_is_zero_not_an_error(self):
        self.build([("assets/libname.so", b"fixture")])
        code, report, _ = self.invoke()
        self.assertEqual(0, code)
        self.assertEqual(0, report["nativeLibraryCount"])
        self.assertEqual({}, report["countsByAbi"])

    def test_missing_mismatched_and_duplicate_receipt_data_block(self):
        self.build([])
        self.receipt.unlink()
        self.assert_blocked("missing")
        self.write_receipt(sourceCommit="b" * 40)
        self.assert_blocked("source commit")
        self.write_receipt(sizeBytes=1)
        self.assert_blocked("length")
        self.write_receipt(sha256="0" * 64)
        self.assert_blocked("SHA-256")
        self.receipt.write_text('{"apk":"one.apk","apk":"two.apk"}', encoding="utf-8")
        self.assert_blocked("duplicate APK receipt")

    def test_duplicate_native_or_other_entries_and_aliases_block(self):
        for names in (("lib/x86/liba.so", "lib/x86/liba.so"), ("assets/item", "assets/item"),
                      ("lib/x86/libA.so", "lib/x86/liba.so"), ("lib/x86/nested/libx.so", "assets/ok")):
            with self.subTest(names=names):
                self.build([(name, b"inert") for name in names])
                self.assert_blocked("duplicate" if "nested" not in names[0] else "noncanonical")

    def test_central_count_mismatch_is_refused_before_zipfile_allocation(self):
        self.build([("lib/x86/liba.so", b"inert")])
        updated = bytearray(self.apk.read_bytes())
        end = updated.rfind(b"PK\x05\x06")
        struct.pack_into("<HH", updated, end + 8, 1, 1)
        self.apk.write_bytes(updated)
        self.write_receipt()
        self.assert_blocked("central directory contains extra entries")

    def test_inert_fixture_crosses_individual_count_and_total_limits(self):
        spec = importlib.util.spec_from_file_location("native_inventory_fixture", SCRIPT)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        self.build([("lib/x86/liba.so", b"eight___"), ("lib/x86/libb.so", b"octets__")])
        for name, value, expected in (("NATIVE_ENTRY_CAP", 1, "entry count"), ("NATIVE_FILE_CAP", 7, "entry type or size"),
                                       ("NATIVE_TOTAL_CAP", 15, "expanded size")):
            original = getattr(module, name)
            setattr(module, name, value)
            try:
                with self.assertRaisesRegex(module.InventoryError, expected):
                    module.inventory(self.apk, SOURCE, self.receipt)
            finally:
                setattr(module, name, original)


if __name__ == "__main__":
    unittest.main()
