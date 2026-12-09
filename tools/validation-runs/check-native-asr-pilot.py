#!/usr/bin/env python3
"""Check explicitly supplied files for the fixed Windows x64 CPU ASR trial; never install or run them."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import stat
import struct
import sys
import zipfile

# Immutable trial inputs, not discovery defaults. To compare a different runtime or
# quantization, freeze a new cohort rather than silently updating these inputs.
RUNTIME_TAG = "v0.3.1"
RUNTIME_STEM = "nemo-speech-0.3.1-windows-x86_64-cpu"
RUNTIME_PIN = (8_704_456, "18b422adc6866fcc0778c6505a5ea0bd5d4e10e4916cde6b8687b63ac25ae3c8")
MODEL_FILE = "parakeet-tdt-0.6b-v3.q8_0.gguf"
MODEL_REVISION = "541d1f99c6b0c3cd0b11a95167540bb8edefd82b"
MODEL_PIN = (713_975_456, "e3880d0aaaaf2c308ea2c35016b2b895c423eb3fda924c1b463d1c19b7f4d32e")


def verify_bytes(stream, pin, capture_size):
    size, expected = pin
    file_info = os.fstat(stream.fileno())
    if not stat.S_ISREG(file_info.st_mode) or file_info.st_size != size:
        raise ValueError("unexpected file type or length")
    digest = hashlib.sha256()
    capture = bytearray()
    remaining = size
    while remaining:
        block = stream.read(min(remaining, 1024 * 1024))
        if not block:
            raise ValueError("unexpected end of file")
        capture.extend(block[:max(0, capture_size - len(capture))])
        digest.update(block)
        remaining -= len(block)
    if stream.read(1) or digest.hexdigest() != expected:
        raise ValueError("unexpected publisher digest")
    return capture


def verify_runtime(stream):
    snapshot = verify_bytes(stream, RUNTIME_PIN, RUNTIME_PIN[0])
    # Inspect only archive directory metadata and a bounded header from the
    # manifest-pinned executable. No archive member is placed on the filesystem.
    with zipfile.ZipFile(io.BytesIO(snapshot)) as archive:
        root = RUNTIME_STEM + "/"
        names = archive.namelist()
        if len(names) != 82 or len(set(names)) != len(names) or any(not name.startswith(root) for name in names):
            raise ValueError("unexpected runtime archive layout")
        for required in ("share/licenses/nemo-speech/LICENSE", "share/licenses/nemo-speech/NOTICE"):
            if archive.getinfo(root + required).file_size <= 0:
                raise ValueError("runtime attribution missing")
        with archive.open(root + "bin/nemo-speech.exe") as exe:
            header = exe.read(4096)
        if len(header) < 64 or header[:2] != b"MZ":
            raise ValueError("runtime is not a PE executable")
        offset = struct.unpack_from("<I", header, 60)[0]
        if not 64 <= offset <= len(header) - 6 or header[offset:offset + 6] != b"PE\0\0\x64\x86":
            raise ValueError("runtime is not an x64 PE executable")
    return {"version": RUNTIME_TAG, "asset": RUNTIME_STEM + ".zip", "backend": "cpu",
            "publisherSha256": RUNTIME_PIN[1], "status": "PASS"}


def verify_model(stream):
    if verify_bytes(stream, MODEL_PIN, 8) != b"GGUF\x03\0\0\0":
        raise ValueError("unexpected GGUF header")
    return {"asset": MODEL_FILE, "revision": MODEL_REVISION, "publisherSha256": MODEL_PIN[1], "status": "PASS"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", required=True, type=Path)
    parser.add_argument("--model", type=Path, help="if absent, only the runtime archive is checked")
    args = parser.parse_args()
    try:
        # Inspect the hashed archive bytes; do not emit a path a later process could trust.
        with args.archive.open("rb") as stream:
            runtime = verify_runtime(stream)
    except (OSError, EOFError, KeyError, ValueError, zipfile.BadZipFile):
        print("Native ASR trial runtime archive refused.", file=sys.stderr)
        return 2
    model = {"status": "NOT RUN"}
    if args.model is not None:
        try:
            with args.model.open("rb") as stream:
                model = verify_model(stream)
        except (OSError, ValueError):
            print("Native ASR trial model refused.", file=sys.stderr)
            return 2
    print(json.dumps({"runtimeInput": runtime, "modelInput": model, "nativeValidation": "NOT RUN"}, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
