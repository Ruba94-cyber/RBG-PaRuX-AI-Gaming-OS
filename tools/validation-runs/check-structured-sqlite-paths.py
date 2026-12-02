#!/usr/bin/env python3
"""Source ratchet for known direct SQLite connection-string path constructions."""
import argparse
import json
from pathlib import Path
import re


SOURCE_KEY = r"data\s*source\s*="
CONSTRUCTOR = r"\bnew\s+(?:Microsoft\.Data\.Sqlite\.)?SqliteConnection\s*\(\s*"
# Catch the legacy direct concatenation and interpolation shapes. This is
# intentionally a targeted regression check, not a C# parser or security scan.
FORMS = (
    re.compile(CONSTRUCTOR + r'@?"\s*' + SOURCE_KEY + r'[^"\n]*"\s*\+', re.IGNORECASE),
    re.compile(CONSTRUCTOR + r'(?:\$@?|@\$)"+\s*' + SOURCE_KEY + r'[^"\n]*\{', re.IGNORECASE),
)


def violations(text):
    # Blank full-line comments without changing source offsets or line ordering.
    cleaned = re.sub(r"(?m)^[ \t]*//[^\r\n]*", lambda m: " " * len(m[0]), text)
    return sorted({text.count("\n", 0, m.start()) + 1 for pattern in FORMS for m in pattern.finditer(cleaned)})


def evaluate(root):
    source = root / "src" / "PaRuX.Server"
    if not (source / "PaRuX.Server.csproj").is_file():
        raise ValueError("no PaRuX.Server project found under the supplied repository root")
    findings = []
    files = 0
    for file in sorted(source.rglob("*.cs")):
        if {"bin", "obj"}.intersection(file.relative_to(source).parts):
            continue
        if file.is_symlink():
            raise ValueError("unexpected linked source file; use an ordinary checkout")
        files += 1
        path = file.relative_to(root).as_posix()
        for line in violations(file.read_text(encoding="utf-8-sig")):
            findings.append({"path": path, "line": line})
    if files == 0:
        raise ValueError("no Core C# source checked")
    return {
        "scope": "known direct Core SqliteConnection path concatenation and interpolation forms",
        "files": files,
        "status": "FAIL" if findings else "PASS",
        "findings": findings,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", type=Path, default=Path(__file__).resolve().parents[2])
    args = parser.parse_args()
    try:
        result = evaluate(args.repo.resolve())
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2))
    return int(result["status"] == "FAIL")


if __name__ == "__main__":
    raise SystemExit(main())
