#!/usr/bin/env python3
"""Score paired offline ASR transcripts on an unchanged, locally reviewed Italian/English corpus."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import sys
import unicodedata

SHA256 = re.compile(r"[a-f0-9]{64}\Z")
IDENTIFIER = re.compile(r"[a-z0-9][a-z0-9-]{0,47}\Z")
PART = re.compile(r"[A-Za-z0-9_][A-Za-z0-9_.-]{0,95}\Z")
LANGUAGES = ("it", "en")
MAX_MANIFEST = 128 * 1024
MAX_AUDIO = 16 * 1024 * 1024
MAX_TEXT = 16 * 1024
MAX_WORDS = 256


def unique_fields(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("ambiguous input")
        result[key] = value
    return result


def fields(obj, *names):
    if not isinstance(obj, dict) or set(obj) != set(names):
        raise ValueError("unexpected evidence fields")


def token(value, pattern):
    if not isinstance(value, str) or not pattern.fullmatch(value):
        raise ValueError("invalid evidence identifier")
    return value


def pin(record):
    fields(record, "file", "sha256")
    name = record["file"]
    if not isinstance(name, str) or len(name) > 400 or not all(PART.fullmatch(p) for p in name.split("/")):
        raise ValueError("invalid relative evidence name")
    token(record["sha256"], SHA256)
    return record


def read_pin(root, record, limit, keep=False):
    record = pin(record)
    path = root.joinpath(*record["file"].split("/"))
    resolved = path.resolve(strict=True)
    if resolved != path or not resolved.is_file():
        raise ValueError("evidence must be a regular non-linked file within the selected root")
    digest = hashlib.sha256()
    data = bytearray()
    consumed = 0
    with resolved.open("rb") as stream:
        while block := stream.read(min(1024 * 1024, limit + 1 - consumed)):
            consumed += len(block)
            if consumed > limit:
                raise ValueError("evidence exceeds its byte limit")
            digest.update(block)
            if keep:
                data.extend(block)
    if digest.hexdigest() != record["sha256"]:
        raise ValueError("evidence digest mismatch")
    if consumed == 0 and not keep:
        raise ValueError("empty audio evidence")
    return data


def prepare(root, manifest):
    fields(manifest, "baseline", "candidate", "conditionsSha256", "cases")
    conditions = token(manifest["conditionsSha256"], SHA256)
    engines = {}
    for role in ("baseline", "candidate"):
        engine = manifest[role]
        fields(engine, "id", "runtimeSha256", "modelSha256", "configSha256")
        token(engine["id"], IDENTIFIER)
        token(engine["runtimeSha256"], SHA256)
        token(engine["modelSha256"], SHA256)
        token(engine["configSha256"], SHA256)
        engines[role] = engine
    if engines["baseline"]["id"] == engines["candidate"]["id"]:
        raise ValueError("distinct trial identifiers are required")
    rows = manifest["cases"]
    if not isinstance(rows, list) or not 2 <= len(rows) <= 64:
        raise ValueError("invalid corpus size")
    scope, seen_ids, seen_audio, seen_languages = [], set(), set(), set()
    for row in rows:
        fields(row, "id", "language", "audio", "reference", "outputs")
        identifier = token(row["id"], IDENTIFIER)
        language = row["language"]
        if language not in LANGUAGES or identifier in seen_ids:
            raise ValueError("unknown language or repeated case")
        audio_pin = pin(row["audio"])
        if audio_pin["sha256"] in seen_audio:
            raise ValueError("the same recording cannot count twice")
        seen_ids.add(identifier)
        seen_audio.add(audio_pin["sha256"])
        seen_languages.add(language)
        read_pin(root, audio_pin, MAX_AUDIO)
        reference = words(read_pin(root, row["reference"], MAX_TEXT, keep=True))
        if not reference:
            raise ValueError("the reference is empty")
        scope.append(({"id": identifier, "language": language, "audioSha256": audio_pin["sha256"],
                       "referenceSha256": row["reference"]["sha256"]}, reference))
    if seen_languages != set(LANGUAGES):
        raise ValueError("paired Italian and English audio is required")
    frozen = {"normalization": "parux-asr-wer-v1", "unicodeDataVersion": unicodedata.unidata_version,
              "conditionsSha256": conditions, **engines, "cases": [entry for entry, _ in scope]}
    encoded = json.dumps(frozen, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode("ascii")
    return hashlib.sha256(encoded).hexdigest(), scope


def words(data):
    value = unicodedata.normalize("NFC", data.decode("utf-8-sig").replace("’", "'").casefold())
    if any(unicodedata.category(c).startswith("C") and c not in "\r\n\t" for c in value):
        raise ValueError("invisible control in transcript")
    # Keep accents and internal apostrophes; separate punctuation and do not infer
    # equivalence between digits and spoken forms. Both engines use this exact rule.
    result = re.findall(r"[^\W_]+(?:'[^\W_]+)*", value)
    if len(result) > MAX_WORDS:
        raise ValueError("clip transcript exceeds the word limit")
    return result


def distance(reference, hypothesis):
    row = list(range(len(hypothesis) + 1))
    for i, original in enumerate(reference, 1):
        next_row = [i]
        for j, actual in enumerate(hypothesis, 1):
            next_row.append(min(row[j] + 1, next_row[-1] + 1, row[j - 1] + (original != actual)))
        row = next_row
    return row[-1]


def score(root, manifest, scope):
    totals = {lang: {"referenceWords": 0, "baselineEdits": 0, "candidateEdits": 0} for lang in LANGUAGES}
    for row, (entry, reference) in zip(manifest["cases"], scope, strict=True):
        outputs = row["outputs"]
        fields(outputs, "baseline", "candidate")
        totals[entry["language"]]["referenceWords"] += len(reference)
        for role, record in outputs.items():
            fields(record, "status", "transcript")
            if record["status"] != "COMPLETE":
                raise ValueError("incomplete engine result")
            hypothesis = words(read_pin(root, record["transcript"], MAX_TEXT, keep=True))
            totals[entry["language"]][role + "Edits"] += distance(reference, hypothesis)
    totals["overall"] = {key: sum(totals[lang][key] for lang in LANGUAGES) for key in totals["it"]}
    for counts in totals.values():
        for role in ("baseline", "candidate"):
            counts[role + "WerPercent"] = round(100 * counts[role + "Edits"] / counts["referenceWords"], 3)
    return totals


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--evidence-root", type=Path, required=True)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--freeze", action="store_true", help="check and fingerprint input evidence, without scoring")
    action.add_argument("--expected-cohort", help="score only the previously frozen cohort")
    args = parser.parse_args()
    try:
        root = args.evidence_root.resolve(strict=True)
        if not root.is_dir():
            raise ValueError("invalid evidence root")
        with args.manifest.open("rb") as stream:
            raw = stream.read(MAX_MANIFEST + 1)
        if len(raw) > MAX_MANIFEST:
            raise ValueError("manifest is too large")
        manifest = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_fields)
        cohort, scope = prepare(root, manifest)
        report = {"cohortSha256": cohort, "caseCount": len(scope), "nativeValidation": "NOT ATTESTED",
                  "timingAndMemory": "NOT MEASURED"}
        if not args.freeze:
            if cohort != token(args.expected_cohort, SHA256):
                raise ValueError("cohort changed")
            report["wordErrorRate"] = score(root, manifest, scope)
    except (OSError, ValueError, RecursionError, RuntimeError):
        print("ASR score refused: incomplete, changed or invalid paired evidence.", file=sys.stderr)
        return 2
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
