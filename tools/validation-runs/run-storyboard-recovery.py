#!/usr/bin/env python3
"""Guide one synthetic saved-story recovery and independently decode its narrated montage."""

import argparse
import ctypes
import getpass
import hashlib
import json
import math
import os
from pathlib import Path
import re
import stat
import struct
import subprocess
import sys
import wave
import zlib

# Reuse the offline content checker, not a second media runtime.
sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "bic13"))
from check_synthetic_clip import CheckError, run_ffmpeg, synthetic_input, tone_matches

CHECKS = (
    ("reviewedLocalBuildAndSyntheticStory", "Did you use the reviewed Windows client, existing local Core/managed encoder and only this synthetic character in an isolated saved ordinary Chat?"),
    ("firstManualAnimationVerified", "Did the first manual animation attach to scene A, with its exact still and a verified local Core receipt?"),
    ("secondAcceptedBeforeDesktopClose", "Did Core accept scene B's manual animation before you closed only the Windows client, before the finished clip attached?"),
    ("sameCoreFinishedBeforeRecovery", "Did the SAME still-running Core complete that specific accepted job, with no candidate retry or replacement?"),
    ("reopenedExactUnconfirmedScene", "Did reopening the same saved Chat show only the original interrupted B attempt, with no clip yet attached?"),
    ("explicitRecoveryNoRerender", "Did explicit recovery attach that original scene B clip, with no new job or fallback?"),
    ("reorderAndAttachExactNarration", "Did you attach A's tone to scene A and B's tone to scene B and move scene B before A without changing either clip?"),
    ("managedMontageAttachedAfterReopen", "Did the managed narrated export attach to this exact Chat and remain playable after reopening, as B then A?"),
    ("declinedForeignOrStaleRecovery", "Did an explicit recovery attempt in a different synthetic Chat refuse without any attach or dispatch?"),
)
GPU_QUESTION = "Did you independently observe local GPU work for both original manual animations (not the CPU montage/decoder), and verify that no GPU render restarted on recovery?"
STATUS = {"p": "PASS", "f": "FAIL", "b": "BLOCKED", "n": "NOT RUN"}
CLIP_FIELDS = {"Order", "SceneId", "RevisionId", "JobId", "MediaType", "SizeBytes", "Sha256", "StartImageSha256"}
HASH = re.compile(r"[a-fA-F0-9]{64}")
ID = re.compile(r"[a-f0-9]{32}")
TONE_A, TONE_B = 440, 880


class AmbiguousEvidence(CheckError):
    pass


class Parser(argparse.ArgumentParser):
    def error(self, _):
        raise ValueError


def local_path(raw, *, new=False):
    path = Path(os.path.abspath(raw))
    if str(raw).startswith(("\\", "//")) or str(path).startswith(("\\", "//")):
        raise ValueError
    if os.name == "nt" and (":" in str(path)[2:] or ctypes.windll.kernel32.GetDriveTypeW(
            ctypes.c_wchar_p(path.anchor)) != 3):
        raise ValueError
    for part in (*reversed(path.parents), *((path,) if not new else ())):
        sb = part.lstat()
        if stat.S_ISLNK(sb.st_mode) or getattr(sb, "st_file_attributes", 0) & 0x00441400:
            raise ValueError
    if new and os.path.lexists(path):
        raise ValueError
    return path


def create_fixtures(directory):
    directory.mkdir()
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data))

    # Fictional mascot: two yellow eyes in a dark-purple round face on ivory.
    pixels = bytearray()
    for y in range(64):
        pixels.append(0)
        for x in range(64):
            face = (x - 32)**2 + (y - 32)**2 <= 22**2
            eye = (x - 25)**2 + (y - 28)**2 <= 4**2 or (x - 39)**2 + (y - 28)**2 <= 4**2
            pixels.extend((255, 227, 63) if eye else (84, 37, 116) if face else (249, 242, 219))
    image = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 64, 64, 8, 2, 0, 0, 0))
    image += chunk(b"IDAT", zlib.compress(pixels)) + chunk(b"IEND", b"")
    with (directory / "synthetic-character.png").open("xb") as output:
        output.write(image)
    for name, frequency in (("scene-A-440.wav", TONE_A), ("scene-B-880.wav", TONE_B)):
        rate = 16000
        with (directory / name).open("xb") as output, wave.open(output, "wb") as track:
            track.setparams((1, 2, rate, 0, "NONE", "not compressed"))
            tone = [int(5000 * math.sin(2 * math.pi * frequency * i / rate)) for i in range(9600)]
            track.writeframes(struct.pack(f"<{len(tone)}h", *tone))


