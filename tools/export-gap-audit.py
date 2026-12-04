#!/usr/bin/env python3
"""Export the archived plan-audit rows without treating them as current acceptance."""
import argparse
from collections import Counter
import csv
import json
from hashlib import sha256
from pathlib import Path
import re
import sys

STATUSES = re.compile(r"\b(DONE-CODE|NEEDS-REAL-EVIDENCE|MISSING-CODE|SUPERSEDED)\b")
FIELDS = (
    "id", "audit_section", "audit_line", "plan_reference", "item",
    "old_status", "audit_status", "audit_status_details", "evidence_hint",
    "remaining_at_audit", "current_review", "review_commit", "evidence", "next_action",
)
TABLE_HEADER = ("plan line", "old status", "current status")


def read_audit(lines):
    section = None
    reading_table = False
    seen = set()
    rows = []
    for line_number, raw in enumerate(lines, 1):
        line = raw.strip()
        part = re.fullmatch(r"## Part ([1-4])", line)
        if part:
            section = int(part.group(1))
            reading_table = False
        if not section or not line.startswith("|"):
            reading_table = False
            continue
        if not line.endswith("|"):
            raise ValueError(f"Unclosed audit table row at line {line_number}")
        cells = [c.strip() for c in re.split(r"(?<=\s)\|(?=\s)", line[1:-1])]
        if len(cells) >= 4 and tuple(cells[i].lower() for i in (0, 2, 3)) == TABLE_HEADER:
            reading_table = True
            continue
        if not reading_table or re.fullmatch(r"\|(?:\s*:?-{3,}:?\s*\|)+", line):
            continue
        if len(cells) != 6:
            raise ValueError(f"Unexpected audit table columns at line {line_number}")
        ref, item, old, details, evidence, remaining = cells
        statuses = tuple(dict.fromkeys(STATUSES.findall(details)))
        primary = STATUSES.match(details.lstrip("*"))
        if primary:
            status = primary.group(1)
        elif len(statuses) > 1:
            status = "MIXED"
        elif statuses:
            status = statuses[0]
        elif details.startswith("See section "):
            status = "REFERENCE"
        elif details.startswith("Out of scope "):
            status = "OUT OF AUDIT"
        else:
            raise ValueError(f"Unclassified historical audit row at line {line_number}")
        identifier = "AUD-20261201-" + sha256(f"{section}\0{ref}\0{item}".encode()).hexdigest()[:16]
        if identifier in seen:
            raise ValueError(f"Duplicate audit identity at line {line_number}: {identifier}")
        seen.add(identifier)
        rows.append(dict(zip(FIELDS, (
            identifier, section, line_number, ref, item, old, status, details, evidence,
            remaining, "NOT RECONCILED", "", "", "",
        ), strict=True)))
    if not rows:
        raise ValueError("No matching historical audit tables found")
    return rows



REVIEW_STATES = {"OPEN", "SOURCE VERIFIED", "BLOCKED", "CLOSED", "SUPERSEDED", "SCOPE DECISION"}


def apply_reconciliations(rows, decisions):
    if not isinstance(decisions, list):
        raise ValueError("Reconciliation ledger must be a list")
    by_id = {row["id"]: row for row in rows}
    updates = {}
    for decision in decisions:
        if not isinstance(decision, dict):
            raise ValueError("Reconciliation decision must be an object")
        key = decision.get("id")
        if not isinstance(key, str) or key not in by_id or key in updates:
            raise ValueError(f"Unknown or duplicate reconciliation id: {key!r}")
        status, commit, evidence, next_action = (
            decision.get("status"), decision.get("review_commit"), decision.get("evidence"), decision.get("next_action")
        )
        if (not isinstance(status, str) or status not in REVIEW_STATES or
                not isinstance(commit, str) or not re.fullmatch(r"[a-f0-9]{40}", commit) or
                not isinstance(evidence, str) or not evidence.strip() or
                not isinstance(next_action, str) or not next_action.strip()):
            raise ValueError(f"Incomplete or invalid decision for {key}")
        updates[key] = dict(current_review=status, review_commit=commit, evidence=evidence, next_action=next_action)
    for key, update in updates.items():
        by_id[key].update(update)
    return rows


def strict_reconciliation_object(pairs):
    record = {}
    for key, value in pairs:
        if key in record:
            raise ValueError("duplicate JSON property in reconciliation ledger")
        record[key] = value
    return record


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    default = Path(__file__).resolve().parents[1] / "docs" / "PLAN_AUDIT_2026-12-01.md"
    parser.add_argument("--audit", type=Path, default=default)
    parser.add_argument("--raw", action="store_true", help="Ignore the current reconciliation ledger")
    parser.add_argument("--reconciliations", type=Path, default=default.with_name("gap-reconciliation.json"))
    parser.add_argument("--summary", action="store_true", help="Show historical counts, not readiness")
    args = parser.parse_args()
    try:
        with args.audit.open(encoding="utf-8") as audit:
            rows = read_audit(audit)
        if not args.raw:
            with args.reconciliations.open(encoding="utf-8") as ledger:
                apply_reconciliations(rows, json.load(ledger, object_pairs_hook=strict_reconciliation_object))
    except OSError:
        print("Audit input could not be read.", file=sys.stderr)
        return 2
    except (ValueError, RecursionError) as error:
        print(f"Invalid audit input: {error}", file=sys.stderr)
        return 2
    if args.summary:
        print(f"Historical rows: {len(rows)} (not deduplicated requirements)")
        counts = Counter(row["audit_status"] for row in rows)
        for status in sorted(counts):
            print(f"{status}: {counts[status]}")
        print("Current review coverage (not release progress):")
        for status, count in sorted(Counter(row["current_review"] for row in rows).items()):
            print(f"{status}: {count}")
    else:
        writer = csv.DictWriter(sys.stdout, fieldnames=FIELDS, delimiter="\t", lineterminator="\n")
        writer.writeheader()
        writer.writerows(rows)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
