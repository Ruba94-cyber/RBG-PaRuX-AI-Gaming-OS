#!/usr/bin/env python3
"""Inspect a local PaRuX technical APK without signing, installing or publishing it."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import zipfile


MAX_APK = 256 * 1024 * 1024
MAX_DEX = 64 * 1024 * 1024
CHUNK = 1024 * 1024
SOURCE_SHA = re.compile(r"[0-9a-f]{40}")
SIGNING_BLOCK = b"APK Sig Block 42"
PACKAGE = re.compile(r"^package: name='([^']+)' versionCode='(\d+)' versionName='([^']+)'", re.MULTILINE)


def sha256_stream(stream, size):
    digest = hashlib.sha256()
    remaining = size
    while remaining:
        chunk = stream.read(min(remaining, CHUNK))
        if not chunk:
            raise ValueError("APK became shorter during inspection")
        digest.update(chunk)
        remaining -= len(chunk)
    if stream.read(1):
        raise ValueError("APK became larger during inspection")
    return digest.hexdigest()


def read_artifact(apk, source_commit, *, unsigned_only=True):
    if not SOURCE_SHA.fullmatch(source_commit):
        raise ValueError("expected source commit must be 40 lower-case Git hex characters")
    if not apk.is_file() or apk.is_symlink():
        raise ValueError("expected an ordinary local APK")
    marker = source_commit.encode("ascii")
    observed = False
    with apk.open("rb") as stream:
        size = os.fstat(stream.fileno()).st_size
        if not 0 < size <= MAX_APK:
            raise ValueError("APK length must be positive and at most 256 MiB")
        with zipfile.ZipFile(stream) as archive:
            infos = archive.infolist()
            names = [item.filename for item in infos]
            if len(infos) > 10000 or len(set(names)) != len(names) or "AndroidManifest.xml" not in names:
                raise ValueError("APK entries are missing, duplicated or outside the supported bounds")
            dex = [item for item in infos if re.fullmatch(r"classes\d*\.dex", item.filename)]
            if not 1 <= len(dex) <= 8 or any(not 0 < item.file_size <= MAX_DEX for item in dex):
                raise ValueError("APK contains an unsupported number or size of DEX files")
            # A normal APK v2/v3 signing block sits immediately before the ZIP central directory.
            if unsigned_only and archive.start_dir >= len(SIGNING_BLOCK):
                stream.seek(archive.start_dir - len(SIGNING_BLOCK))
                if stream.read(len(SIGNING_BLOCK)) == SIGNING_BLOCK:
                    raise ValueError("this checker accepts unsigned technical APKs only")
            for item in dex:
                with archive.open(item) as binary:
                    tail = b""
                    while chunk := binary.read(CHUNK):
                        found = tail + chunk
                        observed |= marker in found
                        tail = found[-(len(marker) - 1):]
        if not observed:
            raise ValueError("expected source marker was not found in the compiled DEX")
        stream.seek(0)
        digest = sha256_stream(stream, size)
    return {"apk": apk.name, "sourceCommit": source_commit, "sha256": digest, "sizeBytes": size}


def parse_badging(text, expected_package):
    m = PACKAGE.search(text)
    if not m or m[1] != expected_package:
        raise ValueError("aapt did not report the expected application ID")
    sdk = re.search(r"^sdkVersion:'(\d+)'", text, re.MULTILINE)
    target = re.search(r"^targetSdkVersion:'(\d+)'", text, re.MULTILINE)
    if sdk is None or target is None or not 1 <= int(sdk[1]) <= int(target[1]):
        raise ValueError("Android SDK levels are missing or inconsistent")
    return {
        "package": m[1], "versionCode": int(m[2]), "versionName": m[3],
        "minSdk": int(sdk[1]), "targetSdk": int(target[1]),
    }


def verify_unsigned(return_code, diagnostic):
    if return_code != 1 or "DOES NOT VERIFY" not in diagnostic or "Missing META-INF/MANIFEST.MF" not in diagnostic:
        raise ValueError("apksigner did not report the expected absent signature; APK is signed, invalid or unverified")


def run(arguments):
    return subprocess.run(
        arguments, capture_output=True, text=True, encoding="utf-8", errors="replace",
        shell=False, timeout=45, check=False,
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--build-tools", type=Path, required=True, help="Trusted local Android SDK build-tools directory")
    parser.add_argument("--java", required=True, help="Trusted local JDK executable")
    parser.add_argument("--package", default="com.parux.android")
    args = parser.parse_args()
    try:
        report = read_artifact(args.apk, args.source_commit)
        apk = str(args.apk.resolve())
        aapt = args.build_tools / ("aapt.exe" if os.name == "nt" else "aapt")
        signer = args.build_tools / "lib" / "apksigner.jar"
        badging = run([str(aapt.resolve()), "dump", "badging", apk])
        if badging.returncode != 0:
            raise ValueError("the Android SDK could not parse the APK manifest")
        report.update(parse_badging(badging.stdout, args.package))
        signature = run([args.java, "-jar", str(signer.resolve()), "verify", apk])
        verify_unsigned(signature.returncode, signature.stdout + signature.stderr)
        with args.apk.open("rb") as after:
            if os.fstat(after.fileno()).st_size != report["sizeBytes"] or sha256_stream(after, report["sizeBytes"]) != report["sha256"]:
                raise ValueError("APK changed during inspection; discard this run")
        report.update(scope="unsigned technical APK only", signature="unsigned", pairedDeviceAcceptance="NOT RUN")
    except (OSError, ValueError, RuntimeError, zipfile.BadZipFile, subprocess.SubprocessError) as error:
        parser.error(str(error))
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
