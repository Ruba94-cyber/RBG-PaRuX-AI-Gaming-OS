from hashlib import sha256
from pathlib import Path
import struct
import tempfile
import unittest

from check_stand_height_revision import CheckError, verify, vertex_offset


def stand_fixture(scale):
    # Small synthetic raised silhouette with intermediate Z vertices, not a print design.
    points = [(0, 0, 0), (12, 0, 0), (0, 8, 0), (4, 3, 5), (0, 0, 2)]
    faces = [(0, 2, 1), (0, 1, 4), (1, 3, 4), (1, 2, 3), (2, 0, 4), (2, 4, 3)]
    result = bytearray(80) + bytearray(struct.pack("<I", len(faces)))
    for face in faces:
        result.extend(struct.pack("<fff", 0, 0, 0))
        for index in face:
            x, y, z = points[index]
            result.extend(struct.pack("<fff", x, y, z * scale))
        result.extend(b"\0\0")
    return result


class StandContinuityTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name).resolve()
        self.source = root / "drilled.stl"
        self.output = root / "raised.stl"
        initial = stand_fixture(1)
        self.sha = sha256(initial).hexdigest()
        self.source.write_bytes(initial)
        self.raised = stand_fixture(1.45)

    def verify_output(self):
        self.output.write_bytes(self.raised)
        return verify(self.source, self.output, self.sha, 2.25)

    def test_exact_raise_preserves_original_and_all_xy(self):
        report = self.verify_output()
        self.assertEqual(report["triangles"], 6)
        self.assertEqual(report["afterHeightMm"], 7.25)
        self.assertAlmostEqual(report["maxUniformScaleErrorMm"], 0, places=6)
        self.assertEqual(report["boreTopologySlicerAndPrint"], "NOT CHECKED")
        self.assertEqual(sha256(self.source.read_bytes()).hexdigest(), self.sha)

    def test_rejects_nonuniform_raise_even_with_matching_bounds_and_xy(self):
        struct.pack_into("<f", self.raised, vertex_offset(1, 2) + 8, 3.125)
        with self.assertRaisesRegex(CheckError, "not every vertex follows"):
            self.verify_output()

    def test_rejects_same_height_with_changed_xy(self):
        struct.pack_into("<f", self.raised, vertex_offset(1, 2), 0.5)
        with self.assertRaisesRegex(CheckError, "XY vertex bytes"):
            self.verify_output()

    def test_rejects_forged_or_old_original(self):
        self.source.write_bytes(stand_fixture(1.01))
        with self.assertRaisesRegex(CheckError, "pre-edit SHA-256"):
            self.verify_output()

    def test_rejects_truncation_and_unchanged_height(self):
        self.raised.pop()
        with self.assertRaisesRegex(CheckError, "declared triangle records"):
            self.verify_output()
        self.raised = stand_fixture(1)
        with self.assertRaisesRegex(CheckError, "requested delta"):
            self.verify_output()

    def test_rejects_any_vertex_lifted_off_base(self):
        struct.pack_into("<f", self.raised, vertex_offset(1, 0) + 8, 0.0001)
        with self.assertRaisesRegex(CheckError, "exact vertices on the print bed"):
            self.verify_output()


if __name__ == "__main__":
    unittest.main()
