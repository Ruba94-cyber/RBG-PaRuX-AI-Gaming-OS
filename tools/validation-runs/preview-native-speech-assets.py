#!/usr/bin/env python3
"""Preview current official Windows ASR artifacts. Fetches metadata only with --live."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import sys
import urllib.request

RUNTIME_REPOSITORY = "NVIDIA/NeMo-Speech.cpp"
RUNTIME_API = f"https://api.github.com/repos/{RUNTIME_REPOSITORY}"
RELEASE_API = f"{RUNTIME_API}/releases/latest"
RELEASE_SITE = "https://github.com/NVIDIA/NeMo-Speech.cpp/releases"
MODEL_ID = "nvidia/parakeet-tdt-0.6b-v3"
MODEL_API = f"https://huggingface.co/api/models/{MODEL_ID}"
MODEL_SITE = f"https://huggingface.co/{MODEL_ID}"
MODEL_FILE = "parakeet-tdt-0.6b-v3.q8_0.gguf"
MAX_JSON = 1024 * 1024
MAX_ASSET_BYTES = 2 * 1024 * 1024 * 1024
VERSION = re.compile(r"v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\Z")
REVISION = re.compile(r"[0-9a-f]{40}\Z")
SHA256 = re.compile(r"[0-9a-f]{64}\Z")
WINDOWS_ARCHITECTURES = ("x86_64", "aarch64")


def unique_fields(pairs):
    value = {}
    for key, part in pairs:
        if key in value:
            raise ValueError("ambiguous upstream metadata")
        value[key] = part
    return value


def bounded_json(stream):
    raw = stream.read(MAX_JSON + 1)
    if len(raw) > MAX_JSON:
        raise ValueError("metadata exceeds the response limit")
    return json.loads(raw, object_pairs_hook=unique_fields)


class RejectRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, new_url):
        raise ValueError("redirected metadata was rejected")


def get_metadata(opener, url):
    request = urllib.request.Request(url, headers={
        "Accept": "application/json",
        "User-Agent": "PaRuX-ASR-metadata-preview",
    })
    with opener.open(request, timeout=15) as result:
        if result.geturl() != url:
            raise ValueError("metadata source changed")
        return bounded_json(result)


def model_revision(info):
    revision = info.get("sha")
    if info.get("id") != MODEL_ID or not isinstance(revision, str) or not REVISION.fullmatch(revision):
        raise ValueError("unrecognized model publisher or revision")
    if info.get("pipeline_tag") != "automatic-speech-recognition" or info.get("gated", False) is not False:
        raise ValueError("the model is outside the reviewed ASR lane")
    card = info.get("cardData")
    if not isinstance(card, dict) or card.get("license") != "cc-by-4.0":
        raise ValueError("the publisher attribution license was not confirmed")
    return revision


def checked_asset(length, digest, maximum=MAX_ASSET_BYTES):
    if (type(length) is not int or not 1 <= length <= maximum
            or not isinstance(digest, str) or not SHA256.fullmatch(digest)):
        raise ValueError("artifact is missing a bounded length or publisher SHA-256")
    return {"sizeBytes": length, "publisherSha256": digest}


def preview(architecture, repository, release, info, tree_url, tree):
    if architecture not in WINDOWS_ARCHITECTURES:
        raise ValueError("architecture is not supported by this preview")
    license_info = repository.get("license")
    if repository.get("full_name") != RUNTIME_REPOSITORY or not isinstance(license_info, dict) or license_info.get("spdx_id") != "Apache-2.0":
        raise ValueError("the reviewed runtime publisher and license were not confirmed")
    revision = model_revision(info)
    if tree_url != f"{MODEL_API}/tree/{revision}?recursive=true":
        raise ValueError("model tree does not belong to the requested revision")
    if not isinstance(tree, list) or not 1 <= len(tree) <= 512 or any(not isinstance(node, dict) for node in tree):
        raise ValueError("invalid bounded model tree")
    rows = [node for node in tree if node.get("path") == MODEL_FILE]
    if len(rows) != 1 or rows[0].get("type") != "file" or not isinstance(rows[0].get("lfs"), dict):
        raise ValueError("the reviewed single-file ASR artifact was not found")
    node = rows[0]
    lfs = node["lfs"]
    if lfs.get("size") != node.get("size"):
        raise ValueError("publisher sizes disagree")
    model = checked_asset(node.get("size"), lfs.get("oid"))
    model.update({"repository": MODEL_ID, "revision": revision, "format": "gguf-q8_0",
                  "license": "cc-by-4.0", "file": MODEL_FILE,
                  "source": f"{MODEL_SITE}/resolve/{revision}/{MODEL_FILE}"})

    ref = release.get("tag_name")
    if (not isinstance(ref, str) or not VERSION.fullmatch(ref)
            or release.get("draft") is not False or release.get("prerelease") is not False
            or release.get("html_url") != f"{RELEASE_SITE}/tag/{ref}"):
        raise ValueError("no stable release from the reviewed runtime publisher")
    assets = release.get("assets")
    if not isinstance(assets, list) or not 1 <= len(assets) <= 512 or any(not isinstance(item, dict) for item in assets):
        raise ValueError("invalid bounded release assets")
    options = []
    for backend in ("cpu", "vulkan", "cuda"):
        name = f"nemo-speech-{ref[1:]}-windows-{architecture}-{backend}.zip"
        candidates = [asset for asset in assets if asset.get("name") == name]
        if not candidates:
            continue
        if len(candidates) != 1:
            raise ValueError("ambiguous runtime asset")
        entry = candidates[0]
        url = f"{RELEASE_SITE}/download/{ref}/{name}"
        if entry.get("browser_download_url") != url or entry.get("state") != "uploaded":
            raise ValueError("unrecognized runtime asset source")
        digest = entry.get("digest")
        artifact = checked_asset(entry.get("size"), digest[7:] if isinstance(digest, str) and digest.startswith("sha256:") else None)
        artifact.update({"file": name, "backend": backend, "source": url})
        options.append(artifact)
    if not options:
        raise ValueError("no verified Windows assets for the requested architecture")

    report = {"architecture": architecture, "runtimeRepository": RUNTIME_REPOSITORY, "runtimeLicense": "Apache-2.0",
              "runtimeTag": ref, "runtimeOptions": options, "model": model,
              "nativeValidation": "NOT RUN", "selectedBackend": None, "downloadsStarted": False}
    scope = json.dumps(report, ensure_ascii=True, sort_keys=True, separators=(",", ":")).encode("ascii")
    report["previewSha256"] = hashlib.sha256(scope).hexdigest()
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--live", action="store_true", help="refresh metadata from NVIDIA and Hugging Face; never fetch assets")
    source.add_argument("--metadata", type=Path, help="read a local metadata capture; no network")
    parser.add_argument("--arch", choices=WINDOWS_ARCHITECTURES, default="x86_64")
    args = parser.parse_args()
    try:
        if args.live:
            opener = urllib.request.build_opener(RejectRedirect)
            repository = get_metadata(opener, RUNTIME_API)
            release = get_metadata(opener, RELEASE_API)
            info = get_metadata(opener, MODEL_API)
            tree_url = f"{MODEL_API}/tree/{model_revision(info)}?recursive=true"
            tree = get_metadata(opener, tree_url)
        else:
            with args.metadata.open("rb") as stream:
                capture = bounded_json(stream)
            repository, release, info, tree_url, tree = (
                capture[k] for k in ("repository", "release", "model", "treeUrl", "tree"))
        if not all(isinstance(item, dict) for item in (repository, release, info)):
            raise ValueError("invalid publisher metadata")
        result = preview(args.arch, repository, release, info, tree_url, tree)
        result["metadataMode"] = "live publisher response" if args.live else "operator-supplied capture"

    except (OSError, ValueError, TypeError, KeyError, AttributeError, RecursionError):
        print("Native ASR preview refused: complete publisher metadata was not verified.", file=sys.stderr)
        return 2
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
