#!/usr/bin/env python3
"""Check numeric branch evidence from a declared critical scope.

A coverage report does not prove which requirements were exercised. An honest
gate also needs a passing test report and the matching source/scope.
"""
import argparse
from hashlib import sha256
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def evaluate(cobertura, minimum=90):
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
    # Report a lower bound at two decimals; never show the threshold for a
    # failure, or 100% for incomplete coverage. Use exact integer arithmetic.
    hundredths = covered * 10_000 // total
    return {
        "reportSha256": sha256(cobertura).hexdigest(),
        "scope": "numeric branch coverage only",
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
    args = parser.parse_args()
    try:
        with args.cobertura.open("rb") as source:
            result = evaluate(source.read(16 * 1024 * 1024 + 1), args.minimum)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2))
    return 0 if result["status"] == "PASS" else 1


if __name__ == "__main__":
    raise SystemExit(main())