def fixed_json(pairs):
    row = {}
    for key, value in pairs:
        if key in row:
            raise ValueError
        row[key] = value
    return row


def verify_clip_receipt(path, order, size, digest):
    if not stat.S_ISREG(path.lstat().st_mode):
        raise CheckError("receipt is not regular")
    with path.open("rb") as source:
        payload = source.read(8193)
    if not 0 < len(payload) <= 8192:
        raise CheckError("receipt is outside the limit")
    report = json.loads(payload, object_pairs_hook=fixed_json)
    if (type(report) is not dict or set(report) != {"SchemaVersion", "Kind", "Assembly", "Clips", "CoreReceiptVerified"}
            or type(report["SchemaVersion"]) is not int or report["SchemaVersion"] != 1
            or report["Kind"] != "verified-ordered-local-clips" or report["Assembly"] != "not-run"
            or report["CoreReceiptVerified"] is not True or type(report["Clips"]) is not list or len(report["Clips"]) != 1):
        raise CheckError("receipt is not the selected scene's verified Core report")
    clip = report["Clips"][0]
    if (type(clip) is not dict or set(clip) != CLIP_FIELDS or type(clip["Order"]) is not int or clip["Order"] != order
            or any(type(clip[k]) is not str or not ID.fullmatch(clip[k]) or clip[k] == "0" * 32
                   for k in ("SceneId", "RevisionId", "JobId"))
            or clip["MediaType"] != "video/mp4" or type(clip["SizeBytes"]) is not int or clip["SizeBytes"] != size
            or any(type(clip[k]) is not str or not HASH.fullmatch(clip[k]) for k in ("Sha256", "StartImageSha256"))
            or clip["Sha256"].upper() != digest.upper()):
        raise CheckError("clip bytes, verified job or reviewed order mismatch")
    return clip


def media_identity(path):
    # The independent decoder's accepted synthetic input limit is 16 MiB.
    synthetic_input(path)
    with path.open("rb") as source:
        raw = source.read(16 * 1024**2 + 1)
    if not 0 < len(raw) <= 16 * 1024**2:
        raise CheckError("synthetic clip is outside the limit")
    return len(raw), hashlib.sha256(raw).hexdigest()


def probe(executable, path):
    options = synthetic_input(path)
    probe_exe = Path(executable).with_name("ffprobe" + Path(executable).suffix)
    local_path(str(probe_exe))
    try:
        result = subprocess.run([str(probe_exe), "-v", "error", *options[1:-2],
            "-show_entries", "stream=codec_name,codec_type,width,height,avg_frame_rate,duration:format=duration",
            "-of", "json", options[-1]], stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=True, timeout=15)
        if len(result.stdout) > 32768:
            raise ValueError
        metadata = json.loads(result.stdout, object_pairs_hook=fixed_json)
        streams = metadata["streams"]
        video = [stream for stream in streams if stream["codec_type"] == "video"]
        audio = [stream for stream in streams if stream["codec_type"] == "audio"]
        if len(video) != 1 or len(audio) > 1 or len(streams) != len(video) + len(audio):
            raise ValueError
        duration = float(video[0].get("duration") or metadata["format"]["duration"])
        if not math.isfinite(duration) or not 1 <= duration <= 12.15:
            raise ValueError
        return video[0], audio, duration
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError) as error:
        raise CheckError("a bounded synthetic MP4 could not be probed") from error


def frame(executable, path, position):
    # The owner selects 16:9 clips, so normalized source and output have the same display geometry.
    data = run_ffmpeg(executable, ["-ss", f"{position:.6f}", *synthetic_input(path), "-map", "0:v:0",
        "-an", "-sn", "-dn", "-filter_threads", "1", "-vf", "scale=8:8:flags=area,format=rgb24",
        "-frames:v", "1", "-threads:v", "1", "-f", "rawvideo", "pipe:1"])
    if len(data) != 8 * 8 * 3:
        raise CheckError("expected one complete decoded frame")
    return data


