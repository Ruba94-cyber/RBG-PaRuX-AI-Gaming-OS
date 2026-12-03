#!/usr/bin/env python3
"""Read-only preflight for an independently identified and already signed Android APK."""
import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import tempfile
import zipfile


# Use the same bounded ZIP/DEX, badging and timed SDK subprocess helpers as the unsigned gate.
_SPEC = importlib.util.spec_from_file_location(
    "parux_unsigned_apk_inspector", Path(__file__).with_name("inspect-unsigned-android-apk.py"))
_COMMON = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(_COMMON)
SHA256 = re.compile(r"[0-9a-f]{64}")
SIGNER_COUNT = re.compile(r"^Number of signers:.*$", re.MULTILINE)
CERT_DIGEST_LINE = re.compile(r"^Signer #[0-9]+ certificate SHA-256 digest:.*$", re.MULTILINE)
EXPECTED_CERT_LINE = re.compile(r"Signer #1 certificate SHA-256 digest: ([0-9a-fA-F]{64})")
QUALIFIED_ACTIVITY = r"[A-Za-z_$][A-Za-z0-9_$]*(?:\.[A-Za-z_$][A-Za-z0-9_$]*)+"
LAUNCHABLE_ACTIVITY_LINE = re.compile(
    rf"launchable-activity: name='({QUALIFIED_ACTIVITY})'(?:[ \t]+label='[^\r\n]*'[ \t]+icon='[^\r\n]*')?")


def verify_signer(result, expected_signer):
    text = result.stdout
    if (result.returncode != 0 or re.search(r"^(?:DOES NOT VERIFY|ERROR:)", text + "\n" + result.stderr, re.MULTILINE)
            or len(re.findall(r"^Verifies$", text, re.MULTILINE)) != 1):
        raise ValueError("apksigner did not verify the APK")
    if SIGNER_COUNT.findall(text) != ["Number of signers: 1"]:
        raise ValueError("apksigner did not report exactly one unambiguous signer")
    digest_lines = CERT_DIGEST_LINE.findall(text)
    signer = EXPECTED_CERT_LINE.fullmatch(digest_lines[0]) if len(digest_lines) == 1 else None
    if signer is None or signer[1].lower() != expected_signer:
        raise ValueError("apksigner did not report the independently expected signer certificate")
    return signer[1].lower()


def parse_exact_badging(text, expected):
    for prefix in ("package:", "sdkVersion:", "targetSdkVersion:"):
        if len(re.findall("^" + prefix, text, re.MULTILINE)) != 1:
            raise ValueError("aapt returned missing or ambiguous package/SDK metadata")
    actual = _COMMON.parse_badging(text, expected["package"])
    for key in ("versionName", "versionCode", "minSdk", "targetSdk"):
        if actual[key] != expected[key]:
            raise ValueError(f"APK {key} does not match the independently expected value")
    activity = expected.get("launchableActivity")
    if activity is not None:
        candidates = [line for line in text.splitlines() if line.lstrip().startswith("launchable-activity:")]
        if len(candidates) != 1:
            raise ValueError("aapt returned a missing or ambiguous launchable activity report")
        match = LAUNCHABLE_ACTIVITY_LINE.fullmatch(candidates[0])
        if match is None or match[1] != activity:
            raise ValueError("APK launchable activity does not match the independently expected value")
        actual["launchableActivity"] = match[1]
    return actual


def open_regular_apk(apk):
    if not apk.is_file() or apk.is_symlink():
        raise ValueError("expected an ordinary local APK")
    flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0) | getattr(os, "O_BINARY", 0)
    stream = os.fdopen(os.open(apk, flags), "rb")
    if not stat.S_ISREG(os.fstat(stream.fileno()).st_mode):
        stream.close()
        raise ValueError("expected an ordinary local APK")
    return stream


def copy_expected_apk(apk, snapshot, expected_hash):
    with open_regular_apk(apk) as source, snapshot.open("xb") as target:
        size = os.fstat(source.fileno()).st_size
        if not 0 < size <= _COMMON.MAX_APK:
            raise ValueError("APK length must be positive and at most 256 MiB")
        digest = hashlib.sha256()
        remaining = size
        while remaining:
            block = source.read(min(remaining, _COMMON.CHUNK))
            if not block:
                raise ValueError("APK became shorter while creating the private inspection snapshot")
            digest.update(block)
            target.write(block)
            remaining -= len(block)
        if source.read(1):
            raise ValueError("APK became larger while creating the private inspection snapshot")
    if digest.hexdigest() != expected_hash:
        raise ValueError("APK SHA-256 does not match the independently expected artifact")
    return size


