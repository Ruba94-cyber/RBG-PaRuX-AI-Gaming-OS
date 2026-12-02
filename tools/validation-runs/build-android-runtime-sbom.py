#!/usr/bin/env python3
"""Build a scoped CycloneDX 1.5 BOM from Android runtime Gradle artifacts and APK evidence."""
import argparse
import json
from pathlib import Path
import re
from urllib.parse import quote


GIT_SHA = re.compile(r"[0-9a-f]{40}")
SHA256 = re.compile(r"[0-9a-f]{64}")
SCHEMA = "http://cyclonedx.org/schema/bom-1.5.schema.json"  # Canonical 1.5 schema identifier.
FIELDS = ("group", "name", "version")
MAX_COMPONENTS = 4096


def coordinates(value):
    if not isinstance(value, dict):
        raise ValueError("graph contains invalid module coordinates")
    parts = tuple(value.get(key) for key in FIELDS)
    if not all(isinstance(part, str) and 0 < len(part) <= 256
               and not any(ch.isspace() or ord(ch) < 32 for ch in part) for part in parts):
        raise ValueError("graph contains invalid module coordinates")
    return parts


def purl(module):
    group, name, version = (quote(value, safe="") for value in module)
    return f"pkg:maven/{group}/{name}@{version}"


def dependency_ids(items):
    if not isinstance(items, list) or len(items) > MAX_COMPONENTS:
        raise ValueError("graph contains an invalid dependency list")
    return set(map(coordinates, items))


def build(graph, artifact):
    if not isinstance(artifact, dict) or not isinstance(graph, dict):
        raise ValueError("APK evidence and graph must be objects")
    source, digest = artifact.get("sourceCommit"), artifact.get("sha256")
    if (artifact.get("signature") != "unsigned" or artifact.get("package") != "com.parux.android"
            or not isinstance(source, str) or not GIT_SHA.fullmatch(source)
            or not isinstance(digest, str) or not SHA256.fullmatch(digest)):
        raise ValueError("expected the exact unsigned PaRuX Android APK evidence")
    version = artifact.get("versionName")
    if not isinstance(version, str) or not re.fullmatch(r"[0-9][0-9A-Za-z.+_-]{0,79}", version):
        raise ValueError("APK version is missing or invalid")
    if graph.get("scope") != "releaseRuntimeClasspath" or graph.get("sourceCommit") != source:
        raise ValueError("APK and release runtime graph must come from the same declared source")
    components = graph.get("components")
    if not isinstance(components, list) or not 1 <= len(components) <= MAX_COMPONENTS:
        raise ValueError("release runtime graph is empty or exceeds the supported bounds")
    nodes = {}
    for component in components:
        if not isinstance(component, dict):
            raise ValueError("invalid graph component")
        module = coordinates(component.get("id"))
        if module in nodes:
            raise ValueError("graph contains a duplicate module")
        nodes[module] = dependency_ids(component.get("dependencies"))
    roots = dependency_ids(graph.get("roots"))
    if not roots or not roots.issubset(nodes) or any(not edges.issubset(nodes) for edges in nodes.values()):
        raise ValueError("release runtime graph contains missing roots or unresolved relations")
    root = f"parux-android-{source}"
    packages = [
        {"type": "library", "group": group, "name": name, "version": ver, "scope": "required",
         "bom-ref": purl((group, name, ver)), "purl": purl((group, name, ver))}
        for group, name, ver in sorted(nodes)
    ]
    dependencies = [{"ref": root, "dependsOn": sorted(map(purl, roots))}]
    dependencies.extend({"ref": purl(module), "dependsOn": sorted(map(purl, nodes[module]))}
                        for module in sorted(nodes))
    return {
        "$schema": SCHEMA,
        "bomFormat": "CycloneDX",
        "specVersion": "1.5",
        "version": 1,
        "metadata": {
            "component": {"bom-ref": root, "type": "application", "name": "com.parux.android", "version": version,
                          "hashes": [{"alg": "SHA-256", "content": digest}]},
            "properties": [
                {"name": "parux:sourceCommit", "value": source},
                {"name": "parux:scope", "value": "Gradle releaseRuntimeClasspath Maven artifacts; not DEX retention, licenses, or whole-product SBOM"},
                {"name": "parux:signature", "value": "unsigned technical APK"},
            ],
        },
        "components": packages,
        "dependencies": dependencies,
    }


def read(path):
    with path.open("rb") as stream:
        data = stream.read(8 * 1024 * 1024 + 1)
    if len(data) > 8 * 1024 * 1024:
        raise ValueError("SBOM input exceeds the 8 MiB evidence limit")
    return json.loads(data)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime-graph", type=Path, required=True)
    parser.add_argument("--apk-evidence", type=Path, required=True)
    args = parser.parse_args()
    try:
        result = build(read(args.runtime_graph), read(args.apk_evidence))
    except (OSError, ValueError, RecursionError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
