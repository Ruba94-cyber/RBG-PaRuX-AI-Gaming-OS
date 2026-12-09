#!/usr/bin/env python3
"""Stage exact local inputs for a fixed native Windows ASR trial. Never run or download anything."""
import argparse
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import stat
import sys
import wave
import zipfile

CHECKER = importlib.util.spec_from_file_location(
    "native_asr_input_checker", Path(__file__).with_name("check-native-asr-pilot.py"))
if CHECKER is None or CHECKER.loader is None:
    raise RuntimeError("local ASR input checker is unavailable")
pins = importlib.util.module_from_spec(CHECKER)
CHECKER.loader.exec_module(pins)

CHUNK = 1024 * 1024
MAX_AUDIO_BYTES = 16 * CHUNK
MAX_PCM_SECONDS = 120
MAX_RUNTIME_BYTES = 64 * CHUNK
PART = re.compile(r"[A-Za-z0-9_][A-Za-z0-9_.+-]{0,95}\Z")
DEVICE = re.compile(r"(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\Z", re.IGNORECASE)
WAV_NAME = "input.wav"
MODEL_NAME = "model.gguf"
RESULT_NAME = "prepared.json"


def no_reparse(info):
    return not stat.S_ISLNK(info.st_mode) and not getattr(
        info, "st_file_attributes", 0) & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)


def local_path(path, directory=False):
    """Refuse linked ancestors and Windows network or non-fixed volumes."""
    absolute = Path(os.path.abspath(path))
    if not absolute.anchor or absolute.anchor.startswith(("\\\\", "//")):
        raise ValueError("a local path is required")
    if os.name == "nt":
        import ctypes
        drive_type = ctypes.windll.kernel32.GetDriveTypeW
        drive_type.argtypes = [ctypes.c_wchar_p]
        drive_type.restype = ctypes.c_uint
        if drive_type(str(absolute.anchor)) != 3:
            raise ValueError("a fixed local Windows volume is required")
        if any(":" in part for part in absolute.parts[1:]):
            raise ValueError("Windows alternate streams are not inputs")
    ancestors = list(absolute.parents)
    for parent in reversed(ancestors):
        info = parent.lstat()
        if not no_reparse(info) or not stat.S_ISDIR(info.st_mode):
            raise ValueError("input ancestors must be ordinary directories")
    info = absolute.lstat()
    if not no_reparse(info) or not (stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode)):
        raise ValueError("input must be an ordinary local file or directory")
    return absolute


def runtime_members(archive, stem):
    """Validate path identities before placing any member on disk."""
    base = stem + "/"
    rows = archive.infolist()
    if not 1 <= len(rows) <= 128 or sum(item.file_size for item in rows) > MAX_RUNTIME_BYTES:
        raise ValueError("runtime archive exceeds preparation limits")
    entries, seen, typed = [], {}, {}
    explicit = set()
    for row in rows:
        name = row.filename
        if not name.startswith(base) or row.flag_bits & 1:
            raise ValueError("unexpected runtime archive member")
        if not name[len(base):]:
            if not row.is_dir() or name in explicit:
                raise ValueError("invalid runtime root member")
            explicit.add(name)
            continue
        mode = stat.S_IFMT(row.external_attr >> 16)
        if mode not in (0, stat.S_IFREG, stat.S_IFDIR) or (row.external_attr & 0x400):
            raise ValueError("nonregular runtime archive member")
        pieces = tuple(name[len(base):].removesuffix("/").split("/"))
        if any(not PART.fullmatch(p) or p.endswith(".") or DEVICE.fullmatch(p.split(".")[0]) for p in pieces):
            raise ValueError("unsafe runtime archive member")
        if pieces in explicit:
            raise ValueError("duplicate runtime archive member")
        explicit.add(pieces)
        for i in range(1, len(pieces) + 1):
            prefix = pieces[:i]
            key = tuple(p.lower() for p in prefix)
            is_dir = i < len(pieces) or row.is_dir()
            if key in seen and (seen[key] != prefix or typed[key] != is_dir):
                raise ValueError("colliding runtime archive paths")
            seen[key], typed[key] = prefix, is_dir
        entries.append((row, pieces))
    if not any(pieces == ("bin", "nemo-speech.exe") and not row.is_dir() for row, pieces in entries):
        raise ValueError("runtime executable missing")
    return entries


def capture_runtime(source):
    with local_path(source).open("rb") as stream:
        report = pins.verify_runtime(stream)
        stream.seek(0)
        data = pins.verify_bytes(stream, pins.RUNTIME_PIN, pins.RUNTIME_PIN[0])
    return data, report