def distance(left, right):
    return sum(abs(a - b) for a, b in zip(left, right)) / len(left)


def audio_window(executable, path, position, length):
    data = run_ffmpeg(executable, ["-ss", f"{position:.6f}", *synthetic_input(path), "-map", "0:a:0",
        "-vn", "-sn", "-dn", "-ar", "8000", "-ac", "1", "-t", f"{length:.6f}",
        "-f", "s16le", "pipe:1"])
    if abs(len(data) - round(length * 16000)) > 64 or len(data) % 2:
        raise CheckError("incomplete audible window")
    return struct.unpack(f"<{len(data) // 2}h", data)


def inspect_montage(executable, clip_a, clip_b, report_a, report_b, movie, *, reviewed_b_job=None):
    paths = (clip_a, clip_b, movie)
    identities = [media_identity(path) for path in paths]
    if len({item[1] for item in identities}) != len(identities):
        raise CheckError("clips and montage must be distinct")
    a = verify_clip_receipt(report_a, 2, *identities[0])
    b = verify_clip_receipt(report_b, 1, *identities[1])
    if reviewed_b_job is not None and b["JobId"] != reviewed_b_job:
        raise CheckError("recovered scene does not match the originally reviewed B job")
    if any(a[field] == b[field] for field in ("JobId", "SceneId", "RevisionId", "StartImageSha256")):
        raise CheckError("duplicate scene, starting still or job")
    va, _, ta = probe(executable, clip_a)
    vb, _, tb = probe(executable, clip_b)
    video, audio, total = probe(executable, movie)
    if any(not 1 <= t <= 6 for t in (ta, tb)) or any(
            type(s.get("width")) is not int or type(s.get("height")) is not int
            or not 1 <= s["width"] <= 1920 or not 1 <= s["height"] <= 1080
            or s["width"] * 9 != s["height"] * 16 for s in (va, vb)):
        raise AmbiguousEvidence("the synthetic clips must be 16:9 and 1–6 seconds each")
    if (video.get("codec_name"), video.get("width"), video.get("height"), video.get("avg_frame_rate")) != (
            "h264", 1280, 720, "24/1") or [row["codec_name"] for row in audio] != ["aac"] or abs(total - (ta + tb)) > 0.125:
        raise CheckError("managed montage shape or presentation duration differs")
    for q in (0.25, 0.65):
        fa, fb = frame(executable, clip_a, q), frame(executable, clip_b, q)
        apart = distance(fa, fb)
        if apart < 30:
            raise AmbiguousEvidence("the two source scenes are not visually distinct enough")
        first, second = frame(executable, movie, q), frame(executable, movie, tb + q)
        if (distance(first, fb) > min(26, apart * .43) or distance(second, fa) > min(26, apart * .43)
                or distance(first, fa) <= distance(first, fb) or distance(second, fb) <= distance(second, fa)):
            raise CheckError("decoded scene order does not match B then A")
    for start, expected in ((0, TONE_B), (tb, TONE_A)):
        if not tone_matches(audio_window(executable, movie, start + .16, .28), expected):
            raise CheckError("decoded narration is not attached to its intended scene")
        if max(map(abs, audio_window(executable, movie, start + .76, .12))) > 160:
            raise CheckError("expected silence after each short narration tone")
    if [media_identity(path) for path in paths] != identities:
        raise CheckError("a reviewed media input changed during inspection")
    return {"decodedSceneOrder": "B,A", "decodedNarrationHz": [880, 440]}

