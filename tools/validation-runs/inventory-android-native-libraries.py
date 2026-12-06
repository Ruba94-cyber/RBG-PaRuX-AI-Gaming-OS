#!/usr/bin/env python3
"""Inventory packaged Android .so entries against a supplied unsigned PaRuX APK receipt."""
import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import struct
import zipfile
import zlib


APK_CAP = 256 * 1024 * 1024
RECEIPT_CAP = 128 * 1024
CENTRAL_CAP = 8 * 1024 * 1024
ZIP_ENTRY_CAP = 10_000
NATIVE_ENTRY_CAP = 1024
NATIVE_FILE_CAP = 64 * 1024 * 1024
NATIVE_TOTAL_CAP = 256 * 1024 * 1024
CHUNK = 1024 * 1024
GIT_SHA = re.compile(r"[0-9a-f]{40}\Z")
SHA256 = re.compile(r"[0-9a-f]{64}\Z")
SO_ENTRY = re.compile(r"lib/([a-z0-9][a-z0-9_-]{0,31})/([A-Za-z0-9_][A-Za-z0-9_.+-]{0,250}\.so)\Z")
APK_NAME = re.compile(r"[A-Za-z0-9_][A-Za-z0-9_.-]{0,240}\.apk\Z", re.I)
EOCD = struct.Struct("<4s4H2IH")
CENTRAL_MIN = 46
PAGE_16K = 16 * 1024
ELF_PREFIX_CAP = 64 * 1024
ELF_ABIS = {"armeabi-v7a": (1, 40), "arm64-v8a": (2, 183), "x86": (1, 3), "x86_64": (2, 62)}
ELF32_HEADER = struct.Struct("<16sHHIIIIIHHHHHH")
ELF64_HEADER = struct.Struct("<16sHHIQQQIHHHHHH")
ELF32_PROGRAM = struct.Struct("<8I")
ELF64_PROGRAM = struct.Struct("<II6Q")
ZIP_LOCAL = struct.Struct("<4s5H3I2H")


class InventoryError(ValueError):
    pass


def need(condition, reason):
    if not condition:
        raise InventoryError(reason)


def no_duplicate_keys(pairs):
    result = {}
    for key, value in pairs:
        need(key not in result, "duplicate APK receipt property")
        result[key] = value
    return result


def ordinary_file(path, cap):
    info = path.lstat()
    need(stat.S_ISREG(info.st_mode) and not (getattr(info, "st_file_attributes", 0) & 0x400)
         and 0 < info.st_size <= cap, "input must be an ordinary, nonempty bounded file")
    return info


def identity(info):
    created_ns = getattr(info, "st_birthtime_ns", info.st_ctime_ns) if os.name == "nt" else info.st_ctime_ns
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, created_ns


def exact_digest(source, length, prefix=None):
    digest = hashlib.sha256()
    remaining = length
    while remaining:
        block = source.read(min(remaining, CHUNK))
        need(bool(block), "input is shorter than its declared size")
        remaining -= len(block)
        digest.update(block)
        if prefix is not None and len(prefix) < ELF_PREFIX_CAP:
            prefix.extend(block[:ELF_PREFIX_CAP - len(prefix)])
    need(not source.read(1), "input is larger than its declared size")
    return digest.hexdigest()


