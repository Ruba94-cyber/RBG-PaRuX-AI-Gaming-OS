#!/usr/bin/env python3
"""Report NuGet declarations in an exact PaRuX.Server output pair, offline.

The owner supplies independent digests and the expected runtime target. This
checks bytes and declarations, not compiler provenance or installed DLLs.
Selected NuGet IDs may be from private feeds; keep this evidence local unless
its contents have been reviewed for disclosure. Nothing is uploaded or run.
"""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat

SOURCE = re.compile(r"[0-9a-f]{40}")
SHA256 = re.compile(r"[0-9a-f]{64}")
TARGET = re.compile(r"\.NETCoreApp,Version=v[0-9]{1,3}\.[0-9]{1,3}(?:/[a-z0-9][a-z0-9.-]{0,63})?")
PACKAGE = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,127}")
VERSION = re.compile(r"[0-9][A-Za-z0-9.+-]{0,127}")
DEPS_CAP = 8 * 1024 * 1024
DLL_CAP = 128 * 1024 * 1024
CHUNK = 1024 * 1024
MAX_TARGETS = 32
MAX_LIBRARIES = 4096
MAX_ASSET_DECLARATIONS = 16384
HOST = "PaRuX.Server"
DLL = HOST + ".dll"
DEPS = HOST + ".deps.json"
ASSETS = {"runtime": "runtime", "native": "native", "resources": "resources"}
KINDS = {"package", "project", "reference"}


class InvalidEvidence(ValueError):
    pass


def require(condition, message):
    if not condition:
        raise InvalidEvidence(message)


def reject_duplicate_properties(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "duplicate JSON property in dependency manifest")
        result[key] = value
    return result


def fingerprint(info):
    created_ns = getattr(info, "st_birthtime_ns", info.st_ctime_ns) if os.name == "nt" else info.st_ctime_ns
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, created_ns


def ordinary(info):
    return stat.S_ISREG(info.st_mode) and not (getattr(info, "st_file_attributes", 0) & 0x400)


def measure(path, cap, expected, collect=False):
    before = path.lstat()
    require(ordinary(before) and 0 < before.st_size <= cap, "input file is not ordinary, nonempty and bounded")
    identity = fingerprint(before)
    digest = hashlib.sha256()
    data = bytearray() if collect else None
    remaining = before.st_size
    with path.open("rb") as stream:
        require(fingerprint(os.fstat(stream.fileno())) == identity, "input changed while opening")
        while remaining:
            block = stream.read(min(CHUNK, remaining))
            require(bool(block), "input changed while reading")
            remaining -= len(block)
            digest.update(block)
            if data is not None:
                data.extend(block)
        require(not stream.read(1) and fingerprint(os.fstat(stream.fileno())) == identity, "input changed while reading")
    after = path.lstat()
    require(ordinary(after) and fingerprint(after) == identity, "input changed while reading")
    actual = digest.hexdigest()
    require(actual == expected, "input SHA-256 does not match supplied evidence")
    return {"fileName": path.name, "sizeBytes": before.st_size, "sha256": actual}, identity, data


def coordinate(raw):
    ident, separator, version = raw.partition("/")
    require(bool(separator) and PACKAGE.fullmatch(ident) and VERSION.fullmatch(version),
            "selected target has invalid library coordinates")
    return ident, version


