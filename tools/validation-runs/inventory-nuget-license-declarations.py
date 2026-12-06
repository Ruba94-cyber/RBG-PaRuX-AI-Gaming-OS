#!/usr/bin/env python3
"""Read direct license declarations for one scoped PaRuX .NET receipt, offline.

Requires a platform with no-follow directory-descriptor opens (e.g. Linux).
The receipt and results may contain private package identifiers. Keep both local.
This neither opens license files nor verifies package payloads or legal compliance.
"""
import argparse
from collections import Counter
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import xml.etree.ElementTree as ET


SHA = re.compile(r"[0-9a-f]{64}")
COMMIT = re.compile(r"[0-9a-f]{40}")
TARGET = re.compile(r"\.NETCoreApp,Version=v[0-9]{1,3}\.[0-9]{1,3}(?:/[a-z0-9][a-z0-9.-]{0,63})?")
PACKAGE = re.compile(r"[a-z0-9][a-z0-9_.-]{0,127}")
VERSION = re.compile(r"[0-9][a-z0-9.+-]{0,127}")
EXPRESSION = re.compile(r"[A-Za-z0-9() .:+-]{1,512}")
SCHEMA_NS = re.compile(r"\{http://schemas\.microsoft\.com/packaging/[0-9]{4}/[0-9]{2}/nuspec\.xsd\}")
MAX_PACKAGES = 4096
MAX_RECEIPT = 8 * 1024 * 1024
MAX_NUSPEC = 256 * 1024
MAX_METADATA_TOTAL = 64 * 1024 * 1024


class InvalidEvidence(ValueError):
    pass


def require(condition, message):
    if not condition:
        raise InvalidEvidence(message)


def no_duplicate_keys(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "duplicate receipt property")
        result[key] = value
    return result


def fingerprint(info):
    created_ns = getattr(info, "st_birthtime_ns", info.st_ctime_ns) if os.name == "nt" else info.st_ctime_ns
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, created_ns


@contextmanager
def directory(parent, component):
    fd = os.open(component, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=parent)
    try:
        yield fd
    finally:
        os.close(fd)


@contextmanager
def anchored(path):
    # Open every ancestor without following links; never resolve or re-open a checked pathname.
    require(os.open in os.supports_dir_fd and all(hasattr(os, k) for k in
            ("O_DIRECTORY", "O_NOFOLLOW", "O_NONBLOCK")), "no-follow descriptor reads unavailable on this host")
    require(".." not in path.parts, "relative parent path components are unsupported")
    fd = os.open(path.anchor if path.is_absolute() else ".",
                 os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        for part in path.parts[(1 if path.is_absolute() else 0):]:
            child = os.open(part, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=fd)
            os.close(fd)
            fd = child
        yield fd
    finally:
        os.close(fd)


def read_file(parent, name, cap):
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=parent)
    with os.fdopen(fd, "rb") as stream:
        info = os.fstat(stream.fileno())
        require(stat.S_ISREG(info.st_mode) and 0 < info.st_size <= cap,
                "metadata file is not ordinary, nonempty and within limits")
        data = stream.read(info.st_size + 1)
        require(len(data) == info.st_size and fingerprint(os.fstat(stream.fileno())) == fingerprint(info),
                "metadata changed while reading")
    return data


def qualified(text, pattern):
    return isinstance(text, str) and pattern.fullmatch(text) is not None


def receipt(blob, expected_digest):
    require(qualified(expected_digest, SHA) and hashlib.sha256(blob).hexdigest() == expected_digest,
            "declaration receipt digest did not match")
    data = json.loads(blob.decode("utf-8-sig"), object_pairs_hook=no_duplicate_keys)
    require(isinstance(data, dict) and type(data.get("schemaVersion")) is int and data["schemaVersion"] == 1
            and data.get("status") == "INVENTORIED" and data.get("binding") == "MATCHED SUPPLIED FILE DIGESTS"
            and qualified(data.get("declaredSourceCommit"), COMMIT) and qualified(data.get("runtimeTarget"), TARGET),
            "not a supported .NET runtime declaration receipt")
    for field, name in (("hostDll", "PaRuX.Server.dll"), ("dependencyManifest", "PaRuX.Server.deps.json")):
        item = data.get(field)
        require(isinstance(item, dict) and item.get("fileName") == name and qualified(item.get("sha256"), SHA),
                "receipt is missing its scoped input digest")
    rows = data.get("nugetDeclarations")
    require(isinstance(rows, list) and 0 < len(rows) <= MAX_PACKAGES and
            type(data.get("nugetDeclarationCount")) is int and data["nugetDeclarationCount"] == len(rows),
            "declaration count is missing, inconsistent or exceeds limits")
    selected = {}
    for row in rows:
        require(isinstance(row, dict) and qualified(row.get("packageId"), PACKAGE) and
                qualified(row.get("version"), VERSION), "unsupported NuGet coordinate")
        name = row["packageId"]
        require(name not in selected, "ambiguous NuGet coordinate")
        selected[name] = row["version"]
    return data, sorted(selected.items())


