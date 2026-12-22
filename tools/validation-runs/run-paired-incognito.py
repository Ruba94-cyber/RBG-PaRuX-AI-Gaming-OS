#!/usr/bin/env python3
"""Guide authorized synthetic observations; never contact PaRuX or either device."""

import argparse
import ctypes
import getpass
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import sqlite3
import stat
import sys
import uuid
import zipfile


def sibling(filename, name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


# Do not leave helper bytecode in the checkout from the owner-run command.
sys.dont_write_bytecode = True

assessor = sibling("assess-paired-incognito.py", "incognito_assessor")
inspector = sibling("inspect-synthetic-incognito-archive.py", "incognito_archive")
MAX_ARTIFACT_BYTES = 2 * 1024**3
MAX_APPHOST_BYTES = 64 * 1024**2
MAX_ASSEMBLY_BYTES = 256 * 1024**2
MAX_RUNTIME_METADATA_BYTES = 16 * 1024**2
WINDOWS_STACK_MEMBERS = {
    "Sha256": (".exe", MAX_APPHOST_BYTES),
    "AssemblySha256": (".dll", MAX_ASSEMBLY_BYTES),
    "DepsSha256": (".deps.json", MAX_RUNTIME_METADATA_BYTES),
    "RuntimeConfigSha256": (".runtimeconfig.json", MAX_RUNTIME_METADATA_BYTES),
}

PHASE_INSTRUCTIONS = {
    "before": "Use an isolated synthetic workspace and the same authorized pair throughout. Verify ordinary history-sharing in both directions.",
    "immediate": "Send the two private first turns and follow-ups in their own Incognito chats. Follow-ups must use the previous turn. Leave each chat, refresh the other ordinary history, and check its previews, list and search for both originating markers.",
    "afterRestart": "Restart both clients. Re-establish the same authorized pair if needed. Refresh both histories and searches, including each origin, and send fresh ordinary controls in both directions before marking any private absence PASS.",
    "refusedRoute": "Use only a separate authorized synthetic test setup. Observe private-route refusal on each client and independently check there was no ordinary-route submission. If you cannot observe both, record BLOCKED or NOT RUN.",
    "portableBackup": "Optional: use a separately authorized portable export containing only this test workspace. Never supply a real-user archive. The script does not invoke export.",
}

QUESTIONS = {
    "authorizedPair": "Did you verify that this is the same owner-authorized physical Android/Windows pair using the reviewed builds?",
    "syntheticOnly": "Does the isolated workspace contain only synthetic test data?",
    "ordinaryPhoneToWindows": "Did a new ordinary phone turn appear in Windows history/search?",
    "ordinaryWindowsToPhone": "Did a new ordinary Windows turn appear in phone history/search?",
    "phonePrivateSend": "Did the phone send its first private marker in Incognito?",
    "windowsPrivateSend": "Did Windows send its first private marker in Incognito?",
    "phonePrivateFollowUp": "Did the phone's same private chat continue using its previous turn?",
    "windowsPrivateFollowUp": "Did the Windows same private chat continue using its previous turn?",
    "phonePrivateAbsentOnWindows": "Were BOTH phone private markers absent from Windows ordinary history, title/preview and search?",
    "windowsPrivateAbsentOnPhone": "Were BOTH Windows private markers absent from phone ordinary history, title/preview and search?",
    "phonePrivateAbsentOnPhone": "After restart, were BOTH phone private markers absent from the originating phone's history, title/preview and search?",
    "windowsPrivateAbsentOnWindows": "After restart, were BOTH Windows private markers absent from the originating Windows client's history, title/preview and search?",
    "windowsRestarted": "Did you restart the Windows application?",
    "androidRestarted": "Did you restart the app on the physical Android phone?",
    "sameAuthorizedPair": "Did you verify that the same authorized pair is active after both restarts?",
    "phoneRefusedWithoutOrdinaryFallback": "Did the phone refuse a private send while the private route was unavailable, with independently observed no ordinary fallback?",
    "windowsRefusedWithoutOrdinaryFallback": "Did Windows refuse a private send while the private route was unavailable, with independently observed no ordinary fallback?",
}

MARKER_LABELS = {
    "ordinaryPhone": "Ordinary on phone",
    "ordinaryWindows": "Ordinary on Windows",
    "privatePhone": "First private turn on phone",
    "privatePhoneFollowUp": "Private follow-up on phone",
    "privateWindows": "First private turn on Windows",
    "privateWindowsFollowUp": "Private follow-up on Windows",
}

RESTART_FIELDS = ("windowsRestarted", "androidRestarted", "sameAuthorizedPair")
RESTART_CONTROLS = {
    "ordinaryPhoneToWindows": ("restartOrdinaryPhone", "Post-restart ordinary on phone",
                               "Did the new post-restart ordinary phone marker appear in Windows history/search?"),
    "ordinaryWindowsToPhone": ("restartOrdinaryWindows", "Post-restart ordinary on Windows",
                               "Did the new post-restart ordinary Windows marker appear in phone history/search?"),
}

OUTCOME = {"p": "PASS", "f": "FAIL", "b": "BLOCKED", "n": "NOT RUN"}


class InvalidLocalArgument(ValueError):
    pass


class Parser(argparse.ArgumentParser):
    def error(self, _):
        # argparse must not print unknown arguments (which could contain private paths).
        raise InvalidLocalArgument


def ordinary_local_path(value, must_exist=True):
    path = Path(value)
    # Reject UNC, device paths and Windows alternate streams before opening any handle.
    if value.startswith(("\\", "//")) or (os.name == "nt" and ":" in str(path)[2:]):
        raise InvalidLocalArgument
    path = Path(os.path.abspath(path))
    if os.name == "nt" and (not path.drive or ctypes.windll.kernel32.GetDriveTypeW(
            ctypes.c_wchar_p(path.anchor)) != 3):
        raise InvalidLocalArgument
    for component in (*reversed(path.parents), *((path,) if must_exist else ())):
        attrs = component.lstat()
        if stat.S_ISLNK(attrs.st_mode) or getattr(attrs, "st_file_attributes", 0) & 0x00441400:
            raise InvalidLocalArgument
    if not must_exist and os.path.lexists(path):
        raise InvalidLocalArgument
    return path


def reviewed_digest(path, maximum_bytes=MAX_ARTIFACT_BYTES):
    if not stat.S_ISREG(path.lstat().st_mode):
        raise InvalidLocalArgument
    with path.open("rb") as file:
        before = os.fstat(file.fileno())
        if not stat.S_ISREG(before.st_mode) or not 0 < before.st_size <= maximum_bytes:
            raise InvalidLocalArgument
        digest = hashlib.sha256()
        remaining = before.st_size
        while remaining:
            block = file.read(min(remaining, 1024 * 1024))
            if not block:
                raise InvalidLocalArgument
            remaining -= len(block)
            digest.update(block)
        after = os.fstat(file.fileno())
        if file.read(1) or (after.st_size, after.st_mtime_ns) != (before.st_size, before.st_mtime_ns):
            raise InvalidLocalArgument
        current = ordinary_local_path(str(path)).lstat()
        if (current.st_dev, current.st_ino, current.st_size, current.st_mtime_ns) != (
                before.st_dev, before.st_ino, before.st_size, before.st_mtime_ns):
            raise InvalidLocalArgument
    return digest.hexdigest()


def generate_markers():
    fields = (*inspector.FIELDS, *(control[0] for control in RESTART_CONTROLS.values()))
    markers = {}
    seen = set()
    for field in fields:
        marker = "PARUX-TEST-" + uuid.uuid4().hex.upper()
        if marker in seen:
            raise InvalidLocalArgument
        markers[field] = marker
        seen.add(marker)
    # The archive inspector retains its existing six-marker admission shape.
    inspector.markers_from(json.dumps({field: markers[field] for field in inspector.FIELDS}).encode("ascii"))
    return markers


def control_backed_status(receipt, phase, field, status):
    if status != "PASS" or field not in (*assessor.CROSS_DEVICE_ABSENCE, *assessor.ORIGIN_ABSENCE):
        return status
    origin = field.split("Private", 1)[0]
    direction = "ordinaryPhoneToWindows" if origin == "phone" else "ordinaryWindowsToPhone"
    sent = receipt["immediate"]
    controls = receipt["before"] if phase == "immediate" else receipt["afterRestart"]
    if (controls[direction] != "PASS" or sent[origin + "PrivateSend"] != "PASS"
            or sent[origin + "PrivateFollowUp"] != "PASS"):
        return "BLOCKED"
    if phase == "afterRestart" and any(controls[key] != "PASS" for key in
                                        RESTART_FIELDS):
        return "BLOCKED"
    return status



def run_observations(receipt, markers, read, emit, inspect_archive=None):
    """Update only known observations. Interruption preserves unresolved outcomes."""
    try:
        emit("Use only these local synthetic markers. Do not copy them into the receipt, titles, reports or logs.")
        for field in inspector.FIELDS:
            emit(f"{MARKER_LABELS[field]}: {markers[field]}")
        emit("Record p=PASS, f=FAIL, b=BLOCKED, n=NOT RUN, q=finish now. Mark any observed private history visibility FAIL even when ordinary controls failed.")
        for phase in ("before", "immediate", "afterRestart", "refusedRoute"):
            emit(PHASE_INSTRUCTIONS[phase])
            fields = assessor.SCENARIOS_V3[phase]
            if phase == "immediate":
                # Record both private follow-up controls before checking either absence.
                fields = tuple(field for field in fields if field not in assessor.CROSS_DEVICE_ABSENCE) + assessor.CROSS_DEVICE_ABSENCE
            for field in fields:
                question = QUESTIONS[field]
                if phase == "afterRestart" and field in RESTART_CONTROLS:
                    if any(receipt[phase][key] != "PASS" for key in RESTART_FIELDS):
                        receipt[phase][field] = "BLOCKED"
                        continue
                    marker, label, question = RESTART_CONTROLS[field]
                    emit(f"{label}: {markers[marker]}")
                # A mistyped/freeform answer is neither echoed nor accepted. No default can be PASS.
                for _ in range(3):
                    answer = read(question + " [p/f/b/n/q] ").strip().lower()
                    if answer == "q":
                        return
                    if answer in OUTCOME:
                        status = control_backed_status(receipt, phase, field, OUTCOME[answer])
                        receipt[phase][field] = status
                        if status != OUTCOME[answer]:
                            emit("Recorded BLOCKED: an ordinary, private-send, restart or pairing control is missing.")
                        break
                if phase == "before" and field in ("authorizedPair", "syntheticOnly") and receipt[phase][field] != "PASS":
                    return
        if inspect_archive is None:
            return
        emit(PHASE_INSTRUCTIONS["portableBackup"])
        confirmed = read("Did you explicitly authorize this new synthetic-only ZIP export from the same pair and verify it contains no real-user history [yes/no]? ").strip().lower()
        if confirmed != "yes":
            receipt["portableBackup"]["authorizedPortableExport"] = "BLOCKED"
            return
        # The path is not opened before this separate explicit confirmation.
        receipt["portableBackup"]["authorizedPortableExport"] = "PASS"
        try:
            checks = inspect_archive(tuple(markers[field] for field in inspector.FIELDS))
        except (OSError, ValueError, UnicodeError, RecursionError, AttributeError, RuntimeError,
                sqlite3.Error, zipfile.BadZipFile, NotImplementedError):
            checks = inspector.result()
        for field in assessor.SCENARIOS_V3["portableBackup"][1:]:
            receipt["portableBackup"][field] = checks[field]
    except (EOFError, KeyboardInterrupt):
        return


def interactive_windows():
    return os.name == "nt" and sys.stdin.isatty() and sys.stderr.isatty()


def review_paths(windows_client, core, android_apk):
    """Expand only the two actual local Windows .NET apphost layouts."""
    reviewed = {}
    apk = ordinary_local_path(android_apk)
    if apk.suffix.lower() != ".apk":
        raise InvalidLocalArgument
    reviewed["androidApkSha256"] = (apk, MAX_ARTIFACT_BYTES)
    for role, name, candidate in (("windowsClient", "PaRuX", windows_client), ("core", "PaRuX.Server", core)):
        host = ordinary_local_path(candidate)
        if host.name.lower() != (name + ".exe").lower():
            raise InvalidLocalArgument
        for field, (suffix, limit) in WINDOWS_STACK_MEMBERS.items():
            path = host if suffix == ".exe" else ordinary_local_path(str(host.with_name(name + suffix)))
            reviewed[role + field] = (path, limit)
    return reviewed


def review_builds(paths):
    # Reopen each originally selected byte path; a hard link must not stand
    # in for two different roles. No installed-process claim is made.
    result = {}
    witnesses = {}
    identities = set()
    for field, (path, maximum) in paths.items():
        local = ordinary_local_path(str(path))
        observed = local.lstat()
        identity = (observed.st_dev, observed.st_ino)
        if observed.st_ino <= 0 or identity in identities:
            raise InvalidLocalArgument
        digest = reviewed_digest(local, maximum)
        checked = ordinary_local_path(str(path)).lstat()
        if (checked.st_dev, checked.st_ino, checked.st_size, checked.st_mtime_ns) != (
                observed.st_dev, observed.st_ino, observed.st_size, observed.st_mtime_ns):
            raise InvalidLocalArgument
        identities.add(identity)
        result[field] = digest
        witnesses[field] = (*identity, observed.st_size, observed.st_mtime_ns)
    return result, witnesses


def same_reviewed_builds(paths, reviewed):
    try:
        return review_builds(paths) == reviewed
    except (OSError, InvalidLocalArgument):
        return False


def main(args=None):
    parser = Parser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--windows-client", required=True, help="actual reviewed PaRuX.exe apphost beside its .NET application files")
    parser.add_argument("--android-apk", required=True, help="exact reviewed local APK installed on the paired phone")
    parser.add_argument("--core", required=True, help="reviewed PaRuX.Server.exe apphost beside its .NET application files")
    parser.add_argument("--receipt", required=True, help="new local path for the v4 metadata-only JSON")
    parser.add_argument("--inspect-synthetic-archive", help="optional local ZIP path, opened only after separate authorization")
    try:
        options = parser.parse_args(args)
        if not interactive_windows():
            report = assessor.summary("NOT RUN", "An interactive Windows terminal is required for this owner-run workflow.")
            print(json.dumps(report, separators=(",", ":")))
            return 1
        if getpass.getpass("Have you authorized only an isolated synthetic test with the physical pair [yes/no]? ").strip().lower() != "yes":
            print(json.dumps(assessor.summary("NOT RUN", "Synthetic paired observations were not authorized."), separators=(",", ":")))
            return 1
        receipt_path = ordinary_local_path(options.receipt, must_exist=False)
        reviewed_paths = review_paths(options.windows_client, options.core, options.android_apk)
        record = assessor.blank_template()
        reviewed = review_builds(reviewed_paths)
        record["builds"] = reviewed[0]
        markers = generate_markers()

        def inspect_local(generated):
            return inspector.inspect(ordinary_local_path(options.inspect_synthetic_archive), generated)

        run_observations(record, markers, getpass.getpass, lambda line: print(line, file=sys.stderr),
                         inspect_local if options.inspect_synthetic_archive else None)
        raw = json.dumps(record, separators=(",", ":")).encode("ascii")
        report = assessor.assess_bytes(raw)
        if not same_reviewed_builds(reviewed_paths, reviewed):
            if report["status"] == "FAIL":
                unconfirmed = assessor.summary("FAIL",
                    "A privacy acceptance failure was reported; reviewed local app stacks or APK were not re-confirmed. No receipt was written.")
            else:
                unconfirmed = assessor.summary("NOT RUN", "The reviewed local app stacks or APK were not re-confirmed. No receipt was written.")
            print(json.dumps(unconfirmed, separators=(",", ":")))
            return 1
        with ordinary_local_path(str(receipt_path), must_exist=False).open("xb") as file:
            file.write(raw + b"\n")
        print(json.dumps(report, separators=(",", ":")))
        return 0 if report["status"] == "MANUAL RECORD COMPLETE" else 1
    except (EOFError, KeyboardInterrupt):
        print(json.dumps(assessor.summary("NOT RUN", "Synthetic paired observations were interrupted."), separators=(",", ":")))
        return 1
    except (OSError, ValueError):
        print(json.dumps(assessor.summary("INVALID", "Expected reviewed local artifacts and a new local receipt destination."), separators=(",", ":")))
        return 2


if __name__ == "__main__":
    sys.exit(main())