def capture_wav(source):
    with local_path(source).open("rb") as stream:
        data = stream.read(MAX_AUDIO_BYTES + 1)
    if not 44 <= len(data) <= MAX_AUDIO_BYTES:
        raise ValueError("WAV input exceeds preparation limits")
    with wave.open(io.BytesIO(data), "rb") as wav:
        channels, width, rate, frames = wav.getnchannels(), wav.getsampwidth(), wav.getframerate(), wav.getnframes()
        if (channels not in (1, 2) or width != 2 or not 8000 <= rate <= 96000
                or not 1 <= frames <= rate * MAX_PCM_SECONDS
                or len(wav.readframes(frames)) != frames * channels * width):
            raise ValueError("expected complete bounded PCM16 WAV")
    return data, {"file": WAV_NAME, "sha256": hashlib.sha256(data).hexdigest(),
                  "sizeBytes": len(data), "frames": frames, "sampleRateHz": rate, "channels": channels}


def copy_model(source, destination):
    expected_size, expected_hash = pins.MODEL_PIN
    with local_path(source).open("rb") as source_stream:
        if os.fstat(source_stream.fileno()).st_size != expected_size:
            raise ValueError("unexpected model length")
        with destination.open("xb") as target:
            digest, remaining = hashlib.sha256(), expected_size
            header = source_stream.read(8)
            if header != b"GGUF\x03\0\0\0":
                raise ValueError("unexpected model header")
            remaining -= len(header)
            digest.update(header)
            target.write(header)
            while remaining:
                chunk = source_stream.read(min(CHUNK, remaining))
                if not chunk:
                    raise ValueError("model ended prematurely")
                remaining -= len(chunk)
                digest.update(chunk)
                target.write(chunk)
            if source_stream.read(1) or digest.hexdigest() != expected_hash:
                raise ValueError("unexpected model digest")
    return {"file": MODEL_NAME, "sha256": expected_hash, "sizeBytes": expected_size, "revision": pins.MODEL_REVISION}


def place_runtime(archive, entries, destination):
    for row, pieces in entries:
        target = destination.joinpath(*pieces)
        if row.is_dir():
            target.mkdir(parents=True, exist_ok=True)
            continue
        target.parent.mkdir(parents=True, exist_ok=True)
        with archive.open(row) as source, target.open("xb") as output:
            remaining = row.file_size
            while remaining:
                block = source.read(min(CHUNK, remaining))
                if not block:
                    raise ValueError("runtime member ended prematurely")
                output.write(block)
                remaining -= len(block)
            if source.read(1):
                raise ValueError("runtime member was longer than declared")


def prepare(archive_path, model_path, wav_path, output_path):
    data, runtime = capture_runtime(archive_path)
    audio, audio_details = capture_wav(wav_path)
    output = Path(os.path.abspath(output_path))
    if not PART.fullmatch(output.name) or output.name.endswith(".") or DEVICE.fullmatch(output.name.split(".")[0]):
        raise ValueError("invalid fresh output directory name")
    local_path(output.parent, directory=True)
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        entries = runtime_members(archive, pins.RUNTIME_STEM)
        # Exclusive output creation; on failure leave no successful receipt.
        output.mkdir(mode=0o700)
        model_details = copy_model(model_path, output / MODEL_NAME)
        place_runtime(archive, entries, output / "runtime")
        with (output / WAV_NAME).open("xb") as stream:
            stream.write(audio)
    report = {
        "status": "PREPARED", "runtimeInput": runtime, "modelInput": model_details, "audioInput": audio_details,
        "workingDirectory": "fresh requested output directory",
        "windowsCommand": ["./runtime/bin/nemo-speech.exe", "transcribe", "./" + WAV_NAME,
                           "--model", "./" + MODEL_NAME, "--device", "cpu", "--output", "./transcript.txt"],
        "nativeValidation": "NOT RUN", "osEgressValidation": "NOT RUN", "downloadsStarted": False,
    }
    with (output / RESULT_NAME).open("x", encoding="utf-8") as stream:
        json.dump(report, stream, indent=2)
        stream.write("\n")
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", required=True, type=Path)
    parser.add_argument("--model", required=True, type=Path)
    parser.add_argument("--audio", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    try:
        report = prepare(args.archive, args.model, args.audio, args.output)
    except (OSError, EOFError, KeyError, ValueError, zipfile.BadZipFile, wave.Error):
        print("ASR pilot preparation refused; no native trial was run.", file=sys.stderr)
        return 2
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