def declarations(manifest, expected_target):
    require(isinstance(manifest, dict), "dependency manifest must be a JSON object")
    target = manifest.get("runtimeTarget")
    require(isinstance(target, dict) and target.get("name") == expected_target,
            "manifest runtime target does not match supplied evidence")
    targets, libraries = manifest.get("targets"), manifest.get("libraries")
    require(isinstance(targets, dict) and 0 < len(targets) <= MAX_TARGETS and
            isinstance(libraries, dict) and 0 < len(libraries) <= MAX_LIBRARIES,
            "dependency manifest tables are missing or exceed limits")
    rows = targets.get(expected_target)
    require(isinstance(rows, dict) and 0 < len(rows) <= MAX_LIBRARIES,
            "exact runtime target is absent, empty or exceeds limits")

    hosts = []
    packages = {}
    kinds = {}
    assets_seen = 0
    for raw, row in rows.items():
        ident, version = coordinate(raw)
        meta = libraries.get(raw)
        require(isinstance(row, dict) and isinstance(meta, dict) and
                isinstance(meta.get("type"), str) and meta["type"] in KINDS,
                "selected library declaration is incomplete or unsupported")
        key = ident.lower(), version.lower()
        kind = meta["type"]
        require(kinds.get(key, kind) == kind, "selected target has ambiguous library kinds")
        kinds[key] = kind
        if ident.lower() == HOST.lower():
            require(kind == "project" and isinstance(row.get("runtime"), dict) and
                    isinstance(row["runtime"].get(DLL), dict),
                    "selected target lacks the exact PaRuX.Server host runtime declaration")
            hosts.append(raw)
        if kind != "package":
            continue
        previous_version, category_set = packages.setdefault(key[0], (key[1], set()))
        require(previous_version == key[1], "selected target has ambiguous versions of one NuGet package")
        for group in (*ASSETS, "runtimeTargets"):
            group_rows = row.get(group, {})
            require(isinstance(group_rows, dict), "package asset declarations must be objects")
            assets_seen += len(group_rows)
            require(assets_seen <= MAX_ASSET_DECLARATIONS, "asset declaration count exceeds limit")
            if group in ASSETS:
                if group_rows:
                    category_set.add(ASSETS[group])
                require(all(isinstance(asset, dict) for asset in group_rows.values()), "invalid package asset declaration")
            else:
                for asset in group_rows.values():
                    require(isinstance(asset, dict) and isinstance(asset.get("assetType"), str)
                            and asset["assetType"] in ASSETS and isinstance(asset.get("rid"), str)
                            and 0 < len(asset["rid"]) <= 64, "invalid RID asset declaration")
                    category_set.add("rid:" + asset["assetType"])
    require(len(hosts) == 1, "selected target has no unique PaRuX.Server host declaration")
    require(bool(packages), "selected target declares no NuGet packages")
    return [{"packageId": ident, "version": version, "declaredAssets": sorted(categories)}
            for ident, (version, categories) in sorted(packages.items())]


def inventory(directory, source_commit, expected_target, deps_sha256, host_sha256):
    require(isinstance(source_commit, str) and SOURCE.fullmatch(source_commit), "expected a full lower-case source SHA")
    require(isinstance(expected_target, str) and TARGET.fullmatch(expected_target), "expected a supported exact .NET runtime target")
    require(all(isinstance(value, str) and SHA256.fullmatch(value) for value in (deps_sha256, host_sha256)),
            "expected both lower-case SHA-256 values")
    deps, deps_id, data = measure(directory / DEPS, DEPS_CAP, deps_sha256, collect=True)
    host, host_id, _ = measure(directory / DLL, DLL_CAP, host_sha256)
    require(deps_id[:2] != host_id[:2], "dependency manifest and host must be distinct files")
    manifest = json.loads(data.decode("utf-8-sig"), object_pairs_hook=reject_duplicate_properties)
    packages = declarations(manifest, expected_target)
    for record, identity in ((deps, deps_id), (host, host_id)):
        current = (directory / record["fileName"]).lstat()
        require(ordinary(current) and fingerprint(current) == identity, "input pair changed during inspection")
    return {
        "schemaVersion": 1,
        "status": "INVENTORIED",
        "scope": "Selected .NET runtime target NuGet declarations only; not an SBOM or a package inventory.",
        "declaredSourceCommit": source_commit,
        "runtimeTarget": expected_target,
        "hostDll": host,
        "dependencyManifest": deps,
        "binding": "MATCHED SUPPLIED FILE DIGESTS",
        "producerAndSourceProvenance": "NOT VERIFIED",
        "packagePayloadRetention": "NOT VERIFIED",
        "licenseAndVulnerabilityAssessment": "NOT VERIFIED",
        "windowsRuntimeCompleteness": "NOT VERIFIED",
        "nativeAcceptance": "NOT RUN",
        "nugetDeclarationCount": len(packages),
        "nugetDeclarations": packages,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output-directory", type=Path, required=True)
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--runtime-target", required=True)
    parser.add_argument("--deps-sha256", required=True)
    parser.add_argument("--host-sha256", required=True)
    args = parser.parse_args()
    try:
        report = inventory(args.output_directory, args.source_commit, args.runtime_target, args.deps_sha256, args.host_sha256)
    except (ValueError, OSError, RuntimeError) as error:
        reason = str(error) if isinstance(error, InvalidEvidence) else "missing, malformed or unreadable .NET declaration evidence"
        print(json.dumps({"status": "BLOCKED", "reason": reason}))
        return 2
    print(json.dumps(report, indent=2, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
