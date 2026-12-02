#!/usr/bin/env python3
"""Collect direct Maven POM license declarations from a local Gradle artifact cache.

This reports metadata, not legal conclusions, inherited declarations, or licenses
of material actually retained in an APK.
"""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re
from urllib.parse import urlsplit
import xml.etree.ElementTree as ET


ATOM = re.compile(r"[0-9A-Za-z][0-9A-Za-z_.+-]{0,255}")
SHA = re.compile(r"[0-9a-f]{64}")
MAX_POM = 1024 * 1024


def pom_declarations(path):
    with path.open("rb") as stream:
        data = stream.read(MAX_POM + 1)
    if len(data) > MAX_POM:
        raise ValueError("POM metadata exceeds the input limit")
    source = data.decode("utf-8-sig")
    if "<!DOCTYPE" in source.upper() or "<!ENTITY" in source.upper():
        raise ValueError("POM declarations must not define external or inline entities")
    root = ET.fromstring(source)
    namespace, separator, name = root.tag.rpartition("}")
    if name != "project":
        raise ValueError("not a Maven project document")
    prefix = f"{namespace}}}" if separator else ""

    claims = set()
    for license_item in root.findall(f"{prefix}licenses/{prefix}license"):
        name = " ".join((license_item.findtext(prefix + "name") or "").split())
        if not 0 < len(name) <= 240:
            continue
        url = (license_item.findtext(prefix + "url") or "").strip()
        try:
            parsed = urlsplit(url)
            if (not url or len(url) > 800 or parsed.scheme not in ("http", "https") or not parsed.hostname
                    or parsed.username or parsed.password or any(ch.isspace() for ch in url)):
                url = ""
        except ValueError:
            url = ""
        claims.add((name, url))
    return hashlib.sha256(data).hexdigest(), tuple(sorted(claims))


def inspect_module(cache, component):
    parts = [component.get(key) for key in ("group", "name", "version")]
    if not all(isinstance(value, str) and ATOM.fullmatch(value) for value in parts):
        raise ValueError("SBOM contains unsupported Maven path coordinates")
    group, name, version = parts
    root = (cache / group / name / version).resolve()
    if not root.is_relative_to(cache):
        raise ValueError("Maven component metadata is outside the supplied cache")
    states = {}
    invalid = False
    count = 0
    for pom in root.glob(f"*/{name}-{version}.pom"):
        count += 1
        if count > 8:
            invalid = True
            break
        try:
            if pom.is_symlink() or not pom.is_file() or not pom.resolve().is_relative_to(cache):
                raise ValueError("metadata is not an ordinary file in the supplied cache")
            digest, declared = pom_declarations(pom)
            states[digest] = declared
        except (ValueError, OSError, ET.ParseError, UnicodeError):
            invalid = True
    claims = set(states.values())
    if invalid:
        status = "unreadable"
    elif len(claims) > 1:
        status = "ambiguous"
    elif not states:
        status = "not-in-cache"
    elif next(iter(claims)):
        status = "declared-direct"
    else:
        status = "no-direct-declaration"
    declared = next(iter(claims)) if status == "declared-direct" else ()
    return {
        "component": component["bom-ref"],
        "status": status,
        "pomSha256": sorted(states),
        "licenses": [{"name": name, **({"url": url} if url else {})} for name, url in declared],
    }


def build(cache, bom):
    if not isinstance(bom, dict) or bom.get("bomFormat") != "CycloneDX":
        raise ValueError("only the scoped Android CycloneDX BOM is supported")
    try:
        root = bom["metadata"]["component"]
        digest = next(item["content"] for item in root["hashes"] if item["alg"] == "SHA-256")
        components = bom["components"]
    except (StopIteration, KeyError, TypeError) as error:
        raise ValueError("SBOM lacks the APK identity or component list") from error
    if (root.get("name") != "com.parux.android" or not isinstance(digest, str) or not SHA.fullmatch(digest)
            or not isinstance(components, list) or not 1 <= len(components) <= 4096):
        raise ValueError("SBOM lacks the APK identity or component list")
    cache = cache.resolve(strict=True)
    if not cache.is_dir():
        raise ValueError("expected a local Gradle module cache directory")
    reports = []
    ids = set()
    for item in components:
        if not isinstance(item, dict):
            raise ValueError("invalid SBOM component")
        identifier = item.get("bom-ref")
        if not isinstance(identifier, str) or not identifier.startswith("pkg:maven/") or identifier in ids:
            raise ValueError("SBOM component is not a unique Maven module")
        ids.add(identifier)
        reports.append(inspect_module(cache, item))
    reports.sort(key=lambda entry: entry["component"])
    counts = Counter(entry["status"] for entry in reports)
    return {
        "scope": "direct declarations from cached Maven POMs only; no inferred license or legal clearance",
        "apkSha256": digest,
        "counts": dict(sorted(counts.items())),
        "components": reports,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime-sbom", type=Path, required=True)
    parser.add_argument("--gradle-module-cache", type=Path, required=True, help="Trusted local Gradle modules-2/files-2.1 directory")
    args = parser.parse_args()
    try:
        with args.runtime_sbom.open("rb") as stream:
            blob = stream.read(8 * 1024 * 1024 + 1)
        if len(blob) > 8 * 1024 * 1024:
            raise ValueError("SBOM input exceeds the evidence limit")
        result = build(args.gradle_module_cache, json.loads(blob))
    except (OSError, ValueError, RecursionError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
