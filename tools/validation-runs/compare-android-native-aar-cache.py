#!/usr/bin/env python3
"""Compare receipt-bound APK .so bytes against cached AAR JNI entries from one resolved Gradle graph."""
import argparse
from collections import Counter, defaultdict
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import runpy
import stat
import struct
import zipfile
import zlib


# Use the same APK identity checks and bounded ZIP preflight as the inventory, without
# trusting or rewriting a separate list of claimed APK member hashes.
APK_INVENTORY = runpy.run_path(str(Path(__file__).with_name("inventory-android-native-libraries.py")))
InventoryError = APK_INVENTORY["InventoryError"]
need = APK_INVENTORY["need"]
identity = APK_INVENTORY["identity"]
ordinary_file = APK_INVENTORY["ordinary_file"]
exact_digest = APK_INVENTORY["exact_digest"]
preflight_zip = APK_INVENTORY["preflight_zip"]
no_duplicate_keys = APK_INVENTORY["no_duplicate_keys"]
GRAPH_CAP = 8 * 1024 * 1024
COMPONENT_CAP = 4096
AAR_COUNT_CAP = 512
AAR_BYTES_CAP = 256 * 1024 * 1024
CACHE_TOTAL_BYTES_CAP = 1024 * 1024 * 1024
JNI_COUNT_CAP = 4096
JNI_TOTAL_BYTES_CAP = 256 * 1024 * 1024
JNI_MEMBER_CAP = 64 * 1024 * 1024
CACHE_CHILDREN_CAP = 64
RESULT_LINK_CAP = 8192
ATOM = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.+-]{0,127}\Z")
BUCKET = re.compile(r"[a-f0-9]{1,40}\Z")
AAR_NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.+-]{0,240}\.aar\Z")
JNI = re.compile(r"jni/([a-z0-9][a-z0-9_-]{0,31})/([A-Za-z0-9_][A-Za-z0-9_.+-]{0,250}\.so)\Z")
UNIQUE = "MATCHED ONE CACHED ENTRY"
AMBIGUOUS = "AMBIGUOUS"
UNMATCHED = "NO IDENTICAL CACHED MATCH"


def read_graph(path, source_commit):
    before = ordinary_file(path, GRAPH_CAP)
    stamp = identity(before)
    with path.open("rb") as stream:
        need(identity(os.fstat(stream.fileno())) == stamp, "runtime graph was replaced before reading")
        data = stream.read(GRAPH_CAP + 1)
        need(len(data) == before.st_size and identity(os.fstat(stream.fileno())) == stamp, "runtime graph changed")
    need(identity(ordinary_file(path, GRAPH_CAP)) == stamp, "runtime graph changed")
    graph = json.loads(data.decode("utf-8-sig"), object_pairs_hook=no_duplicate_keys)
    need(isinstance(graph, dict) and graph.get("scope") == "releaseRuntimeClasspath"
         and graph.get("sourceCommit") == source_commit, "expected an exact-source releaseRuntimeClasspath graph")

    def group_id(node):
        need(isinstance(node, dict) and node.keys() == {"group", "name", "version"}, "invalid Maven component coordinates")
        coordinates = tuple(node[key] for key in ("group", "name", "version"))
        need(all(isinstance(part, str) and ATOM.fullmatch(part) for part in coordinates),
             "invalid Maven component coordinates")
        return coordinates

    components, roots = graph.get("components"), graph.get("roots")
    need(isinstance(components, list) and 0 < len(components) <= COMPONENT_CAP and isinstance(roots, list)
         and 0 < len(roots) <= COMPONENT_CAP, "runtime graph component or root count is unsupported")
    resolved = {}
    for component in components:
        need(isinstance(component, dict) and isinstance(component.get("dependencies"), list)
             and len(component["dependencies"]) <= COMPONENT_CAP, "malformed graph component")
        coordinates = group_id(component.get("id"))
        need(coordinates not in resolved, "duplicate resolved graph component")
        resolved[coordinates] = {group_id(dep) for dep in component["dependencies"]}
    need(all(group_id(root) in resolved for root in roots) and all(edges <= resolved.keys() for edges in resolved.values()),
         "runtime graph contains unresolved components")
    return sorted(resolved), hashlib.sha256(data).hexdigest()


def ordinary_dir(path):
    metadata = path.lstat()
    need(stat.S_ISDIR(metadata.st_mode) and not (getattr(metadata, "st_file_attributes", 0) & 0x400),
         "expected a nonlinked Gradle cache directory")
    return path


def list_children(path):
    # Obtain only bounded direct children; no recursive glob or search of unrelated modules.
    with os.scandir(path) as entries:
        result = []
        for entry in entries:
            need(len(result) < CACHE_CHILDREN_CAP, "Gradle cache directory has too many children")
            result.append(entry.name)
    return sorted(result)


def cached_aars(cache, coordinates):
    current = cache
    for part in coordinates:
        current /= part
        try:
            ordinary_dir(current)
        except FileNotFoundError:
            return
    for child in list_children(current):
        if not BUCKET.fullmatch(child):
            continue
        bucket = ordinary_dir(current / child)
        for filename in list_children(bucket):
            if not filename.casefold().endswith(".aar"):
                continue
            # Gradle module metadata can supply a different artifact name, e.g. ui-release.aar
            # under androidx.compose.ui:ui-android:1.7.2. The cache directory identifies the
            # candidate coordinate; the filename is never used to infer one.
            need(AAR_NAME.fullmatch(filename), "noncanonical cached AAR filename")
            yield bucket / filename, child