GUIDANCE = {
    "reviewedLocalBuildAndSyntheticStory": (
        "Open an isolated ordinary saved Chat (not Incognito). Pin synthetic-character.png from the new fixture folder. "
        "Create a character storyboard with exactly two 16:9 scenes, A and B. Use strongly different backgrounds: saturated red for A and blue for B, and the same mascot. "
        "Use an already configured, supported local renderer, approved by you, and existing managed encoder only. Keep other GPU jobs and Gaming Mode off. "
        "Do not grant permissions, install anything, or fetch a model for this check."),
    "firstManualAnimationVerified": (
        "Generate each still. Then say 'Animate storyboard scene 1' for A only. Choose short 1–6 second clips. "
        "After A completes you may check its scene receipt. Keep the two original source MP4s for inspection."),
    "secondAcceptedBeforeDesktopClose": (
        "Say 'Animate storyboard scene 2' for B. Wait for the accepted job to be recorded, then close only the desktop client before its clip attaches. "
        "Keep Core and the renderer running; never kill or edit them or alter any journal. If the close cancels B, mark the recovery steps NOT RUN."),
    "sameCoreFinishedBeforeRecovery": (
        "Independently observe the original accepted B job complete in the same still-running Core. Do not retry, start a different job or wait for a different Core."),
    "reopenedExactUnconfirmedScene": (
        "Reopen the original saved Chat, keeping its interrupted B reply at the end. Do not send a new turn or other storyboard command before recovery."),
    "explicitRecoveryNoRerender": (
        "Say 'Recover the clip for storyboard scene 2'. Verify the recovered item is the original completed B job and no render started. "
        "If you cannot distinguish prior job completion from replacement, record BLOCKED or NOT RUN."),
    "reorderAndAttachExactNarration": (
        "In that same Chat use /character story narration 1 for scene-A-440.wav and /character story narration 2 for scene-B-880.wav. "
        "Move storyboard scene 2 before scene 1. Now say 'Check storyboard scene 1' and 'Check storyboard scene 2' to create two one-scene verified Core JSON reports in final order."),
    "managedMontageAttachedAfterReopen": (
        "Say /character story assemble-narrated. Reopen this saved Chat and confirm the exact montage remains attached. "
        "Keep the separate A/B MP4s and their post-reorder JSON reports, plus the single narrated MP4. Do not open unrelated media."),
    "declinedForeignOrStaleRecovery": (
        "Only after the positive montage, open a different isolated synthetic Chat and explicitly try the same recovery request. "
        "Observe refusal and independently verify that no job or attachment appeared."),
}


def record_observations(read, emit):
    states = dict.fromkeys((key for key, _ in CHECKS), "NOT RUN")
    gpu = "NOT RUN"
    original_b = None
    try:
        for field, question in CHECKS:
            emit(GUIDANCE[field])
            answer = read(question + " [p=pass/f=fail/b=blocked/n=not run/q=finish] ").strip().lower()
            if answer == "q":
                return states, gpu, False, original_b
            states[field] = STATUS.get(answer, "NOT RUN")
            if field == "reviewedLocalBuildAndSyntheticStory" and states[field] != "PASS":
                return states, gpu, False, original_b
            if field == "secondAcceptedBeforeDesktopClose" and states[field] == "PASS":
                captured = read("Original accepted B job ID you observed before closing (hidden; leave blank if unavailable): ").strip()
                if ID.fullmatch(captured) and captured != "0" * 32:
                    original_b = captured
                else:
                    states[field] = "BLOCKED"
                    emit("The original accepting job could not be bound. The output content may still be inspected separately.")
            if field in ("sameCoreFinishedBeforeRecovery", "reopenedExactUnconfirmedScene", "explicitRecoveryNoRerender") \
                    and original_b is None and states[field] == "PASS":
                states[field] = "BLOCKED"
        gpu = STATUS.get(read(GPU_QUESTION + " [p/f/b/n] ").strip().lower(), "NOT RUN")
        return states, gpu, True, original_b
    except (EOFError, KeyboardInterrupt):
        return states, gpu, False, original_b


def artifact_digest(path):
    if not stat.S_ISREG(path.lstat().st_mode):
        raise ValueError
    with path.open("rb") as source:
        metadata = os.fstat(source.fileno())
        if not stat.S_ISREG(metadata.st_mode) or not 1 <= metadata.st_size <= 1024**3:
            raise ValueError
        digest = hashlib.sha256()
        remaining = metadata.st_size
        while remaining:
            block = source.read(min(remaining, 1024 * 1024))
            if not block:
                raise ValueError
            remaining -= len(block)
            digest.update(block)
        current = local_path(str(path)).lstat()
        if source.read(1) or (current.st_dev, current.st_ino, current.st_size, current.st_mtime_ns) != (
                metadata.st_dev, metadata.st_ino, metadata.st_size, metadata.st_mtime_ns):
            raise ValueError
        return digest.hexdigest()


