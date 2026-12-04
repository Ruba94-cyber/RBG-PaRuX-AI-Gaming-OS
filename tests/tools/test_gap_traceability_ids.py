"""Tracked PRX rows should not share an ambiguous evidence key within a register."""
import collections
import re
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
ROW = re.compile(r"^\|\s+(PRX-[A-Za-z0-9-]+)(?=[: |])")


class GapTraceabilityIdTests(unittest.TestCase):
    def test_active_register_rows_have_unique_identifiers(self):
        for name in ("MASTER_GAP_REGISTER.md", "REQUIREMENTS_TRACEABILITY_MATRIX.md"):
            with self.subTest(register=name):
                rows = collections.defaultdict(list)
                for number, line in enumerate((ROOT / "docs" / name).read_text(encoding="utf-8").splitlines(), 1):
                    match = ROW.match(line)
                    if match:
                        rows[match[1]].append(number)
                self.assertTrue(rows, "No tracked PRX rows found")
                self.assertEqual({}, {key: lines for key, lines in rows.items() if len(lines) > 1})


if __name__ == "__main__":
    unittest.main()