def inspect(apk, expected, *, build_tools, java, run=_COMMON.run):
    for field in ("sha256", "signerCertificateSha256"):
        if not SHA256.fullmatch(expected[field]):
            raise ValueError(f"expected {field} must be a lower-case SHA-256 digest")
    if not _COMMON.SOURCE_SHA.fullmatch(expected["sourceCommit"]):
        raise ValueError("expected source commit must be 40 lower-case Git hex characters")
    if not expected["package"] or not expected["versionName"] or expected["versionCode"] < 1:
        raise ValueError("expected package, version name and positive version code are required")
    if not 1 <= expected["minSdk"] <= expected["targetSdk"]:
        raise ValueError("expected Android SDK levels are inconsistent")
    activity = expected.get("launchableActivity")
    if activity is not None and (not isinstance(activity, str) or len(activity) > 256
                                 or re.fullmatch(QUALIFIED_ACTIVITY, activity) is None):
        raise ValueError("expected launchable activity must be a fully qualified Android class name")

    aapt = (build_tools / ("aapt.exe" if os.name == "nt" else "aapt")).resolve()
    signer_jar = (build_tools / "lib" / "apksigner.jar").resolve()
    jdk = java.resolve()
    if not all(path.is_file() for path in (aapt, signer_jar, jdk)):
        raise ValueError("trusted local aapt, apksigner.jar and Java are required")

    # Both tools read the same private snapshot, not an input path that can be replaced
    # between signature verification and manifest inspection. Never write the original APK.
    with tempfile.TemporaryDirectory(prefix="parux-signed-apk-inspection-") as directory:
        snapshot = Path(directory) / "artifact.apk"
        size = copy_expected_apk(apk, snapshot, expected["sha256"])
        state = _COMMON.read_artifact(snapshot, expected["sourceCommit"], unsigned_only=False)
        if state["sha256"] != expected["sha256"] or state["sizeBytes"] != size:
            raise ValueError("inspection snapshot did not match the expected artifact")
        signature = run([str(jdk), "-jar", str(signer_jar), "verify", "--verbose", "--print-certs", str(snapshot)])
        cert = verify_signer(signature, expected["signerCertificateSha256"])
        badging = run([str(aapt), "dump", "badging", str(snapshot)])
        if badging.returncode != 0:
            raise ValueError("the Android SDK could not parse the APK manifest")
        metadata = parse_exact_badging(badging.stdout, expected)
        for file in (snapshot, apk):
            with open_regular_apk(file) as stream:
                if os.fstat(stream.fileno()).st_size != size or _COMMON.sha256_stream(stream, size) != expected["sha256"]:
                    raise ValueError("APK changed during inspection")

    return state | metadata | {
        "apk": apk.name,
        "scope": "signed artifact preflight only",
        "signerCertificateSha256": cert,
        "signature": "apksigner-verified",
        "sourceEvidence": "expected marker present in DEX, not a reconstruction of source",
        "pairedDeviceAcceptance": "NOT RUN",
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("--expected-sha256", required=True, help="Independently recorded SHA-256 of the signed APK")
    parser.add_argument("--expected-signer-sha256", required=True, help="Independently approved public signer certificate digest")
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--package", required=True)
    parser.add_argument("--version-name", required=True)
    parser.add_argument("--version-code", type=int, required=True)
    parser.add_argument("--min-sdk", type=int, required=True)
    parser.add_argument("--target-sdk", type=int, required=True)
    parser.add_argument("--expected-launchable-activity",
                        help="Independently expected fully qualified launcher activity reported by aapt")
    parser.add_argument("--build-tools", type=Path, required=True, help="Trusted local Android SDK build-tools directory")
    parser.add_argument("--java", type=Path, required=True, help="Trusted local Java executable")
    args = parser.parse_args()
    expected = {
        "sha256": args.expected_sha256, "signerCertificateSha256": args.expected_signer_sha256,
        "sourceCommit": args.source_commit, "package": args.package, "versionName": args.version_name,
        "versionCode": args.version_code, "minSdk": args.min_sdk, "targetSdk": args.target_sdk,
    }
    if args.expected_launchable_activity is not None:
        expected["launchableActivity"] = args.expected_launchable_activity
    try:
        report = inspect(args.apk, expected, build_tools=args.build_tools, java=args.java)
    except (OSError, ValueError, RuntimeError, zipfile.BadZipFile, subprocess.SubprocessError) as error:
        parser.error(str(error))
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