def summary(builds, observations, gpu, media, decoded=None):
    if "FAIL" in observations.values() or media == "FAIL":
        status = "FAIL"
    elif "BLOCKED" in observations.values() or media == "BLOCKED":
        status = "BLOCKED"
    elif "NOT RUN" in observations.values() or media == "NOT RUN":
        status = "NOT RUN"
    else:
        status = "MANUAL RECORD COMPLETE"
    # Separate independent container/decoded content, operator-observed workflow, and GPU.
    # Their presence never authenticates the native session or establishes production readiness.
    return {"schema": 1, "status": status, "artifacts": builds, "windowsWorkflowObservations": observations,
            "gpuObservation": gpu, "localDecodedContent": media, "decoded": decoded,
            "nativeAcceptance": "NOT CERTIFIED"}


def main(args=None):
    parser = Parser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--windows-client", required=True, help="reviewed Windows client executable")
    parser.add_argument("--core", required=True, help="reviewed Core executable (used only for SHA-256)")
    parser.add_argument("--ffmpeg", required=True, help="trusted already-installed local FFmpeg with sibling FFprobe")
    parser.add_argument("--new-fixture-dir", required=True, help="new directory on a fixed local drive")
    default = summary({}, dict.fromkeys((field for field, _ in CHECKS), "NOT RUN"), "NOT RUN", "NOT RUN")
    try:
        options = parser.parse_args(args)
        if os.name != "nt" or not sys.stdin.isatty() or not sys.stderr.isatty():
            print(json.dumps(default, separators=(",", ":")))
            return 1
        if getpass.getpass("Authorize only the isolated synthetic Windows storyboard exercise [yes/no]? ").strip().lower() != "yes":
            print(json.dumps(default, separators=(",", ":")))
            return 1
        executable = local_path(options.ffmpeg)
        probe_exe = local_path(str(executable.with_name("ffprobe" + executable.suffix)))
        if executable.name.lower() != "ffmpeg.exe" or probe_exe.name.lower() != "ffprobe.exe":
            raise ValueError
        builds = {"windowsClientSha256": artifact_digest(local_path(options.windows_client)),
                  "coreSha256": artifact_digest(local_path(options.core)),
                  "reviewDecoderSha256": artifact_digest(executable), "reviewProbeSha256": artifact_digest(probe_exe)}
        directory = local_path(options.new_fixture_dir, new=True)
        create_fixtures(directory)
        emit = lambda text: print(text, file=sys.stderr)
        emit("Use only the three named synthetic fixtures in the new directory you supplied. No jobs are started by this tool.")
        observations, gpu, completed, original_b = record_observations(getpass.getpass, emit)
        media, decoded = "NOT RUN", None
        if completed and getpass.getpass("Inspect only this run's five synthetic MP4/JSON copies with your trusted local decoder [yes/no]? ").strip().lower() == "yes":
            try:
                fields = ("scene A MP4", "scene B recovered MP4", "scene A Core JSON (order 2)",
                          "scene B Core JSON (order 1)", "narrated montage MP4")
                paths = []
                for field in fields:
                    selected = getpass.getpass(f"Local path of {field}, without quotes (blank to skip): ").strip()
                    if not selected:
                        break
                    paths.append(local_path(selected))
                if len(paths) == len(fields):
                    decoded = inspect_montage(executable, *paths, reviewed_b_job=original_b)
                    media = "PASS"
            except AmbiguousEvidence:
                media = "BLOCKED"
            except (CheckError, ValueError, UnicodeError, OSError, RecursionError, EOFError):
                media = "FAIL"
        report = summary(builds, observations, gpu, media, decoded)
        receipt_path = local_path(str(directory / "storyboard-observations.json"), new=True)
        with receipt_path.open("x", encoding="utf-8") as file:
            json.dump(report, file, indent=2, allow_nan=False)
            file.write("\n")
        print(json.dumps(report, separators=(",", ":")))
        return 0 if report["status"] == "MANUAL RECORD COMPLETE" else 1
    except (EOFError, KeyboardInterrupt):
        print(json.dumps(default, separators=(",", ":")))
        return 1
    except (OSError, ValueError):
        print(json.dumps({**default, "status": "INVALID"}, separators=(",", ":")))
        return 2


if __name__ == "__main__":
    sys.exit(main())