def only_element(parent, tag, optional=False):
    elements = parent.findall(tag)
    require(len(elements) == 1 or (optional and not elements), "ambiguous or incomplete NuGet metadata")
    return elements[0] if elements else None


def scalar(element, cap):
    text = (element.text or "").strip()
    require(not len(element) and 0 < len(text) <= cap and text.isprintable(), "unsupported NuGet metadata value")
    return text


def parse_license(blob, ident, version):
    source = blob.decode("utf-8-sig")
    require(not re.search(r"<!\s*(?:DOCTYPE|ENTITY)\b", source, re.IGNORECASE),
            "NuGet metadata must not define entities or a document type")
    root = ET.fromstring(source)
    prefix, separator, local_name = root.tag.rpartition("}")
    namespace = prefix + separator
    require(local_name == "package" and (not namespace or SCHEMA_NS.fullmatch(namespace)),
            "unsupported NuGet metadata document")
    metadata = only_element(root, namespace + "metadata")
    declared_ident = scalar(only_element(metadata, namespace + "id"), 128).lower()
    declared_ver = scalar(only_element(metadata, namespace + "version"), 128).lower()
    require(declared_ident == ident and declared_ver == version, "NuGet metadata coordinates do not match the selection")
    license_node = only_element(metadata, namespace + "license", optional=True)
    if license_node is None:
        # Deliberately ignore legacy URLs rather than reading them or inferring a license.
        return {"status": "no-direct-declaration"}
    value = scalar(license_node, 512)
    kind = license_node.get("type")
    if kind == "expression":
        require(EXPRESSION.fullmatch(value), "unsupported license expression declaration")
        return {"status": "declared-expression", "expression": value}
    require(kind == "file", "unsupported NuGet license declaration type")
    return {"status": "declared-file"}  # Never open or disclose the referenced path.


def inspect(cache_dir, ident, version, remaining):
    try:
        with directory(cache_dir, ident) as package:
            with directory(package, version) as release:
                data = read_file(release, ident + ".nuspec", min(MAX_NUSPEC, remaining))
    except FileNotFoundError:
        return {"status": "not-in-cache"}, 0
    result = parse_license(data, ident, version)
    return {**result, "nuspecSha256": hashlib.sha256(data).hexdigest()}, len(data)


def build(cache_path, receipt_path, receipt_sha):
    with anchored(receipt_path.parent) as fd:
        blob = read_file(fd, receipt_path.name, MAX_RECEIPT)
    source, selected = receipt(blob, receipt_sha)
    reports = []
    remaining = MAX_METADATA_TOTAL
    with anchored(cache_path) as cache_dir:
        for ident, version in selected:
            result, size = inspect(cache_dir, ident, version, remaining)
            reports.append({"packageId": ident, "version": version, **result})
            remaining -= size
    counts = Counter(entry["status"] for entry in reports)
    return {
        "schemaVersion": 1,
        "status": "INVENTORIED",
        "scope": "Direct declarations from exact selected cached NuGet metadata only; no inferred licenses or legal conclusions.",
        "runtimeDeclarationReceiptSha256": receipt_sha,
        "declaredSourceCommit": source["declaredSourceCommit"],
        "runtimeTarget": source["runtimeTarget"],
        "packagePayloadAndLicenseFileContents": "NOT VERIFIED",
        "legalComplianceAndRedistribution": "NOT ASSESSED",
        "counts": dict(sorted(counts.items())),
        "nugetLicenses": reports,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime-declaration-receipt", type=Path, required=True)
    parser.add_argument("--receipt-sha256", required=True)
    parser.add_argument("--nuget-cache", type=Path, required=True)
    args = parser.parse_args()
    try:
        result = build(args.nuget_cache, args.runtime_declaration_receipt, args.receipt_sha256)
    except (OSError, ValueError, ET.ParseError, RecursionError) as error:
        reason = str(error) if isinstance(error, InvalidEvidence) else "missing, malformed or unsafe local NuGet declaration evidence"
        print(json.dumps({"status": "BLOCKED", "reason": reason}, sort_keys=True))
        return 2
    print(json.dumps(result, indent=2, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
