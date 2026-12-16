"""Synthetic summaries only: never invoke Packet Monitor or read capture files."""
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import unittest

TOOL = Path(__file__).resolve().parents[2] / "tools/validation-runs/assess-packet-observation.py"
SPEC = importlib.util.spec_from_file_location("packet_observation", TOOL)
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def fixture(directional=False):
    scope = dict(component=17, family="IPv4", transport="TCP", pathKind="direct",
                 startSecond=0, endSecond=10, lost=False, wrapped=False)
    summary = dict(schema=2 if directional else 1, observation="Egress", component=17,
                   maximumWindowSeconds=20, samePathConfirmed=True, onlyIntendedActivity=True,
                   control=dict(scope, positiveObserved=True),
                   workload=dict(scope, startSecond=11, endSecond=21, attributedOutbound=0,
                                 unattributedOutbound=0, attributionComplete=True))
    if directional:
        summary["control"]["outboundPositiveObserved"] = True
    return summary


class PacketObservationTests(unittest.TestCase):
    def assert_assessment(self, data, status, reason):
        result, code = MODULE.parse_and_assess(json.dumps(data).encode())
        self.assertEqual(status, result["status"])
        self.assertEqual(reason, result["reason"])
        self.assertEqual("NOT CERTIFIED", result["enforcedIsolation"])
        self.assertEqual("OPERATOR SUMMARY ONLY", result["evidence"])
        self.assertEqual(0 if status in ("OUTBOUND_OBSERVED", "NONE_DETECTED_IN_SCOPED_WINDOW") else 2, code)
        self.assertNotIn("component", result)
        return result

    def test_scoped_zero_is_not_an_isolation_claim(self):
        result = self.assert_assessment(fixture(directional=True), "NONE_DETECTED_IN_SCOPED_WINDOW", "observed_scope_only")
        self.assertEqual(0, result["attributedOutbound"])
        self.assertEqual("IPv4", result["family"])

    def test_legacy_or_observed_without_outbound_visibility_cannot_support_scoped_zero(self):
        for directional in (False, True):
            with self.subTest(directional=directional):
                data = fixture(directional=directional)
                if directional:
                    data["control"]["outboundPositiveObserved"] = False  # Ingress only or unknown.
                result = self.assert_assessment(data, "INCONCLUSIVE", "outbound_positive_control_not_observed")
                self.assertEqual(0, result["attributedOutbound"])
                self.assertEqual(0, result["unattributedOutbound"])

    def test_directional_control_is_strictly_typed_required_and_consistent(self):
        for malformed in (None, "true", 1, [], {"direction": "outbound"}):
            with self.subTest(malformed=malformed):
                data = fixture(directional=True)
                data["control"]["outboundPositiveObserved"] = malformed
                self.assert_assessment(data, "INCONCLUSIVE", "invalid_operator_summary")
        missing = fixture(directional=True)
        del missing["control"]["outboundPositiveObserved"]
        self.assert_assessment(missing, "INCONCLUSIVE", "invalid_operator_summary")
        contradictory = fixture(directional=True)
        contradictory["control"]["positiveObserved"] = False
        self.assert_assessment(contradictory, "INCONCLUSIVE", "invalid_operator_summary")
        legacy_with_extra_field = fixture()
        legacy_with_extra_field["control"]["outboundPositiveObserved"] = True
        self.assert_assessment(legacy_with_extra_field, "INCONCLUSIVE", "invalid_operator_summary")
        raw = json.dumps(fixture(directional=True)).replace('"outboundPositiveObserved": true',
            '"outboundPositiveObserved": false, "outboundPositiveObserved": true').encode()
        self.assertEqual("invalid_operator_summary", MODULE.parse_and_assess(raw)[0]["reason"])

    def test_directional_schema_does_not_change_attributed_positive_or_loopback_diagnostics(self):
        data = fixture(directional=True)
        data["control"]["outboundPositiveObserved"] = False
        data["workload"]["attributedOutbound"] = 1
        self.assert_assessment(data, "OUTBOUND_OBSERVED", "attributed_events_in_scoped_window")
        data["observation"] = "LoopbackControl"
        self.assert_assessment(data, "NOT RUN", "egress_not_observed_by_loopback_control")

    def test_directional_claim_does_not_override_same_scope_or_attribution_fences(self):
        data = fixture(directional=True)
        data["workload"]["transport"] = "UDP"
        self.assert_assessment(data, "INCONCLUSIVE", "coverage_mismatch")
        data["workload"]["transport"] = data["control"]["transport"]
        data["workload"]["attributionComplete"] = False
        self.assert_assessment(data, "INCONCLUSIVE", "attribution_incomplete")

    def test_positive_operator_report_remains_actionable_without_certifying_coverage(self):
        for scope, key, value, reason in (
                ("control", "lost", True, "loss_or_wrap"),
                ("workload", "wrapped", True, "loss_or_wrap"),
                ("control", "positiveObserved", False, "positive_control_not_observed"),
                ("workload", "family", "IPv6", "coverage_mismatch"),
                ("workload", "startSecond", 10, "windows_not_ordered_and_separate"),
                (None, "onlyIntendedActivity", False, "workload_not_confirmed")):
            with self.subTest(reason=reason):
                data = fixture()
                data["workload"]["attributedOutbound"] = 3
                (data if scope is None else data[scope])[key] = value
                result = self.assert_assessment(data, "INCONCLUSIVE", reason)
                self.assertEqual(3, result["operatorReportedAttributedOutbound"])
                for field in ("attributedOutbound", "unattributedOutbound", "startSecond", "endSecond"):
                    self.assertNotIn(field, result)
                data["workload"]["attributedOutbound"] = 0
                result = self.assert_assessment(data, "INCONCLUSIVE", reason)
                self.assertNotIn("operatorReportedAttributedOutbound", result)

    def test_invalid_inputs_and_loopback_diagnostics_never_preserve_egress_count(self):
        for suffix in ("invalid", "loopback-kind", "loopback-observation"):
            with self.subTest(suffix=suffix):
                data = fixture()
                data["workload"]["attributedOutbound"] = 3
                if suffix == "invalid":
                    data["workload"]["private-extra"] = "private-canary"
                    verdict = ("INCONCLUSIVE", "invalid_operator_summary")
                elif suffix == "loopback-kind":
                    data["workload"]["pathKind"] = "loopback"
                    verdict = ("INCONCLUSIVE", "coverage_mismatch")
                else:
                    data["observation"] = "LoopbackControl"
                    data["control"]["lost"] = True
                    verdict = ("INCONCLUSIVE", "loss_or_wrap")
                result = self.assert_assessment(data, *verdict)
                self.assertNotIn("operatorReportedAttributedOutbound", result)
                self.assertNotIn("private-canary", json.dumps(result))

    def test_confirmed_egress_remains_visible_if_other_events_are_unattributed(self):
        data = fixture()
        data["workload"].update(attributedOutbound=3, unattributedOutbound=2, attributionComplete=False)
        result = self.assert_assessment(data, "OUTBOUND_OBSERVED", "attributed_events_in_scoped_window")
        self.assertEqual(3, result["attributedOutbound"])
        self.assertEqual(2, result["unattributedOutbound"])

    def test_unknown_events_or_incomplete_attribution_cannot_certify_zero(self):
        for unknown in (0, 1):
            with self.subTest(unattributed=unknown):
                data = fixture()
                data["workload"].update(unattributedOutbound=unknown, attributionComplete=False)
                self.assert_assessment(data, "INCONCLUSIVE", "attribution_incomplete")

    def test_positive_control_route_and_scope_must_match(self):
        for key, value in (("component", 18), ("family", "IPv6"), ("transport", "UDP"), ("pathKind", "vpn")):
            with self.subTest(key=key):
                data = fixture()
                data["workload"][key] = value
                self.assert_assessment(data, "INCONCLUSIVE", "coverage_mismatch")
        data = fixture()
        data["samePathConfirmed"] = False
        self.assert_assessment(data, "INCONCLUSIVE", "coverage_mismatch")
        data = fixture()
        data["control"]["positiveObserved"] = False
        self.assert_assessment(data, "INCONCLUSIVE", "positive_control_not_observed")

    def test_loss_wrap_and_reversed_or_shared_windows_are_not_usable(self):
        for field in ("control", "workload"):
            for key in ("lost", "wrapped"):
                with self.subTest(field=field, key=key):
                    data = fixture()
                    data[field][key] = True
                    self.assert_assessment(data, "INCONCLUSIVE", "loss_or_wrap")
        for first, last in ((0, 10), (5, 15), (10, 5), (11, 40)):
            with self.subTest(first=first, last=last):
                data = fixture()
                data["workload"].update(startSecond=first, endSecond=last)
                reason = "windows_not_ordered_and_separate" if (first, last) in ((0, 10), (5, 15)) else "invalid_operator_summary"
                self.assert_assessment(data, "INCONCLUSIVE", reason)

    def test_shared_whole_second_cannot_establish_window_separation(self):
        for directional, attributed in ((True, 0), (True, 1), (False, 1)):
            with self.subTest(directional=directional, attributed=attributed):
                data = fixture(directional=directional)
                data["workload"].update(startSecond=10, endSecond=20, attributedOutbound=attributed)
                shared = self.assert_assessment(data, "INCONCLUSIVE", "windows_not_ordered_and_separate")
                self.assertNotIn("startSecond", shared)
                self.assertNotIn("endSecond", shared)
                data["workload"].update(startSecond=11, endSecond=21)
                separated = ("OUTBOUND_OBSERVED", "attributed_events_in_scoped_window") if attributed else (
                    "NONE_DETECTED_IN_SCOPED_WINDOW", "observed_scope_only")
                self.assert_assessment(data, *separated)

    def test_loopback_and_other_workloads_do_not_certify_egress(self):
        data = fixture()
        data["control"]["pathKind"] = data["workload"]["pathKind"] = "loopback"
        self.assert_assessment(data, "NOT RUN", "egress_not_observed_by_loopback_control")
        data = fixture()
        data["observation"] = "LoopbackControl"
        self.assert_assessment(data, "NOT RUN", "egress_not_observed_by_loopback_control")
        data = fixture()
        data["onlyIntendedActivity"] = False
        self.assert_assessment(data, "INCONCLUSIVE", "workload_not_confirmed")

    def test_refuses_private_fields_duplicate_keys_and_invalid_values_without_echo(self):
        for key, value in (("host", "private-canary"), ("port", 123), ("attributedOutbound", True),
                           ("unattributedOutbound", 1), ("attributedOutbound", -1)):
            with self.subTest(key=key, value=value):
                data = fixture()
                data["workload"][key] = value
                result = self.assert_assessment(data, "INCONCLUSIVE", "invalid_operator_summary")
                self.assertNotIn("private-canary", json.dumps(result))
        for raw in (b'{"schema":1,"schema":1}', b"x" * 4097, b"\xff", b"[" * 1500 + b"]" * 1500):
            self.assertEqual("invalid_operator_summary", MODULE.parse_and_assess(raw)[0]["reason"])

    def test_cli_reads_only_small_stdin_and_never_treats_no_input_as_evidence(self):
        absent = subprocess.run([sys.executable, str(TOOL)], input=b"", capture_output=True, check=False)
        self.assertEqual(2, absent.returncode)
        self.assertEqual("NOT RUN", json.loads(absent.stdout)["status"])
        supplied = subprocess.run([sys.executable, str(TOOL)], input=json.dumps(fixture(directional=True)).encode(),
                                  capture_output=True, check=False)
        self.assertEqual(0, supplied.returncode)
        self.assertEqual("NONE_DETECTED_IN_SCOPED_WINDOW", json.loads(supplied.stdout)["status"])
        extra = subprocess.run([sys.executable, str(TOOL), "private-canary.etl"], capture_output=True, check=False)
        self.assertEqual(2, extra.returncode)
        self.assertNotIn(b"private-canary", extra.stdout + extra.stderr)


if __name__ == "__main__":
    unittest.main()
