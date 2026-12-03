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

    def invoke(self, source=SOURCE, check_16k=False):
        completed = subprocess.run(
            [sys.executable, "-B", str(SCRIPT), str(self.apk), "--source-commit", source,
             "--apk-evidence", str(self.receipt)] + (["--check-16k"] if check_16k else []),
            capture_output=True, text=True, timeout=10,
        )
        self.assertEqual("", completed.stderr)
        return completed.returncode, json.loads(completed.stdout), completed.stdout

    def assert_blocked(self, reason):
        code, report, _ = self.invoke()
        self.assertEqual(2, code)
        self.assertEqual("BLOCKED", report["status"])
        self.assertIn(reason, report["reason"])
        self.assertNotIn("nativeLibraries", report)

    @staticmethod
    def elf_fixture(elf_class, machine, alignments):
        ident = b"\x7fELF" + bytes((elf_class, 1, 1)) + b"\0" * 9
        if elf_class == 1:
            header, program = struct.Struct("<16sHHIIIIIHHHHHH"), struct.Struct("<8I")
            rows = [program.pack(1, 0, 0, 0, 1, 1, 4, alignment) for alignment in alignments]
        else:
            header, program = struct.Struct("<16sHHIQQQIHHHHHH"), struct.Struct("<II6Q")
            rows = [program.pack(1, 4, 0, 0, 0, 1, 1, alignment) for alignment in alignments]
        return header.pack(ident, 3, machine, 1, 0, header.size, 0, 0,
                           header.size, program.size, len(rows), 0, 0, 0) + b"".join(rows)

    def build_stored(self, name, data, alignment):
        with zipfile.ZipFile(self.apk, "w") as archive:
            archive.writestr("AndroidManifest.xml", b"Inert manifest fixture")
            info = zipfile.ZipInfo(name)
            raw_offset = archive.fp.tell() + 30 + len(name)
            padding = (-raw_offset) % alignment
            if padding < 4:
                padding += alignment
            info.extra = struct.pack("<HH", 0x1234, padding - 4) + b"\0" * (padding - 4)
            archive.writestr(info, data)
        self.write_receipt()

    def test_each_supported_abi_checks_actual_elf_and_stored_payload(self):
        for abi, elf_class, machine in (("x86", 1, 3), ("armeabi-v7a", 1, 40),
                                        ("x86_64", 2, 62), ("arm64-v8a", 2, 183)):
            with self.subTest(abi=abi):
                self.build_stored(f"lib/{abi}/libfixture.so", self.elf_fixture(elf_class, machine, [16384, 65536]), 16384)
                code, report, rendered = self.invoke(check_16k=True)
                self.assertEqual(0, code)
                self.assertEqual("PASS", report["alignment16KiB"]["status"])
                self.assertEqual({"elfLoadSegments": 2, "minimumElfLoadAlignmentBytes": 16384, "elfStatus": "PASS",
                                  "storedZipPayloadOffset": 16384, "storedZipStatus": "PASS"},
                                 report["nativeLibraries"][0]["alignment16KiB"])
                self.assertEqual("NOT RUN", report["nativeAcceptance"])
                self.assertEqual(rendered, self.invoke(check_16k=True)[2])
                default = self.invoke()[1]
                self.assertNotIn("alignment16KiB", default)
                self.assertNotIn("alignment16KiB", default["nativeLibraries"][0])

    def test_independent_elf_and_zip_alignment_failures_are_distinguished(self):
        name = "lib/arm64-v8a/libfixture.so"
        for elf_align, zip_align, expected in ((4096, 16384, ("FAIL", "PASS")),
                                                 (16384, 4096, ("PASS", "FAIL"))):
            with self.subTest(elf_align=elf_align, zip_align=zip_align):
                self.build_stored(name, self.elf_fixture(2, 183, [16384, elf_align]), zip_align)
                code, report, _ = self.invoke(check_16k=True)
                self.assertEqual(1, code)
                self.assertEqual("FAIL", report["alignment16KiB"]["status"])
                measured = report["nativeLibraries"][0]["alignment16KiB"]
                self.assertEqual(expected, (measured["elfStatus"], measured["storedZipStatus"]))

    def test_compressed_lib_only_checks_elf_and_empty_is_not_applicable(self):
        self.build([("lib/x86_64/libfixture.so", self.elf_fixture(2, 62, [16384]))])
        code, report, _ = self.invoke(check_16k=True)
        self.assertEqual(0, code)
        measured = report["nativeLibraries"][0]["alignment16KiB"]
        self.assertEqual("PASS", measured["elfStatus"])
        self.assertEqual("NOT APPLICABLE", measured["storedZipStatus"])
        self.assertIsNone(measured["storedZipPayloadOffset"])
        self.build([])
        code, report, _ = self.invoke(check_16k=True)
        self.assertEqual(0, code)
        self.assertEqual("NOT APPLICABLE", report["alignment16KiB"]["status"])

    def test_truncated_elf_wrong_machine_and_unknown_abi_are_blocked(self):
        fixture = self.elf_fixture(2, 62, [16384])
        for path, body, msg in (("lib/x86_64/libfixture.so", fixture[:-1], "program header table"),
                                ("lib/arm64-v8a/libfixture.so", fixture, "machine does not match"),
                                ("lib/unsupported/libfixture.so", fixture, "unknown ABI")):
            with self.subTest(path=path, msg=msg):
                self.build([(path, body)])
                code, report, _ = self.invoke(check_16k=True)
                self.assertEqual(2, code)
                self.assertEqual("BLOCKED", report["status"])
                self.assertIn(msg, report["reason"])
                self.assertNotIn("nativeLibraries", report)

    def test_alignment_mode_still_requires_exact_apk_receipt(self):
        self.build([("lib/x86_64/libfixture.so", self.elf_fixture(2, 62, [16384]))])
        self.write_receipt(sha256="0" * 64)
        code, report, _ = self.invoke(check_16k=True)
        self.assertEqual(2, code)
        self.assertIn("SHA-256", report["reason"])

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
