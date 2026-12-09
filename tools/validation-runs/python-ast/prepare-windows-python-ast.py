#!/usr/bin/env python3
"""Stage a Windows x64 AST pilot from the official ZIP; execute nothing."""
import argparse
import hashlib
import json
from pathlib import Path
import stat
import struct
import sys
import zipfile

VERSION = "3.15.1"
PUBLISHER_URI = "https://www.python.org/ftp/python/3.15.1/python-3.15.1-embed-amd64.zip"
PUBLISHER_SHA256 = "352e232f25b5120508f11a6dfc1bd9076d3e70c30977d552a63338838c2ae8fb"
ARCHIVE_BYTES = 13_729_922
WORKER_SHA256 = "895c2e98023d247a6dfb0bc7e6945c9bf33ccbd43d855d2c3df11a38e13bd614"
WINDOWS_FILES = ("python.exe", "python315.dll", "vcruntime140.dll", "python315.zip", "LICENSE.txt")
PATH_CONFIG = b"python315.zip\r\n"
MAX_MEMBER = 20 * 1024 * 1024


def digest(stream):
    result = hashlib.sha256()
    for block in iter(lambda: stream.read(64 * 1024), b""):
        result.update(block)
    return result.hexdigest()


def ordinary_local_path(path, require_file=False):
    path = path.absolute()
    if str(path).startswith(("\\\\", "//")):
        raise ValueError("use a local path")
    for item in reversed((path, *path.parents)):
        if not item.is_symlink() and not item.exists():
            if item == path and not require_file:
                continue
            raise ValueError("an expected local path is missing")
        info = item.lstat()
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError("redirected paths are not permitted")
        if item == path and require_file:
            if not stat.S_ISREG(info.st_mode):
                raise ValueError("expected an ordinary local file")
        elif not stat.S_ISDIR(info.st_mode):
            raise ValueError("expected an ordinary directory")
    return path


def require_amd64_mz(data):
    if len(data) < 70 or data[:2] != b"MZ":
        raise ValueError("missing PE header")
    pe, = struct.unpack_from("<I", data, 60)
    if pe > len(data) - 6 or data[pe:pe + 4] != b"PE\0\0" or struct.unpack_from("<H", data, pe + 4)[0] != 0x8664:
        raise ValueError("expected native AMD64")


def stage(archive, output):
    archive = ordinary_local_path(archive, require_file=True)
    output = ordinary_local_path(output)
    if output.exists():
        raise ValueError("a fresh output directory is required")
    worker_path = ordinary_local_path(Path(__file__).with_name("worker.py"), require_file=True)
    with worker_path.open("rb") as worker_stream:
        worker = worker_stream.read(32_769)
    if len(worker) > 32_768 or hashlib.sha256(worker).hexdigest() != WORKER_SHA256:
        raise ValueError("worker content does not match the reviewed pilot")
    with archive.open("rb") as source:
        source.seek(0, 2)
        if source.tell() != ARCHIVE_BYTES:
            raise ValueError("unexpected archive length")
        source.seek(0)
        if digest(source) != PUBLISHER_SHA256:
            raise ValueError("publisher SHA-256 mismatch")
        source.seek(0)
        with zipfile.ZipFile(source) as bundle:
            entries = bundle.infolist()
            if (len(entries) > 80 or len({e.filename.casefold() for e in entries}) != len(entries)
                    or any("/" in e.filename or "\\" in e.filename or e.is_dir()
                           or stat.S_ISLNK(e.external_attr >> 16) for e in entries)):
                raise ValueError("unexpected Windows archive layout")
            files = {}
            for name in WINDOWS_FILES:
                item = bundle.getinfo(name)
                if not 0 < item.file_size <= MAX_MEMBER:
                    raise ValueError("invalid archive member length")
                files[name] = bundle.read(item)
            # Verify the same archive after all reads before publishing any file.
            source.seek(0)
            if digest(source) != PUBLISHER_SHA256:
                raise ValueError("archive changed during preparation")

    require_amd64_mz(files["python.exe"])
    require_amd64_mz(files["python315.dll"])
    require_amd64_mz(files["vcruntime140.dll"])
    files["python315._pth"] = PATH_CONFIG
    files["worker.py"] = worker
    manifest = {
        "schemaVersion": 1,
        "purpose": "private Windows x64 AST parser compatibility pilot",
        "pythonVersion": VERSION,
        "publisherSha256": PUBLISHER_SHA256,
        "workerSha256": WORKER_SHA256,
        "windowsExecution": "NOT RUN",
        "launchArguments": ["-I", "-S", "-B", "worker.py"],
        "members": {name: {"bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
                    for name, data in sorted(files.items())},
    }
    output.mkdir()
    try:
        for name, data in files.items():
            with (output / name).open("xb") as target:
                target.write(data)
        with (output / "prepared.json").open("x", encoding="utf-8") as target:
            json.dump(manifest, target, indent=2)
            target.write("\n")
    except OSError:
        # Never sweep a caller's output on a partial error; this directory
        # was newly claimed and there is no completed receipt before success.
        raise
    return manifest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    try:
        result = stage(args.archive, args.output)
    except (ValueError, KeyError, OSError, zipfile.BadZipFile):
        print("Python AST pilot was not prepared: verify the official archive and a fresh local output.",
              file=sys.stderr)
        return 2
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
