from decimal import localcontext
from hashlib import sha256
import importlib.util
from pathlib import Path
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/check-branch-coverage.py"
SPEC = importlib.util.spec_from_file_location("check_branch_coverage", SCRIPT)
CHECKER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(CHECKER)


def report(covered, total):
    return f'<coverage branch-rate="1" branches-covered="{covered}" branches-valid="{total}"/>'.encode()


class BranchCoverageEvidenceTests(unittest.TestCase):
    def test_exact_threshold(self):
        actual = CHECKER.evaluate(report(900, 1000))
        self.assertEqual(actual["status"], "PASS")
        self.assertEqual(actual["percent"], "90.00")

    def test_rounded_value_is_not_a_pass(self):
        actual = CHECKER.evaluate(report(899999, 1000000))
        self.assertEqual(actual["status"], "FAIL")
        self.assertEqual(actual["percent"], "89.99")

    def test_complete_value_is_reserved_for_complete_coverage(self):
        actual = CHECKER.evaluate(report(999999, 1000000), 90)
        self.assertEqual(actual["status"], "PASS")
        self.assertEqual(actual["percent"], "99.99")
        self.assertEqual(CHECKER.evaluate(report(10, 10))["percent"], "100.00")

    def test_display_and_receipt_do_not_depend_on_ambient_decimal_precision(self):
        data = report(4013, 5213)
        with localcontext() as context:
            context.prec = 2
            actual = CHECKER.evaluate(data)
        self.assertEqual("76.98", actual["percent"])
        self.assertEqual("FAIL", actual["status"])
        self.assertEqual(sha256(data).hexdigest(), actual["reportSha256"])

    def test_untrusted_display_branch_rate_does_not_override_real_counts(self):
        self.assertEqual(CHECKER.evaluate(report(45, 50), 91)["status"], "FAIL")

    def test_empty_inconsistent_or_invalid_denominators_are_rejected(self):
        for covered, total in ((0, 0), (12, 10), (1, -2), ("NaN", 3)):
            with self.subTest(covered=covered, total=total), self.assertRaises(ValueError):
                CHECKER.evaluate(report(covered, total))

    def test_xml_with_dtd_does_not_load(self):
        with self.assertRaises(ValueError):
            CHECKER.evaluate(b'<!DOCTYPE coverage [<!ENTITY token "90">]><coverage/>')

    def test_malformed_report_with_only_percent_is_not_evidence(self):
        with self.assertRaises(ValueError):
            CHECKER.evaluate(b'<coverage branch-rate="0.99"/>')

    def test_frozen_threshold_is_bounded(self):
        for threshold in (0, 101, True):
            with self.subTest(threshold=threshold), self.assertRaises(ValueError):
                CHECKER.evaluate(report(10, 10), threshold)


if __name__ == "__main__":
    unittest.main()
