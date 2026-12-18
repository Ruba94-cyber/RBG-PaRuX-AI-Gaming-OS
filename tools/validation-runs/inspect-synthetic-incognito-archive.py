#!/usr/bin/env python3
"""Check only synthetic paired Incognito markers in an explicitly authorized test ZIP."""
import json
import os
import re
import sqlite3
import stat
import sys
import zipfile

FIELDS = ("ordinaryPhone", "ordinaryWindows", "privatePhone", "privatePhoneFollowUp",
          "privateWindows", "privateWindowsFollowUp")
MAX_DB_BYTES = 32 * 1024 * 1024
MAX_ZIP_BYTES = 128 * 1024 * 1024
MAX_INPUT = 1024


def result(controls=(False, False), private=(None, None)):
    def absence(found):
        return "FAIL" if found else "PASS" if found is False and all(controls) else "BLOCKED"

    return {
        "ordinaryPhoneIncludedInArchive": "PASS" if controls[0] else "BLOCKED",
        "ordinaryWindowsIncludedInArchive": "PASS" if controls[1] else "BLOCKED",
        "phonePrivateAbsentFromArchive": absence(private[0]),
        "windowsPrivateAbsentFromArchive": absence(private[1]),
    }


def markers_from(raw):
    def exact_fields(pairs):
        if len(pairs) != len(FIELDS) or {k for k, _ in pairs} != set(FIELDS):
            raise ValueError
        return dict(pairs)

    if len(raw) > MAX_INPUT:
        raise ValueError
    parsed = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=exact_fields)
    if type(parsed) is not dict or set(parsed) != set(FIELDS):
        raise ValueError
    markers = tuple(parsed[field] for field in FIELDS)
    if any(type(m) is not str or not re.fullmatch(r"PARUX-TEST-[0-9A-F]{32}", m) for m in markers):
        raise ValueError
    if len(set(markers)) != len(markers):
        raise ValueError
    return markers


def inspect(path, markers):
    descriptor = os.open(path, os.O_RDONLY | getattr(os, "O_NONBLOCK", 0) | getattr(os, "O_BINARY", 0))
    with os.fdopen(descriptor, "rb") as source:
        metadata = os.fstat(source.fileno())
        if not stat.S_ISREG(metadata.st_mode) or metadata.st_size > MAX_ZIP_BYTES:
            raise ValueError
        return inspect_zip(source, markers)


def inspect_zip(source, markers):
    with zipfile.ZipFile(source) as archive:
        entries = [item for item in archive.infolist()
                   if item.filename.lower() == "conversations.db"]
        if len(entries) != 1 or entries[0].filename != "conversations.db":
            raise ValueError
        if not 0 < entries[0].file_size <= MAX_DB_BYTES:
            raise ValueError
        if any(item.filename.lower() in {"conversations.db-wal", "conversations.db-shm",
                                         "conversations.db-journal"} for item in archive.infolist()):
            raise ValueError
        with archive.open(entries[0]) as data:
            blob = data.read(MAX_DB_BYTES + 1)
        if len(blob) != entries[0].file_size or not blob.startswith(b"SQLite format 3\x00"):
            raise ValueError

    # No disk extraction or connection to a product database. Refuse alternate
    # table types before reading. A progress bound keeps the optional check small.
    db = sqlite3.connect(":memory:")
    try:
        db.enable_load_extension(False)
        db.deserialize(blob)
        db.execute("PRAGMA trusted_schema = OFF")
        db.execute("PRAGMA query_only = ON")
        remaining = 20_000

        def budget():
            nonlocal remaining
            remaining -= 1
            return remaining <= 0

        db.set_progress_handler(budget, 1000)
        if [row[2] for row in db.execute("PRAGMA main.table_list") if row[1] == "conversations"] != ["table"]:
            raise ValueError
        columns = {row[1]: row[6] for row in db.execute("PRAGMA main.table_xinfo(conversations)")}
        if any(columns.get(name) != 0 for name in ("title", "document_json")):
            raise ValueError
        found = [False] * len(markers)
        try:
            for title, document in db.execute("SELECT title, document_json FROM main.conversations NOT INDEXED"):
                if type(title) is not str or type(document) is not str:
                    raise ValueError
                # Synthetic marker alphabet passes through the product JSON encoder unchanged.
                # Only retained logical rows are assessed, not deleted/file-system remnants.
                for i, marker in enumerate(markers):
                    found[i] |= marker in title or marker in document
        except (sqlite3.Error, ValueError):
            return result(private=(found[2] or found[3] or None, found[4] or found[5] or None))
        return result(found[:2], (found[2] or found[3], found[4] or found[5]))
    finally:
        db.close()


def main():
    report = result()
    if len(sys.argv) == 3 and sys.argv[1] == "--authorized-synthetic-archive":
        try:
            report = inspect(sys.argv[2], markers_from(sys.stdin.buffer.read(MAX_INPUT + 1)))
        except (OSError, ValueError, UnicodeError, RecursionError, AttributeError, RuntimeError,
                sqlite3.Error, zipfile.BadZipFile, NotImplementedError):
            pass
    print(json.dumps(report, separators=(",", ":")))
    return 0 if all(value == "PASS" for value in report.values()) else 1


if __name__ == "__main__":
    sys.exit(main())
