# Packaged Android native-library inventory

Run against a stable local APK and the output from
[`inspect-unsigned-android-apk.py`](inspect-unsigned-android-apk.py):

```sh
python3 tools/validation-runs/inventory-android-native-libraries.py app-release-unsigned.apk \
  --apk-evidence unsigned-apk-evidence.json \
  --source-commit <exact-40-character-git-commit>
```

The tool first requires the exact APK SHA-256, length and requested source to
match the existing unsigned PaRuX receipt. A renamed copy of identical bytes is
allowed; both names are recorded. The receipt's own SHA-256 is included for
local reuse, but the receipt, source claim and signature are not authenticated
by this check. Only ordinary local files are accepted; keep them unchanged
during inspection.

It walks the bounded ZIP directory, rejects duplicate entries and unsupported
native members, and reads each canonical `lib/<ABI>/<filename>.so` through the
ZIP stream to hash its uncompressed content. No archive entries are extracted,
loaded or executed; no network, package installation or device is needed. A
legacy single-volume APK up to 256 MiB is supported, with at most 10,000 ZIP
entries, 1,024 native entries, 64 MiB uncompressed per native library, and
256 MiB uncompressed native content in total. Filenames and ABI directories
are inventory labels, not verified ELF type or platform compatibility.

Exit 0 writes deterministic `INVENTORIED` JSON; missing, duplicate, inconsistent
or unreadable evidence returns exit 2 with `BLOCKED` and no library results.
An inventory with no packaged native entries can legitimately contain zero
libraries. This is not an SBOM, provenance check, license determination,
signature verification or native acceptance. Do not infer a Maven coordinate
by matching a similar filename or treat this report as a release gate.

## Static 16 KiB check

Add `--check-16k` to the same receipt-bound command for an opt-in static
check. It preserves the default inventory output when not requested. For the
four packaged PaRuX ABIs, this mode checks little-endian ELF program headers,
all load-segment alignments, and exact stored ZIP payload offsets. Deflated ZIP
members still require compatible ELF, but a stored offset does not apply.
A well-formed but nonaligned file returns exit 1 with per-library FAIL; malformed,
unsupported or unbound evidence returns 2 with BLOCKED. An APK without native
members is NOT APPLICABLE rather than a failure. The check neither extracts nor
executes native code.

Also run the build tools' full `zipalign -c -P 16 -v 4 <apk>` check and exercise
camera/pairing on an authorized device using 16 KiB pages. This local tool
does not replace either, nor prove device acceptance, runtime correctness,
signature identity, or dependency provenance. See
[Android page-size guidance](https://developer.android.com/guide/practices/page-sizes)
and [zipalign](https://developer.android.com/tools/zipalign).
