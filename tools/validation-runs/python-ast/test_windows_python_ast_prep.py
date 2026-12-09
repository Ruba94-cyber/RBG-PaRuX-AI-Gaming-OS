import importlib.util
import hashlib
from pathlib import Path
import struct
import tempfile
import unittest
from unittest.mock import patch
import zipfile


spec = importlib.util.spec_from_file_location(
    "prep", Path(__file__).with_name("prepare-windows-python-ast.py"))
prep = importlib.util.module_from_spec(spec)
spec.loader.exec_module(prep)


def pe(machine=0x8664):
    data = bytearray(80)
    data[:2] = b"MZ"
    struct.pack_into("<I", data, 60, 64)
    data[64:68] = b"PE\0\0"
    struct.pack_into("<H", data, 68, machine)
    return bytes(data)


class WindowsPythonAstPrepTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.output = self.root / "staged"

    def bundle(self, extra=None):
        archive = self.root / "archive.zip"
        with zipfile.ZipFile(archive, "w") as data:
            for name in prep.WINDOWS_FILES:
                data.writestr(name, pe() if name.endswith((".exe", ".dll")) else b"inert fixture")
            if extra:
                data.writestr(extra, b"unexpected fixture")
        return archive

    def trusted_fixture(self, archive):
        payload = archive.read_bytes()
        return patch.multiple(prep, ARCHIVE_BYTES=len(payload), PUBLISHER_SHA256=hashlib.sha256(payload).hexdigest())

    def test_exact_approved_members_and_worker_are_staged_without_execution(self):
        archive = self.bundle("_socket.pyd")
        with self.trusted_fixture(archive):
            report = prep.stage(archive, self.output)
        self.assertEqual("NOT RUN", report["windowsExecution"])
        self.assertEqual(["-I", "-S", "-B", "worker.py"], report["launchArguments"])
        self.assertEqual(set(prep.WINDOWS_FILES) | {"python315._pth", "worker.py", "prepared.json"},
                         {f.name for f in self.output.iterdir()})
        self.assertEqual(b"python315.zip\r\n", (self.output / "python315._pth").read_bytes())
        for name, metadata in report["members"].items():
            data = (self.output / name).read_bytes()
            self.assertEqual(len(data), metadata["bytes"])
            self.assertEqual(hashlib.sha256(data).hexdigest(), metadata["sha256"])

    def test_wrong_archive_never_creates_the_output(self):
        with self.assertRaises(ValueError):
            prep.stage(self.bundle(), self.output)
        self.assertFalse(self.output.exists())

    def test_nested_archive_entries_are_refused_before_writing(self):
        archive = self.bundle("unexpected/item.txt")
        with self.trusted_fixture(archive), self.assertRaises(ValueError):
            prep.stage(archive, self.output)
        self.assertFalse(self.output.exists())

    def test_existing_destination_is_never_reused_or_removed(self):
        self.output.mkdir()
        (self.output / "sentinel.txt").write_text("untouched", encoding="utf-8")
        archive = self.bundle()
        with self.trusted_fixture(archive), self.assertRaises(ValueError):
            prep.stage(archive, self.output)
        self.assertEqual(["sentinel.txt"], [f.name for f in self.output.iterdir()])
        self.assertEqual("untouched", (self.output / "sentinel.txt").read_text())

    def test_native_architecture_header_check_is_read_only(self):
        prep.require_amd64_mz(pe())
        for wrong in (b"not PE", pe(0xAA64), pe(0x014C)):
            with self.subTest(wrong=wrong), self.assertRaises(ValueError):
                prep.require_amd64_mz(wrong)


if __name__ == "__main__":
    unittest.main()
