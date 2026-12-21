# Pre-signing artifact inventory

This offline inventory reports length and SHA-256 for the exact MSI, Corporate
Portable ZIP, and Android APK files supplied for one target Git revision. It
does not build or sign anything. Use a stable local directory with no concurrent
writes; keep its paths, raw receipts, and output private.

Run `python3 tools/validation-runs/inventory-pre-signing-candidate.py <plan.json>`.
For example, the input plan contains:

```json
{
  "schemaVersion": 1,
  "sourceCommit": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "artifacts": {
    "windows-msi": {"path": "artifacts/PaRuX.msi", "receipt": "receipts/desktop.json"},
    "corporate-portable": {"path": "artifacts/PaRuX-Corporate.zip", "receipt": "receipts/corporate.json"},
    "android-apk": {"path": "artifacts/PaRuX.apk", "receipt": "receipts/unsigned-apk.json"}
  }
}
```

All paths are case-exact, forward-slash relative paths under the plan directory
using basic Latin file characters, with no symlinks, reparse points, or reused
inputs. Do not list installer copies, split parts, or optional variants in this
three-distribution inventory. If multiple distributions claim the same path,
physical input, or artifact bytes, every observed affected distribution loses
receipt credit, including the first one read. Unrelated receipts keep their own
result. Reports go to stdout; the script never edits inputs.
After rehashing the bounded candidate plan and producer receipts, the helper
makes a final pass over resolved paths and metadata for every input, including
the plan. An observed change blocks matching for the affected artifact or
receipt; a changed plan makes the run invalid. Large artifacts are hashed a
second time only with `--rehash-artifacts`. Neither mode is an atomic snapshot:
keep the directory quiescent and remeasure before signing if anything may have
changed.

The Android receipt can be the existing local
[`inspect-unsigned-android-apk.py`](inspect-unsigned-android-apk.py) output. For
all three distributions the helper also accepts a supplied producer receipt
with exactly `schemaVersion: 1`, `kind` (the distribution key), `fileName`
(exact artifact basename), `sourceCommit`, `sizeBytes` (integer), and
`sha256` (64 lowercase hex characters). Use a receipt recorded by the trusted
producer at build time, not one created from a hash after losing build
provenance. A loose MSI checksum file or an internal Corporate payload manifest
alone is not a receipt binding the complete unsigned artifact to source.
Absent or stale receipts remain blockers.

Exit 0 means only that supplied receipt tuples are internally consistent with
current bytes and the owner-declared source revision. Exit 1 means missing or
mismatched evidence; exit 2 means invalid plan. No exit code verifies receipt
authenticity, source provenance, format, signatures, or native acceptance.
Do not use the report as a release-readiness input or as a substitute for
[`verify-release-assets.ps1`](../../scripts/verify-release-assets.ps1). When
signing changes file bytes, measure the signed artifacts again and use the
separate post-signing verification.

## Produce new receipts on the authorized build host

On Windows, start from an exact, clean checkout and keep it unchanged during
the build. The unsigned MSI and Corporate builders share a machine-wide
guard; a second guarded launch fails before touching candidate output.
Wait for the first builder to finish and retry. The guard covers the two
unsigned entrypoints, not ordinary builds, external packagers or tool
processes that may survive a forcibly terminated build. Keep those separate
and inspect any interrupted output before rerunning. Pass the exact full commit:

```powershell
$commit = git rev-parse --verify HEAD
./scripts/build-msi.ps1 -UnsignedCandidateSourceCommit $commit
./scripts/build-corporate-lite.ps1 -UnsignedCandidateSourceCommit $commit -Fetch -RequireReranker
```

The MSI command still requires the operator's separate explicit WiX v7
EULA/OSMF acceptance. It refuses Release, signing-release, SkipPublish and
NoRedist switches in this lane. It does not read first-party signing-key
configuration, invoke signing, or create a release update envelope.
Corporate builds fresh, revalidates the finished ZIP, and runs its existing
native smoke only if separately requested. The Corporate shell leaves its
first-party binaries unsigned in candidate mode. Both paths still validate
vendor-provided payloads as applicable; “unsigned candidate” does not mean
removing existing third-party signatures.

Look for `*.pre-signing-receipt.json` beside each package under
`artifacts/pre-signing/msi` and `artifacts/pre-signing/corporate` (or
`corporate-low-memory`). Save/move existing completed candidates out of these
build locations before rebuilding. A failure is not a valid new receipt.
These producer receipts bind bytes to the declared clean source checkout;
they are not authenticated and do not replace clean-Windows lifecycle,
Corporate acceptance, licenses, signing or post-signing verification.

## Prepare the Windows-only path map from completed build outputs

Use a private plan directory containing the two selected packages (these may be
in subdirectories). Keep the exact existing `.pre-signing-receipt.json`
beside each package. Use explicit relative paths to the two outputs; do not
substitute whichever file is newest. In PowerShell 7 or later:

```powershell
$draft = python tools/validation-runs/prepare-windows-candidate-plan.py --root $privateDirectory --expected-source-commit $reviewedCommit --msi $relativeMsi --corporate $relativeCorporateZip
if ($LASTEXITCODE -ne 0) { throw 'The Windows candidate draft was refused.' }
# Choose an unused file name in the exact directory supplied as --root.
$draft | Out-File -LiteralPath (Join-Path $privateDirectory 'candidate-windows.json') -Encoding utf8 -NoClobber -Width 4096 -ErrorAction Stop
```

The command only observes ordinary local path metadata and bounded producer
receipts; packages are not opened or hashed. It emits the existing schema 1
draft only if both adjacent receipts bind their selected distribution, exact
artifact basename, file size and independently reviewed source commit. The
draft is not a test result. Inputs can change after preparation; run the
existing inventory or scoped
[Windows package evidence collector](WINDOWS-PACKAGE-EVIDENCE.md) on this exact
plan to rehash the artifact bytes. The Android slot is intentionally absent:
the full three-distribution inventory still cannot pass. This does not start
a build or native test, install, sign, publish, or verify trust.

### Actual 4 December checkpoint: Android artifact only

At `05da06c124c464c7b28f26071d945e1490fffc60` the exact unsigned technical
APK (4,644,433 bytes, SHA-256
`64b518e41555e5ebdba4b9279bfee3d97891acb316740a56a0eca9230e3b045e`)
matched its supplied file receipt. The overall inventory was **BLOCKED**
(exit 1), separately identifying each missing Windows MSI and Corporate
Portable ZIP input at that revision. Result JSON SHA-256:
`370dd87f4c969cc50ab5c200d08d277b6055ab46f651898a283dace10a06beea`.
This is an actual byte check for an Android development artifact,
not a candidate inventory, signatures, device verification, or release
readiness. No dummy artifacts were supplied for either missing distribution.
