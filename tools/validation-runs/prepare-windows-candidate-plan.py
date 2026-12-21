#!/usr/bin/env python3
"""Emit a local draft MSI and Corporate ZIP candidate plan; do not verify or run a package."""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import re
import runpy
import stat

INVENTORY = runpy.run_path(str(Path(__file__).with_name("inventory-pre-signing-candidate.py")))
InvalidInput = INVENTORY["InvalidInput"]
require = INVENTORY["require"]
RECEIPT_SUFFIX = ".pre-signing-receipt.json"


def observe(root, name, suffix, limit):
    path = INVENTORY["relative_file"](root, name, suffix)
    metadata = path.lstat()
    require(stat.S_ISREG(metadata.st_mode) and not INVENTORY["linked"](metadata)
            and not INVENTORY["deferred"](metadata) and 0 < metadata.st_size <= limit,
            "a selected file is empty, oversized, redirected or unavailable")
    return path, INVENTORY["fingerprint"](metadata)


def prepare(root, revision, msi, corporate):
    require(isinstance(revision, str) and INVENTORY["HEX40"].fullmatch(revision),
            "supply the reviewed lowercase 40-hex source commit")
    root = root.absolute()
    if os.name == "nt":
        require(re.fullmatch(r"[A-Za-z]:", root.drive), "use a local drive-letter plan directory")
    directory = INVENTORY["inspect_plan_path"](root)
    require(stat.S_ISDIR(directory.st_mode) and str(root.resolve(strict=True)) == str(root),
            "use an ordinary exact plan directory")

    files, plan, observed_names, identities = [], {}, set(), set()
    for kind, name in (("windows-msi", msi), ("corporate-portable", corporate)):
        try:
            receipt_name = name + RECEIPT_SUFFIX
            for relative, suffix, limit in (
                (name, INVENTORY["KINDS"][kind], INVENTORY["MAX_ARTIFACT"]),
                (receipt_name, ".json", INVENTORY["MAX_JSON"]),
            ):
                path, stamp = observe(root, relative, suffix, limit)
                name_key, identity = relative.casefold(), stamp[:2]
                require(name_key not in observed_names and identity not in identities,
                        "a selected input is reused")
                observed_names.add(name_key)
                identities.add(identity)
                files.append((kind, relative, suffix, limit, path, stamp))
            plan[kind] = {"path": name, "receipt": receipt_name}
        except (OSError, ValueError, RuntimeError) as error:
            raise InvalidInput(f"{kind}: select one ordinary artifact and its adjacent producer receipt") from error

    for artifact, receipt in zip(files[::2], files[1::2]):
        kind, _, _, _, artifact_path, artifact_stamp = artifact
        try:
            _, _, stamp, data = INVENTORY["measure"](receipt[-2], INVENTORY["MAX_JSON"], collect=True)
            require(stamp == receipt[-1], "the producer receipt changed")
            name, size, _, source = INVENTORY["file_binding"](INVENTORY["decode_json"](data), kind)
            require(name == artifact_path.name and size == artifact_stamp[2] and source == revision,
                    "the producer receipt does not bind this artifact and reviewed source")
        except (OSError, ValueError, RuntimeError) as error:
            raise InvalidInput(f"{kind}: the producer receipt is invalid or does not bind the selected artifact and source") from error

    # No package bytes are opened. Recheck all input path observations before
    # emitting the draft; consumers still hash artifacts and validate evidence.
    after = INVENTORY["inspect_plan_path"](root)
    require((after.st_dev, after.st_ino) == (directory.st_dev, directory.st_ino),
            "the plan directory changed during preparation")
    for kind, relative, suffix, limit, path, stamp in files:
        current, current_stamp = observe(root, relative, suffix, limit)
        require(current == path and current_stamp == stamp, f"{kind}: a selected input changed during preparation")
    return {"schemaVersion": 1, "sourceCommit": revision, "artifacts": plan}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", required=True, type=Path, help="existing directory where the draft plan would be saved")
    parser.add_argument("--expected-source-commit", required=True, help="independently reviewed full source commit")
    parser.add_argument("--msi", required=True, help="exact MSI path relative to the plan directory")
    parser.add_argument("--corporate", required=True, help="exact Corporate ZIP path relative to the plan directory")
    args = parser.parse_args()
    try:
        plan = prepare(args.root, args.expected_source_commit, args.msi, args.corporate)
    except InvalidInput as error:
        parser.exit(2, f"Draft not emitted: {error}.\n")
    except (OSError, ValueError, RuntimeError):
        parser.exit(2, "Draft not emitted: a selected input is missing, unreadable or invalid.\n")
    print(json.dumps(plan, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
