"""Read-only continuity check for a controlled PaRuX phone-stand trial.

Create the synthetic tilted phone stand in ordinary Chat. Add the explicitly
located 5 mm through hole, then before the height edit:
  python check_stand_height_revision.py fingerprint drilled.stl
Raise that exact saved stand (e.g. 'Make it 2.25 mm taller'), keeping both files:
  python check_stand_height_revision.py verify drilled.stl raised.stl --raise-mm 2.25       --source-sha256 <receipt>

Use only synthetic stand fixtures. This compares the emitted binary STL vertex
sequence, unchanged XY bytes, bed and uniform Z scale, not manifoldness, bore
size, clearance, material, slicer output, or physical fit. Use the existing STL
inspector to verify the bore and topology separately on both files.
"""
import argparse
from decimal import Decimal
import hashlib
import json
import math
import os
from pathlib import Path
import re
import stat
import struct
import sys


class CheckError(ValueError):
    pass


MAX_BYTES = 16 * 1024 * 1024
TOLERANCE_MM = 0.001


def bounded_mesh(path):
    resolved = path.resolve(strict=True)
    metadata = path.lstat()
    if (str(resolved).startswith(("\\\\", "//")) or resolved != Path(os.path.abspath(path))
            or not stat.S_ISREG(metadata.st_mode) or not 284 <= metadata.st_size <= MAX_BYTES
            or path.suffix.lower() != ".stl"):
        raise CheckError("A regular local binary STL within the synthetic fixture size bound is required.")
    with resolved.open("rb") as stream:
        raw = stream.read(MAX_BYTES + 1)
    if len(raw) != metadata.st_size:
        raise CheckError("STL length changed during the read.")
    faces, = struct.unpack_from("<I", raw, 80)
    if faces < 4 or len(raw) != 84 + 50 * faces:
        raise CheckError("The STL did not contain exactly its declared triangle records.")
    return memoryview(raw), faces


def vertex_offset(face, point):
    return 84 + face * 50 + 12 + point * 12


def check_bounds(data, faces):
    max_z = 0.0
    has_bed_face = False
    for face in range(faces):
        a, b, c = (struct.unpack_from("<fff", data, vertex_offset(face, point)) for point in range(3))
        for x, y, z in (a, b, c):
            if not (math.isfinite(x) and math.isfinite(y) and abs(x) <= 200 and abs(y) <= 200 and 0 <= z <= 200):
                raise CheckError("A triangle coordinate is outside the finite local stand fixture bounds.")
            max_z = max(z, max_z)
        if not has_bed_face and a[2] == b[2] == c[2] == 0:
            has_bed_face = (b[0] - a[0]) * (c[1] - a[1]) != (c[0] - a[0]) * (b[1] - a[1])
    if not has_bed_face or max_z <= 0:
        raise CheckError("Expected a visible flat base at Z=0 and positive height in both copies.")
    return max_z


def verify(original, raised, source_sha256, raise_mm):
    if not re.fullmatch(r"[a-fA-F0-9]{64}", source_sha256):
        raise CheckError("Provide the original SHA-256 captured before the height edit.")
    if not math.isfinite(raise_mm) or not 0.01 <= raise_mm <= 200:
        raise CheckError("Expected a measured height edit between 0.01 and 200 mm.")
    before, faces = bounded_mesh(original)
    if hashlib.sha256(before).hexdigest() != source_sha256.lower():
        raise CheckError("The original no longer matches the recorded pre-edit SHA-256.")
    after, raised_faces = bounded_mesh(raised)
    if faces != raised_faces:
        raise CheckError("Triangle count changed instead of scaling the same geometry.")
    source_height = check_bounds(before, faces)
    edited_height = check_bounds(after, faces)
    if abs(edited_height - source_height - raise_mm) > TOLERANCE_MM:
        raise CheckError("The measured height change does not match the requested delta.")
    expected_ratio = (source_height + raise_mm) / source_height
    worst_z_error = 0.0
    for face in range(faces):
        for point in range(3):
            start = vertex_offset(face, point)
            if before[start:start + 8] != after[start:start + 8]:
                raise CheckError("XY vertex bytes or their prescribed order changed.")
            z, = struct.unpack_from("<f", before, start + 8)
            edited_z, = struct.unpack_from("<f", after, start + 8)
            if (z == 0 and edited_z != 0) or (z != 0 and edited_z == 0):
                raise CheckError("The exact vertices on the print bed changed.")
            worst_z_error = max(worst_z_error, abs(edited_z - z * expected_ratio))
    if worst_z_error > TOLERANCE_MM:
        raise CheckError("The height is correct but not every vertex follows the exact Z scaling.")
    return {"sourceSha256": source_sha256.lower(), "raisedSha256": hashlib.sha256(after).hexdigest(),
            "triangles": faces, "beforeHeightMm": source_height, "afterHeightMm": edited_height,
            "maxUniformScaleErrorMm": worst_z_error, "toleranceMm": TOLERANCE_MM,
            "boreTopologySlicerAndPrint": "NOT CHECKED"}


def parse_delta(text):
    if not re.fullmatch(r"[0-9]{1,3}(?:\.[0-9]{1,2})?", text):
        raise argparse.ArgumentTypeError("Use a positive decimal mm value, with at most two decimal places.")
    return float(Decimal(text))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("fingerprint").add_argument("original", type=Path)
    verifier = commands.add_parser("verify")
    verifier.add_argument("original", type=Path)
    verifier.add_argument("raised", type=Path)
    verifier.add_argument("--raise-mm", type=parse_delta, required=True)
    verifier.add_argument("--source-sha256", required=True)
    args = parser.parse_args()
    try:
        if args.command == "fingerprint":
            data, faces = bounded_mesh(args.original)
            print(json.dumps({"status": "CAPTURED", "sourceSha256": hashlib.sha256(data).hexdigest(),
                              "triangles": faces, "heightMm": check_bounds(data, faces)}))
        else:
            report = verify(args.original, args.raised, args.source_sha256, args.raise_mm)
            print(json.dumps({"status": "PASS", "scope": "synthetic STL height continuity", **report}))
        return 0
    except (CheckError, OSError) as error:
        reason = str(error) if isinstance(error, CheckError) else "Cannot safely read the supplied STL."
        print(json.dumps({"status": "FAIL", "reason": reason, "boreTopologySlicerAndPrint": "NOT CHECKED"}))
        return 1


if __name__ == "__main__":
    sys.exit(main())
