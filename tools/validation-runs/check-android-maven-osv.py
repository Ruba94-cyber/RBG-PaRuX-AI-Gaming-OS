#!/usr/bin/env python3
"""Prepare a public Maven-only OSV batch query or validate the same batch's response."""
import argparse
import hashlib
import json
from pathlib import Path
import re
from urllib.parse import quote


MAX_BYTES = 8 * 1024 * 1024
MAX_BATCH = 1000
COORDINATE = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.+\-]{0,255}")
ADVISORY = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.:\-]{0,127}")


def read(path):
    with path.open("rb") as stream:
        raw = stream.read(MAX_BYTES + 1)
    if len(raw) > MAX_BYTES:
        raise ValueError("evidence exceeds the 8 MiB input limit")
    return raw


def query(bom):
    if (not isinstance(bom, dict) or bom.get("bomFormat") != "CycloneDX"
            or bom.get("specVersion") != "1.5"):
        raise ValueError("expected the scoped CycloneDX 1.5 BOM")
    metadata = bom.get("metadata")
    app = metadata.get("component") if isinstance(metadata, dict) else None
    if not isinstance(app, dict) or app.get("name") != "com.parux.android":
        raise ValueError("expected the PaRuX Android scope")
    components = bom.get("components")
    if not isinstance(components, list) or not 1 <= len(components) <= MAX_BATCH:
        raise ValueError("expected 1 to 1000 resolved Maven coordinates")
    seen = set()
    for component in components:
        if not isinstance(component, dict):
            raise ValueError("invalid BOM component")
        parts = tuple(component.get(field) for field in ("group", "name", "version"))
        if not all(isinstance(part, str) and COORDINATE.fullmatch(part) for part in parts):
            raise ValueError("BOM contains a non-public-format Maven coordinate")
        g, n, v = (quote(part, safe="") for part in parts)
        if component.get("purl") != f"pkg:maven/{g}/{n}@{v}" or parts in seen:
            raise ValueError("BOM contains a mismatched or duplicate Maven component")
        seen.add(parts)
    return {"queries": [{"package": {"ecosystem": "Maven", "name": f"{g}:{n}"}, "version": v}
                        for g, n, v in sorted(seen)]}


def report(bom_raw, request_raw, response_raw):
    request = query(json.loads(bom_raw))
    if json.loads(request_raw) != request:
        raise ValueError("submitted query does not match this BOM's ordered coordinates")
    response = json.loads(response_raw)
    rows = response.get("results") if isinstance(response, dict) and set(response) == {"results"} else None
    if not isinstance(rows, list) or len(rows) != len(request["queries"]):
        raise ValueError("incomplete OSV response; expected one result per query")
    matches = []
    for entry, row in zip(request["queries"], rows):
        if not isinstance(row, dict) or set(row) - {"vulns", "next_page_token"}:
            raise ValueError("invalid OSV batch result")
        token = row.get("next_page_token", "")
        if not isinstance(token, str) or token:
            raise ValueError("OSV response contains uncollected results")
        vulns = row.get("vulns", [])
        if not isinstance(vulns, list):
            raise ValueError("invalid OSV advisory list")
        ids = set()
        for vuln in vulns:
            ident = vuln.get("id") if isinstance(vuln, dict) else None
            if not isinstance(ident, str) or not ADVISORY.fullmatch(ident):
                raise ValueError("invalid OSV advisory identifier")
            ids.add(ident)
        if ids:
            matches.append({"coordinate": entry["package"]["name"], "version": entry["version"],
                            "advisories": sorted(ids)})
    return {
        "status": "MATCHES_FOUND" if matches else "NO_MATCHES_IN_SCOPED_RESPONSE",
        "scope": "resolved Android Maven runtime coordinates; not reachability or a release security verdict",
        "components": len(rows),
        "bomSha256": hashlib.sha256(bom_raw).hexdigest(),
        "requestSha256": hashlib.sha256(request_raw).hexdigest(),
        "responseSha256": hashlib.sha256(response_raw).hexdigest(),
        "matches": matches,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bom", type=Path)
    parser.add_argument("--submitted-query", type=Path)
    parser.add_argument("--response", type=Path)
    args = parser.parse_args()
    if bool(args.response) != bool(args.submitted_query):
        parser.error("use both --submitted-query and --response, or neither")
    try:
        bom = read(args.bom)
        result = (report(bom, read(args.submitted_query), read(args.response))
                  if args.response else query(json.loads(bom)))
    except (OSError, ValueError, RecursionError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2))
    return int(result.get("status") == "MATCHES_FOUND")


if __name__ == "__main__":
    raise SystemExit(main())