def read_receipt(path, source_commit):
    before = ordinary_file(path, RECEIPT_CAP)
    expected = identity(before)
    with path.open("rb") as stream:
        need(identity(os.fstat(stream.fileno())) == expected, "receipt was replaced before reading")
        body = stream.read(RECEIPT_CAP + 1)
        need(len(body) == before.st_size and identity(os.fstat(stream.fileno())) == expected,
             "receipt changed during reading")
    need(identity(ordinary_file(path, RECEIPT_CAP)) == expected, "receipt changed during reading")
    receipt = json.loads(body.decode("utf-8-sig"), object_pairs_hook=no_duplicate_keys)
    need(isinstance(receipt, dict) and receipt.get("scope") == "unsigned technical APK only"
         and receipt.get("signature") == "unsigned" and receipt.get("package") == "com.parux.android",
         "expected an unsigned PaRuX technical APK receipt")
    name, digest, size = (receipt.get(key) for key in ("apk", "sha256", "sizeBytes"))
    need(isinstance(name, str) and APK_NAME.fullmatch(name)
         and isinstance(digest, str) and SHA256.fullmatch(digest)
         and type(size) is int and 0 < size <= APK_CAP, "receipt APK binding is missing or invalid")
    need(receipt.get("sourceCommit") == source_commit, "receipt source commit does not match")
    return receipt, hashlib.sha256(body).hexdigest()


def preflight_zip(source, size):
    # Bound the exact physical central directory size AND enumerate its headers before
    # instantiating ZipFile, which eagerly allocates a ZipInfo for every central entry.
    tail_size = min(size, EOCD.size + 65535)
    source.seek(size - tail_size)
    tail = source.read(tail_size)
    at = tail.rfind(b"PK\x05\x06")
    need(at >= 0 and at + EOCD.size <= len(tail), "missing or truncated APK central directory")
    end_position = size - tail_size + at
    _, disk, directory_disk, on_disk, count, length, offset, comment_size = EOCD.unpack_from(tail, at)
    need(at + EOCD.size + comment_size == len(tail) and disk == directory_disk == 0 and on_disk == count
         and 0 < count <= ZIP_ENTRY_CAP and 0 < length <= CENTRAL_CAP and offset + length == end_position,
         "unsupported or oversized APK central directory")
    source.seek(offset)
    remaining = length
    for _ in range(count):
        need(remaining >= CENTRAL_MIN, "central directory contains fewer entries than declared")
        header = source.read(CENTRAL_MIN)
        need(len(header) == CENTRAL_MIN and header[:4] == b"PK\x01\x02", "invalid APK central directory entry")
        name_size, extra_size, note_size, start_disk = struct.unpack_from("<4H", header, 28)
        variable_size = name_size + extra_size + note_size
        need(name_size > 0 and start_disk == 0 and variable_size <= remaining - CENTRAL_MIN,
             "invalid APK central directory entry bounds")
        source.seek(variable_size, os.SEEK_CUR)
        remaining -= CENTRAL_MIN + variable_size
    need(remaining == 0, "central directory contains extra entries or unsupported metadata")
    return count, offset


def elf_load_alignment(prefix, length, abi):
    need(abi in ELF_ABIS, "unknown ABI for ELF alignment check")
    elf_class, expected_machine = ELF_ABIS[abi]
    header, program = (ELF32_HEADER, ELF32_PROGRAM) if elf_class == 1 else (ELF64_HEADER, ELF64_PROGRAM)
    need(len(prefix) >= header.size and prefix[:7] == b"\x7fELF" + bytes((elf_class, 1, 1)),
         "unrecognized or truncated little-endian ELF header for APK ABI")
    _, elf_type, machine, version, _, table, _, _, header_size, entry_size, count, *_ = header.unpack_from(prefix)
    need(elf_type == 3 and machine == expected_machine and version == 1 and header_size == header.size,
         "ELF shared object type or machine does not match APK ABI")
    need(entry_size == program.size and 0 < count <= 1024 and table >= header.size
         and table + entry_size * count <= len(prefix), "unsupported or out-of-bounds ELF program header table")
    alignments = []
    for index in range(count):
        fields = program.unpack_from(prefix, table + entry_size * index)
        if fields[0] != 1:  # PT_LOAD; other header types are not interpreted.
            continue
        if elf_class == 1:
            _, position, vaddr, _, file_bytes, memory_bytes, _, alignment = fields
        else:
            _, _, position, vaddr, _, file_bytes, memory_bytes, alignment = fields
        need(file_bytes <= memory_bytes and position <= length and file_bytes <= length - position,
             "ELF load segment bounds are invalid")
        need(alignment == 0 or alignment & (alignment - 1) == 0, "ELF load alignment is not a power of two")
        need(alignment < 2 or (position - vaddr) % alignment == 0, "ELF load offset and address disagree")
        alignments.append(alignment)
    need(bool(alignments), "ELF has no loadable segment")
    return min(alignments), len(alignments)