def candidate_entries(path, apk_buckets, limits):
    before = ordinary_file(path, AAR_BYTES_CAP)
    stamp = identity(before)
    limits["archives"] += 1
    limits["archiveBytes"] += before.st_size
    need(limits["archives"] <= AAR_COUNT_CAP and limits["archiveBytes"] <= CACHE_TOTAL_BYTES_CAP,
         "cached AAR scope exceeds archive count or size budget")
    with path.open("rb") as source:
        need(identity(os.fstat(source.fileno())) == stamp, "cached AAR was replaced before reading")
        digest = exact_digest(source, before.st_size)
        count, offset = preflight_zip(source, before.st_size)
        hits = []
        with zipfile.ZipFile(source) as archive:
            infos = archive.infolist()
            need(len(infos) == count and archive.start_dir == offset, "inconsistent AAR central directory")
            names = set()
            for info in infos:
                name = info.filename
                need(info.orig_filename == name and name not in names, "duplicate or ambiguous AAR member")
                names.add(name)
                parts = PurePosixPath(name.replace("\\", "/")).parts
                if not parts or parts[0].casefold() != "jni" or not name.casefold().endswith(".so"):
                    continue
                mode = (info.external_attr >> 16) & 0xFFFF
                need(JNI.fullmatch(name) and stat.S_IFMT(mode) in (0, stat.S_IFREG) and not (info.flag_bits & 1)
                     and info.compress_type in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)
                     and 0 < info.file_size <= JNI_MEMBER_CAP and 0 < info.compress_size <= AAR_BYTES_CAP,
                     "unsupported or noncanonical AAR JNI library")
                limits["jniEntries"] += 1
                limits["jniBytes"] += info.file_size
                need(limits["jniEntries"] <= JNI_COUNT_CAP and limits["jniBytes"] <= JNI_TOTAL_BYTES_CAP,
                     "cached JNI scope exceeds native entry count or expanded size budget")
                with archive.open(info) as stream:
                    payload = exact_digest(stream, info.file_size)
                key = (info.file_size, payload)
                if key in apk_buckets:
                    hits.append((key, name))
        need(identity(os.fstat(source.fileno())) == stamp, "cached AAR changed during reading")
    need(identity(ordinary_file(path, AAR_BYTES_CAP)) == stamp, "cached AAR changed during reading")
    return digest, before.st_size, hits


def compare(apk, receipt_path, source_commit, graph_path, cache_dir):
    inspected = APK_INVENTORY["inventory"](apk, source_commit, receipt_path)
    modules, graph_sha = read_graph(graph_path, source_commit)
    cache = ordinary_dir(cache_dir).resolve(strict=True)
    apk_buckets = Counter((row["sizeBytes"], row["sha256"]) for row in inspected["nativeLibraries"])
    matches = defaultdict(list)
    counted_modules = 0
    limits = Counter(archives=0, archiveBytes=0, jniEntries=0, jniBytes=0)
    inspected_artifacts = hashlib.sha256()
    for module in modules:
        seen = False
        for path, bucket in cached_aars(cache, module):
            seen = True
            digest, size, hits = candidate_entries(path, apk_buckets, limits)
            coordinate = ":".join(module)
            artifact = {"component": coordinate, "aar": path.name, "cacheBucket": bucket,
                        "aarSha256": digest, "aarBytes": size}
            inspected_artifacts.update((json.dumps(artifact, sort_keys=True) + "\n").encode("ascii"))
            for key, name in sorted(hits):
                matches[key].append({**artifact, "entry": name})
        counted_modules += int(seen)

    need(sum(apk_buckets[key] * len(hits) for key, hits in matches.items()) <= RESULT_LINK_CAP,
         "ambiguous match projection exceeds report budget")
    rows = []
    for apk_entry in inspected["nativeLibraries"]:
        key = (apk_entry["sizeBytes"], apk_entry["sha256"])
        candidates = matches[key]
        # Equal bytes at distinct cache locations or member paths are not interchangeable
        # provenance records. Even two APK members with the same bytes make attribution ambiguous.
        status = (UNMATCHED if not candidates else AMBIGUOUS if len(candidates) != 1 or apk_buckets[key] != 1 else UNIQUE)
        rows.append({**apk_entry, "status": status, "apkEntriesWithSameBytes": apk_buckets[key],
                     "candidates": candidates})
    return {"schemaVersion": 1, "status": "COMPARED",
            "scope": "byte-identical matches in cached standard AAR jni/<ABI>/*.so entries for the provided resolved graph; not AGP merge provenance",
            "sourceCommit": source_commit, "apk": inspected["apk"], "apkSha256": inspected["sha256"],
            "apkBytes": inspected["sizeBytes"], "receiptSha256": inspected["receipt"]["sha256"],
            "runtimeGraphSha256": graph_sha, "scannedArtifactSetSha256": inspected_artifacts.hexdigest(),
            "scopeCounts": {"resolvedComponents": len(modules), "componentsWithCachedAar": counted_modules,
                            "componentsWithoutCachedAar": len(modules) - counted_modules, **limits},
            "matchCounts": dict(sorted(Counter(row["status"] for row in rows).items())), "libraries": rows,
            "licenseCompliance": "NOT VERIFIED", "nativeCompatibility": "NOT RUN"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("--apk-evidence", type=Path, required=True)
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--runtime-graph", type=Path, required=True)
    parser.add_argument("--gradle-module-cache", type=Path, required=True)
    args = parser.parse_args()
    try:
        report = compare(args.apk, args.apk_evidence, args.source_commit, args.runtime_graph, args.gradle_module_cache)
    except (OSError, ValueError, RuntimeError, EOFError, struct.error, zipfile.BadZipFile, zlib.error) as error:
        reason = str(error) if isinstance(error, InventoryError) else "missing, malformed, or unreadable package evidence"
        print(json.dumps({"status": "BLOCKED", "reason": reason}, sort_keys=True))
        return 2
    print(json.dumps(report, indent=2, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
