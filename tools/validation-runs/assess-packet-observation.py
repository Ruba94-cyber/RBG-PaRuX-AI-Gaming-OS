#!/usr/bin/env python3
"""Assess one manual metadata-only PaRuX observation from a small JSON summary on stdin."""

import json
import sys

MAX_BYTES = 4096
MAX_EVENTS = 1_000_000
SCOPE_FIELDS = {"component", "family", "transport", "pathKind", "startSecond", "endSecond", "lost", "wrapped"}


def reject_duplicates(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate field")
        result[key] = value
    return result


def exact(value, fields):
    if type(value) is not dict or value.keys() != fields:
        raise ValueError("invalid shape")


def integer(number, low, high):
    return type(number) is int and low <= number <= high


def one_of(value, choices):
    return type(value) is str and value in choices


def check_window(window, extra_fields, maximum):
    exact(window, SCOPE_FIELDS | extra_fields)
    if (not integer(window["component"], 1, 2_147_483_647)
            or not one_of(window["family"], ("IPv4", "IPv6"))
            or not one_of(window["transport"], ("TCP", "UDP"))
            or not one_of(window["pathKind"], ("direct", "vpn", "virtual", "loopback"))
            or not integer(window["startSecond"], 0, 600)
            or not integer(window["endSecond"], 1, 600)
            or not 1 <= window["endSecond"] - window["startSecond"] <= maximum
            or type(window["lost"]) is not bool or type(window["wrapped"]) is not bool):
        raise ValueError("invalid window")


def report(status, reason, **coverage):
    return {
        "status": status, "reason": reason, "evidence": "OPERATOR SUMMARY ONLY",
        "enforcedIsolation": "NOT CERTIFIED", **coverage,
    }


def assess(summary):
    exact(summary, {"schema", "observation", "component", "maximumWindowSeconds",
                    "samePathConfirmed", "onlyIntendedActivity", "control", "workload"})
    if (not integer(summary["schema"], 1, 2)
            or not one_of(summary["observation"], ("Egress", "LoopbackControl"))
            or not integer(summary["component"], 1, 2_147_483_647)
            or not integer(summary["maximumWindowSeconds"], 5, 60)
            or type(summary["samePathConfirmed"]) is not bool
            or type(summary["onlyIntendedActivity"]) is not bool):
        raise ValueError("invalid summary")
    control, workload = summary["control"], summary["workload"]
    directional = summary["schema"] == 2
    control_fields = {"positiveObserved", "outboundPositiveObserved"} if directional else {"positiveObserved"}
    check_window(control, control_fields, summary["maximumWindowSeconds"])
    check_window(workload, {"attributedOutbound", "unattributedOutbound", "attributionComplete"},
                 summary["maximumWindowSeconds"])
    if (type(control["positiveObserved"]) is not bool
            or (directional and (type(control["outboundPositiveObserved"]) is not bool
                                 or (control["outboundPositiveObserved"] and not control["positiveObserved"])))
            or type(workload["attributionComplete"]) is not bool
            or not integer(workload["attributedOutbound"], 0, MAX_EVENTS)
            or not integer(workload["unattributedOutbound"], 0, MAX_EVENTS)
            or (workload["attributionComplete"] and workload["unattributedOutbound"] != 0)):
        raise ValueError("invalid observation")

    def inconclusive(reason, **coverage):
        # Keep a positive operator report actionable without treating it as
        # scoped evidence. Loopback diagnostics never report egress counts.
        if (summary["observation"] == "Egress" and workload["pathKind"] != "loopback"
                and workload["attributedOutbound"] > 0):
            coverage["operatorReportedAttributedOutbound"] = workload["attributedOutbound"]
        return report("INCONCLUSIVE", reason, **coverage)

    # Whole-second observations that share a boundary second cannot show
    # that the control stopped before the workload began at this precision.
    if control["endSecond"] >= workload["startSecond"]:
        return inconclusive("windows_not_ordered_and_separate")
    if (control["component"] != summary["component"] or workload["component"] != summary["component"]
            or not summary["samePathConfirmed"]
            or any(control[key] != workload[key] for key in ("family", "transport", "pathKind"))):
        return inconclusive("coverage_mismatch")
    if any(w[key] for w in (control, workload) for key in ("lost", "wrapped")):
        return inconclusive("loss_or_wrap")
    if not control["positiveObserved"]:
        return inconclusive("positive_control_not_observed")

    coverage = {key: control[key] for key in ("family", "transport", "pathKind")}
    if summary["observation"] == "LoopbackControl" or control["pathKind"] == "loopback":
        return report("NOT RUN", "egress_not_observed_by_loopback_control", **coverage)
    if not summary["onlyIntendedActivity"]:
        return inconclusive("workload_not_confirmed", **coverage)
    known, unknown = workload["attributedOutbound"], workload["unattributedOutbound"]
    counts = dict(attributedOutbound=known, unattributedOutbound=unknown, **coverage)
    if known > 0:
        return report("OUTBOUND_OBSERVED", "attributed_events_in_scoped_window", **counts)
    if unknown > 0 or not workload["attributionComplete"]:
        return report("INCONCLUSIVE", "attribution_incomplete", **counts)
    # Detecting the control in an unspecified or incoming direction does not show
    # that the same observed path was capable of seeing outgoing activity.
    if not directional or not control["outboundPositiveObserved"]:
        return report("INCONCLUSIVE", "outbound_positive_control_not_observed", **counts)
    return report("NONE_DETECTED_IN_SCOPED_WINDOW", "observed_scope_only", **counts)


def parse_and_assess(raw):
    if not raw:
        return report("NOT RUN", "no_operator_summary"), 2
    try:
        if len(raw) > MAX_BYTES:
            raise ValueError("size bound")
        result = assess(json.loads(raw.decode("utf-8"), object_pairs_hook=reject_duplicates))
    except (ValueError, RecursionError):
        return report("INCONCLUSIVE", "invalid_operator_summary"), 2
    return result, 0 if result["status"] in ("OUTBOUND_OBSERVED", "NONE_DETECTED_IN_SCOPED_WINDOW") else 2


def main():
    if len(sys.argv) != 1:
        print(json.dumps(report("INCONCLUSIVE", "stdin_summary_only")))
        return 2
    result, exit_code = parse_and_assess(sys.stdin.buffer.read(MAX_BYTES + 1))
    print(json.dumps(result, indent=2))
    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