def stored_payload_offset(source, entry, directory_offset):
    need(0 <= entry.header_offset <= directory_offset - ZIP_LOCAL.size,
         "native ZIP local header lies outside the payload")
    source.seek(entry.header_offset)
    signature, _, flags, method, _, _, crc, packed, unpacked, name_len, extra_len = ZIP_LOCAL.unpack(
        source.read(ZIP_LOCAL.size))
    payload = entry.header_offset + ZIP_LOCAL.size + name_len + extra_len
    need(signature == b"PK\x03\x04" and flags == entry.flag_bits and method == entry.compress_type
         and name_len == len(entry.filename)
         and payload + entry.file_size <= directory_offset and entry.compress_size == entry.file_size,
         "inconsistent stored ZIP local header or payload bounds")
    if not flags & 8:
        need((crc, packed, unpacked) == (entry.CRC, entry.compress_size, entry.file_size),
             "inconsistent stored ZIP local size or CRC")
    # Canonical native names are ASCII. ZipFile.open subsequently checks
    # local-versus-central name and overlap; content streaming checks CRC.
    return payload


def list_native_libraries(archive, count, offset, source=None):
    infos = archive.infolist()
    need(len(infos) == count and archive.start_dir == offset, "inconsistent APK central directory")
    names = set()
    native = []
    folded_native = set()
    expanded_bytes = 0
    for entry in infos:
        name = entry.filename
        need(entry.orig_filename == name and name not in names, "duplicate or ambiguous ZIP entry")
        names.add(name)
        parts = PurePosixPath(name.replace("\\", "/")).parts
        # Only report exact lib/<ABI>/<file>.so entries. Native-looking aliases are
        # rejected rather than treated as meaningful inventories or silently guessed.
        if not parts or parts[0].casefold() != "lib" or not name.casefold().endswith(".so"):
            continue
        match = SO_ENTRY.fullmatch(name)
        need(bool(match) and name.casefold() not in folded_native, "duplicate or noncanonical APK native-library path")
        folded_native.add(name.casefold())
        mode = (entry.external_attr >> 16) & 0xFFFF
        need(not entry.is_dir() and stat.S_IFMT(mode) in (0, stat.S_IFREG)
             and not (entry.flag_bits & 1)
             and entry.compress_type in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)
             and 0 < entry.file_size <= NATIVE_FILE_CAP and 0 < entry.compress_size <= APK_CAP,
             "unsupported native-library entry type or size")
        expanded_bytes += entry.file_size
        need(len(native) < NATIVE_ENTRY_CAP and expanded_bytes <= NATIVE_TOTAL_CAP,
             "native-library entry count or total expanded size exceeds limit")
        native.append((entry, match[1]))
    need("AndroidManifest.xml" in names, "APK lacks the expected manifest entry")

    records = []
    for entry, abi in sorted(native, key=lambda item: item[0].filename):
        prefix = None if source is None else bytearray()
        payload = (stored_payload_offset(source, entry, offset)
                   if source is not None and entry.compress_type == zipfile.ZIP_STORED else None)
        with archive.open(entry, "r") as content:
            digest = exact_digest(content, entry.file_size, prefix)
        record = {"entry": entry.filename, "abi": abi, "sizeBytes": entry.file_size, "sha256": digest}
        if prefix is not None:
            min_alignment, load_count = elf_load_alignment(prefix, entry.file_size, abi)
            record["alignment16KiB"] = {
                "elfLoadSegments": load_count,
                "minimumElfLoadAlignmentBytes": min_alignment,
                "elfStatus": "PASS" if min_alignment >= PAGE_16K else "FAIL",
                "storedZipPayloadOffset": payload,
                "storedZipStatus": ("NOT APPLICABLE" if payload is None else
                                    "FAIL" if payload % PAGE_16K else "PASS"),
            }
        records.append(record)
    return records, expanded_bytes


