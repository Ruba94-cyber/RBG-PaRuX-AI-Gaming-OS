#!/usr/bin/env python3
"""Check numeric branch evidence from a declared critical scope.

A coverage report does not prove which requirements were exercised. An honest
gate also needs a passing test report and the matching source/scope.
"""
import argparse
from hashlib import sha256
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET


BRANCH_FRACTION = re.compile(r"[0-9]{1,3}(?:\.[0-9]{1,12})?% \(([0-9]{1,12})/([0-9]{1,12})\)")


def verify_method_branch_counts(report, covered, total):
    """Recount the pinned Coverlet reporter's detailed method rows once."""
    current_covered = current_total = 0
    # Coverlet also copies method lines into class-level summaries. Summing
    # both representations would double the denominator and numerator.
    inventory = []
    for package in report.iterfind("packages/package"):
        for cls in package.iterfind("classes/class"):
            class_total = 0
            branch_methods = set()
            for method in cls.iterfind("methods/method"):
                # The Coverlet reporter supplies the method name and signature.
                # A repeated named branch-bearing row cannot count as another
                # overload even if copied run totals also agree. Keep the
                # numeric-only behavior of older unnamed diagnostic fragments.
                identity = (method.get("name"), method.get("signature"))
                if identity in branch_methods:
                    raise ValueError("duplicate Cobertura branch method identity")
                has_branches = False
                # Coverlet emits a method-local dictionary of source lines.
                # A line shared by different methods is legitimate.
                positions = set()
                for line in method.iterfind("lines/line"):
                    number = line.get("number", "")
                    if not re.fullmatch(r"[1-9][0-9]{0,9}", number) or number in positions:
                        raise ValueError("invalid or duplicate Cobertura method line identity")
                    positions.add(number)
                    branch = line.get("branch", "").lower()
                    fraction = line.get("condition-coverage")
                    if branch == "false" and fraction is None:
                        continue
                    match = BRANCH_FRACTION.fullmatch(fraction or "")
                    if branch != "true" or match is None:
                        raise ValueError("invalid Cobertura method-level branch counts")
                    hit, count = map(int, match.groups())
                    if not 0 <= hit <= count or not 0 < count:
                        raise ValueError("invalid Cobertura method-level branch counts")
                    has_branches = True
                    class_total += count
                    current_covered += hit
                    current_total += count
                    if current_covered > covered or current_total > total:
                        raise ValueError("Cobertura method-level branch counts do not match report totals")
                if has_branches and all(identity):
                    branch_methods.add(identity)
            if class_total:
                inventory.append({"package": package.get("name", ""), "class": cls.get("name", ""),
                                  "file": cls.get("filename", ""), "branches": class_total})
    if (current_covered, current_total) != (covered, total):
        raise ValueError("Cobertura method-level branch counts do not match report totals")

    return inventory


def evaluate(cobertura, minimum=90, *, require_branch_details=False, include_inventory=False):
    if type(minimum) is not int or not 1 <= minimum <= 100:
        raise ValueError("the threshold must be a whole percentage from 1 to 100")
    if len(cobertura) > 16 * 1024 * 1024:
        raise ValueError("coverage evidence exceeds 16 MiB")
    try:
        # Coverlet writes UTF-8. Refuse declaration/entity expansion in evidence.
        source = cobertura.decode("utf-8-sig")
        if "<!DOCTYPE" in source.upper() or "<!ENTITY" in source.upper():
            raise ValueError("DTD and XML entity declarations are not allowed")
        report = ET.fromstring(source)
        if report.tag != "coverage":
            raise ValueError("expected a Cobertura coverage root")
        counts = [report.attrib.get(name, "") for name in ("branches-covered", "branches-valid")]
        if not all(value and value.isascii() and value.isdecimal() and len(value) <= 12 for value in counts):
            raise ValueError("coverage evidence must declare decimal branch counts")
        covered, total = map(int, counts)
    except (UnicodeError, ET.ParseError) as error:
        raise ValueError("invalid Cobertura evidence") from error
    if not 0 < total or not 0 <= covered <= total:
        raise ValueError("invalid or empty branch denominator")
    inventory = None
    if require_branch_details or include_inventory:
        inventory = verify_method_branch_counts(report, covered, total)
    # Report a lower bound at two decimals; never show the threshold for a
    # failure, or 100% for incomplete coverage. Use exact integer arithmetic.
    hundredths = covered * 10_000 // total
    return {
        "reportSha256": sha256(cobertura).hexdigest(),
        "scope": "numeric branch coverage only",
        "branchDetails": "MATCHED METHOD COUNTS" if inventory is not None else "NOT CHECKED",
        **({"branchInventory": inventory} if include_inventory else {}),
        "branchesCovered": covered,
        "branchesTotal": total,
        "percent": f"{hundredths // 100}.{hundredths % 100:02d}",
        "minimumPercent": minimum,
        "status": "PASS" if covered * 100 >= minimum * total else "FAIL",
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cobertura", type=Path)
    parser.add_argument("--minimum", type=int, default=90)
    parser.add_argument("--require-branch-details", action="store_true",
                        help="Require Coverlet method lines to match the report counters")
    parser.add_argument("--emit-inventory", action="store_true",
                        help="Emit branch-bearing package/class/file rows for independent scope review")
    args = parser.parse_args()
    try:
        with args.cobertura.open("rb") as source:
            result = evaluate(source.read(16 * 1024 * 1024 + 1), args.minimum,
                              require_branch_details=args.require_branch_details, include_inventory=args.emit_inventory)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2))
    return 0 if result["status"] == "PASS" else 1


if __name__ == "__main__":
    raise SystemExit(main())
