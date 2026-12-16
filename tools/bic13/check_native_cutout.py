"""Read-only acceptance checks for a synthetic PaRuX Cutout result.

With a trusted local Python + Pillow, before the Windows Create > Cutout run:
  python check_native_cutout.py fingerprint synthetic.png
After saving the resulting PNG, run:
  python check_native_cutout.py verify synthetic.png result.png --source-sha256 <receipt>       --foreground 80 80 160 160 --background 4 4 48 48

Use a synthetic, non-user PNG no larger than 2048 pixels per side. Pick two
disjoint interior boxes, one unambiguously foreground and one background, from
the source before generation. Coordinates are left/top inclusive and
right/bottom exclusive. An already transparent patch also exercises alpha
preservation. This never runs the engine, downloads, or attests hardware,
model bytes, offline execution, speed or general segmentation quality.
"""
import argparse
import hashlib
from io import BytesIO
import json
import os
from pathlib import Path
import re
import stat
import sys

from PIL import Image, ImageChops


class CheckError(ValueError):
    pass


def read_png(path, required_mode):
    resolved = path.resolve(strict=True)
    metadata = path.lstat()
    limit = 16 * 1024 * 1024
    if (str(resolved).startswith(("\\\\", "//")) or resolved != Path(os.path.abspath(path))
            or not stat.S_ISREG(metadata.st_mode) or not 1 <= metadata.st_size <= limit):
        raise CheckError("A regular local PNG of at most 16 MiB is required.")
    with resolved.open("rb") as stream:
        raw = stream.read(limit + 1)
    if len(raw) != metadata.st_size:
        raise CheckError("PNG length changed during the read.")
    try:
        # Verify PNG structure and load independently from the same bounded bytes.
        with Image.open(BytesIO(raw), formats=["PNG"]) as image:
            if (getattr(image, "n_frames", 1) != 1
                    or any(axis < 8 or axis > 2048 for axis in image.size)
                    or image.mode not in required_mode):
                raise CheckError("PNG mode, orientation, dimensions or frame count is outside the synthetic check.")
            image.verify()
        with Image.open(BytesIO(raw), formats=["PNG"]) as image:
            if image.getexif().get(274, 1) != 1:
                raise CheckError("Use a synthetic PNG with ordinary upright orientation.")
            snapshot = image.convert("RGBA")
    except (OSError, SyntaxError, Image.DecompressionBombError) as error:
        raise CheckError("PNG could not be decoded within the synthetic check.") from error
    return snapshot, hashlib.sha256(raw).hexdigest()


def valid_boxes(size, foreground, background):
    width, height = size
    for x0, y0, x1, y1 in (foreground, background):
        if not (0 <= x0 < x1 <= width and 0 <= y0 < y1 <= height and x1 - x0 >= 4 and y1 - y0 >= 4):
            return False
    return (foreground[2] <= background[0] or background[2] <= foreground[0]
            or foreground[3] <= background[1] or background[3] <= foreground[1])


def coverage(alpha, box, lo, hi):
    frequencies = alpha.crop(box).histogram()
    return sum(frequencies[lo:hi + 1]) / sum(frequencies)


def verify(source, result, source_sha256, foreground, background):
    original, source_actual = read_png(source, ("RGB", "RGBA"))
    if not re.fullmatch(r"[a-fA-F0-9]{64}", source_sha256) or source_actual != source_sha256.lower():
        raise CheckError("The original does not match the SHA-256 captured before the trial.")
    candidate, result_sha = read_png(result, ("RGBA",))
    if candidate.size != original.size or not valid_boxes(original.size, foreground, background):
        raise CheckError("Expected unchanged dimensions and two disjoint interior review boxes.")
    input_alpha = original.getchannel("A")
    output_alpha = candidate.getchannel("A")
    if coverage(input_alpha, foreground, 250, 255) != 1 or coverage(input_alpha, background, 250, 255) != 1:
        raise CheckError("Both reference boxes must have been opaque in the original.")
    if ImageChops.subtract(output_alpha, input_alpha).getbbox() is not None:
        raise CheckError("Output increased alpha at a pixel that was already transparent or translucent.")
    keep = coverage(output_alpha, foreground, 224, 255)
    remove = coverage(output_alpha, background, 0, 32)
    if keep < 0.9 or remove < 0.9:
        raise CheckError("The chosen foreground must stay opaque and background turn transparent (90% minimum per box).")
    # Cutout modifies alpha only. RGB under fully transparent pixels is not visible.
    visible = output_alpha.point([0] + [255] * 255)
    color_changes = ImageChops.difference(original.convert("RGB"), candidate.convert("RGB"))
    if any(ImageChops.multiply(channel, visible).getbbox() is not None for channel in color_changes.split()):
        raise CheckError("The cutout recolored pixels that remain visible.")
    return {"foregroundRetained": keep, "backgroundRemoved": remove,
            "originalAlphaPreservationExercised": input_alpha.getextrema()[0] < 255,
            "sourceSha256": source_actual, "resultSha256": result_sha,
            "runtimeModelAndHardware": "NOT ATTESTED"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("fingerprint").add_argument("source", type=Path)
    verifier = commands.add_parser("verify")
    verifier.add_argument("source", type=Path)
    verifier.add_argument("result", type=Path)
    verifier.add_argument("--source-sha256", required=True)
    verifier.add_argument("--foreground", nargs=4, type=int, required=True)
    verifier.add_argument("--background", nargs=4, type=int, required=True)
    args = parser.parse_args()
    try:
        if args.command == "fingerprint":
            _, sha = read_png(args.source, ("RGB", "RGBA"))
            print(json.dumps({"status": "CAPTURED", "sourceSha256": sha}))
        else:
            report = verify(args.source, args.result, args.source_sha256, tuple(args.foreground), tuple(args.background))
            print(json.dumps({"status": "PASS", "scope": "synthetic cutout pixels", **report}))
        return 0
    except (CheckError, OSError) as error:
        reason = str(error) if isinstance(error, CheckError) else "Cannot safely read the supplied PNG."
        print(json.dumps({"status": "FAIL", "reason": reason, "runtimeModelAndHardware": "NOT ATTESTED"}))
        return 1


if __name__ == "__main__":
    sys.exit(main())