def inventory(apk, source_commit, receipt_path, check_16k=False):
    need(isinstance(source_commit, str) and GIT_SHA.fullmatch(source_commit),
         "expected source commit must be lowercase 40-character Git hex")
    need(APK_NAME.fullmatch(apk.name), "expected an ordinary .apk filename")
    receipt, receipt_digest = read_receipt(receipt_path, source_commit)
    before = ordinary_file(apk, APK_CAP)
    expected = identity(before)
    need(before.st_size == receipt["sizeBytes"], "APK length does not match the receipt")
    with apk.open("rb") as source:
        need(identity(os.fstat(source.fileno())) == expected, "APK was replaced before reading")
        digest = exact_digest(source, before.st_size)
        need(digest == receipt["sha256"], "APK SHA-256 does not match the receipt")
        count, offset = preflight_zip(source, before.st_size)
        with zipfile.ZipFile(source, "r") as archive:
            libraries, expanded = list_native_libraries(archive, count, offset, source if check_16k else None)
        need(identity(os.fstat(source.fileno())) == expected, "APK changed during inspection")
    need(identity(ordinary_file(apk, APK_CAP)) == expected, "APK changed during inspection")

    # Evidence copies are sometimes renamed; the full SHA/size pair, not the filename,
    # binds those bytes to a matching supplied source receipt.
    report = {
        "schemaVersion": 1,
        "status": "INVENTORIED",
        "scope": "packaged APK lib/<ABI>/*.so content bytes only",
        "apk": apk.name,
        "sourceCommit": source_commit,
        "sha256": digest,
        "sizeBytes": before.st_size,
        "receipt": {"apkName": receipt["apk"], "sha256": receipt_digest,
                    "binding": "MATCHED SUPPLIED RECEIPT",
                    "authenticity": "NOT VERIFIED"},
        "nativeLibraryCount": len(libraries),
        "nativeLibraryBytes": expanded,
        "countsByAbi": dict(sorted(Counter(item["abi"] for item in libraries).items())),
        "nativeLibraries": libraries,
        "attribution": "NOT VERIFIED",
        "signature": "NOT VERIFIED",
        "licenseCompliance": "NOT VERIFIED",
        "nativeAcceptance": "NOT RUN",
    }
    if check_16k:
        failed = any("FAIL" in (item["alignment16KiB"]["elfStatus"], item["alignment16KiB"]["storedZipStatus"])
                     for item in libraries)
        report["alignment16KiB"] = {
            "status": "NOT APPLICABLE" if not libraries else "FAIL" if failed else "PASS",
            "scope": "ELF LOAD headers and stored native ZIP offsets only; not full SDK zipalign or device acceptance",
            "pageBytes": PAGE_16K,
        }
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("--apk-evidence", type=Path, required=True, help="receipt from the unsigned Android inspector")
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--check-16k", action="store_true",
                        help="also check static ELF LOAD and stored native ZIP 16 KiB alignment (not device acceptance)")
    args = parser.parse_args()
    try:
        result = inventory(args.apk, args.source_commit, args.apk_evidence, check_16k=args.check_16k)
    except (OSError, ValueError, RuntimeError, EOFError, struct.error, zipfile.BadZipFile, zlib.error) as error:
        reason = str(error) if isinstance(error, InventoryError) else "missing, malformed, or unreadable APK evidence"
        print(json.dumps({"status": "BLOCKED", "reason": reason}, sort_keys=True))
        return 2
    print(json.dumps(result, indent=2, sort_keys=True))
    return 1 if result.get("alignment16KiB", {}).get("status") == "FAIL" else 0


if __name__ == "__main__":
    raise SystemExit(main())
