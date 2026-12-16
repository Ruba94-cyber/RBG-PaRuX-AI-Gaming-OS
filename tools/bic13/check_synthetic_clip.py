"""Generate and independently check an offline two-range MP4 acceptance fixture.

On a Windows test PC with trusted local FFmpeg and sibling FFprobe:
  python check_synthetic_clip.py --ffmpeg ffmpeg.exe fixture ./new-fixture-dir
  # In the candidate editor, retain [0,1) and [2,3) of source.mp4.
  python check_synthetic_clip.py --ffmpeg ffmpeg.exe verify ./candidate.mp4
  # Repeat with explicit mute; use --audio absent or --audio silent as designed.

This checks synthetic media content only. Native encoder/publication identity,
collision safety, cancellation, and production readiness require separate
evidence. Do not run this on user media. No model or network is used.
"""
import argparse
import array
import hashlib
import json
import os
from pathlib import Path
import stat
import subprocess
import sys


class CheckError(RuntimeError):
    pass


def run_ffmpeg(executable, arguments):
    try:
        return subprocess.run(
            [executable, "-hide_banner", "-loglevel", "error", "-nostdin", *arguments],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=30, check=True,
        ).stdout
    except (OSError, subprocess.SubprocessError) as error:
        raise CheckError("FFmpeg could not complete the bounded local operation.") from error


def encode_scenes(executable, output, scenes):
    args = ["-n", "-threads", "1", "-f", "lavfi", "-i", scenes]
    run_ffmpeg(executable, [*args, "-codec:v", "libx264", "-threads:v", "1", "-pix_fmt", "yuv420p",
                           "-codec:a", "aac", "-f", "mp4", str(output)])


def scene_inputs(colors_and_tones):
    chains = []
    labels = []
    for index, (color, frequency) in enumerate(colors_and_tones):
        chains.append(f"color=c={color}:s=96x64:r=24:d=1[v{index}]")
        chains.append(f"sine=frequency={frequency}:sample_rate=48000:duration=1[a{index}]")
        labels.append(f"[v{index}][a{index}]")
    return ";".join(chains) + ";" + "".join(labels) + f"concat=n={len(labels)}:v=1:a=1[out0][out1]"


def create_fixture(executable, directory):
    directory.mkdir()
    output = directory / "source.mp4"
    encode_scenes(executable, output, scene_inputs((("red", 440), ("green", 660), ("blue", 880))))
    return {"sourceSha256": hashlib.sha256(output.read_bytes()).hexdigest(),
            "retainSeconds": [[0, 1], [2, 3]], "expected": ["red/440 Hz", "blue/880 Hz"]}


def synthetic_input(path):
    info = path.lstat()
    resolved = path.resolve(strict=True)
    if (str(resolved).startswith(("\\\\", "//"))
            or resolved != Path(os.path.abspath(path))
            or not stat.S_ISREG(info.st_mode)
            or not 1 <= info.st_size <= 16 * 1024 * 1024):
        raise CheckError("A regular local synthetic MP4 of at most 16 MiB is required.")
    return ["-xerror", "-protocol_whitelist", "file", "-threads", "1", "-f", "mov",
            "-enable_drefs", "0", "-i", str(resolved)]


def tone_matches(samples, expected):
    # Positive crossings in the inner half-second avoid AAC startup/end
    # padding and the intended changeover. Require energy as well as frequency.
    half_second = len(samples) / 8000
    crossings = sum(a <= 0 < b for a, b in zip(samples, samples[1:]))
    return max(abs(value) for value in samples) >= 500 and abs(crossings / half_second - expected) <= 12


def verify(executable, path, audio):
    source = synthetic_input(path)
    pixels = run_ffmpeg(executable, [*source, "-map", "0:v:0", "-an", "-sn", "-dn",
        "-filter_threads", "1", "-vf", "fps=8,scale=1:1:flags=area,format=rgb24",
        "-frames:v", "25", "-threads:v", "1", "-f", "rawvideo", "pipe:1"])
    if len(pixels) != 16 * 3:
        raise CheckError("Expected exactly sixteen 8 Hz color samples over two seconds.")
    for index in range(16):
        channels = pixels[3 * index:3 * index + 3]
        chosen = 0 if index < 8 else 2
        if channels[chosen] < 150 or any(
                other > 55 for number, other in enumerate(channels) if number != chosen):
            raise CheckError("Expected red then blue, with no intervening or swapped frames.")
    if count_audio_streams(executable, source) != (0 if audio == "absent" else 1):
        raise CheckError("Expected no audio stream." if audio == "absent" else "Expected exactly one audio stream.")
    if audio != "absent":
        samples = decode_audio(executable, source)
        if not 15800 <= len(samples) <= 16200:
            raise CheckError("Expected a complete two-second audio track.")
        if audio == "silent":
            if max(abs(value) for value in samples) > 24:
                raise CheckError("Expected a silent audio track.")
        elif not (tone_matches(samples[2000:6000], 440) and tone_matches(samples[10000:14000], 880)):
            raise CheckError("Expected audible 440 Hz then 880 Hz in the retained scenes.")
    return {"videoSamples": 16, "audio": audio, "nativePublication": "NOT RUN"}


def decode_audio(executable, source):
    raw = run_ffmpeg(executable, [*source, "-map", "0:a:0", "-vn", "-sn", "-dn",
        "-ar", "8000", "-ac", "1", "-t", "3", "-f", "s16le", "pipe:1"])
    samples = array.array("h")
    samples.frombytes(raw)
    if sys.byteorder != "little":
        samples.byteswap()
    return samples


def count_audio_streams(executable, source):
    probe = Path(executable).with_name("ffprobe" + Path(executable).suffix)
    try:
        # Use the same explicit MOV demuxer and external-reference prohibition.
        inputs = source[1:-2]
        result = subprocess.run([str(probe), "-v", "error", *inputs,
            "-select_streams", "a", "-show_entries", "stream=index", "-of", "json", source[-1]],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=15, check=True)
        streams = json.loads(result.stdout).get("streams")
        if not isinstance(streams, list):
            raise CheckError("FFprobe did not report the audio stream inventory.")
        return len(streams)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        raise CheckError("A sibling FFprobe is required to verify the audio stream inventory.") from error


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ffmpeg", required=True, help="Trusted local FFmpeg executable")
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("fixture").add_argument("directory", type=Path)
    verifier = commands.add_parser("verify")
    verifier.add_argument("candidate", type=Path)
    verifier.add_argument("--audio", choices=("tones", "absent", "silent"), default="tones")
    args = parser.parse_args()
    try:
        if args.command == "fixture":
            result = create_fixture(args.ffmpeg, args.directory)
            print(json.dumps({"status": "CREATED", **result}))
        else:
            result = verify(args.ffmpeg, args.candidate, args.audio)
            print(json.dumps({"status": "PASS", "scope": "synthetic decoded content", **result}))
        return 0
    except (CheckError, OSError) as error:
        detail = str(error) if isinstance(error, CheckError) else "Cannot read or create the supplied synthetic path."
        print(json.dumps({"status": "FAIL", "reason": detail, "nativePublication": "NOT RUN"}))
        return 1


if __name__ == "__main__":
    sys.exit(main())
