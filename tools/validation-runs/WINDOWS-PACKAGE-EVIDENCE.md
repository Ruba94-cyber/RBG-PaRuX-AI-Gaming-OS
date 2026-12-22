# Collect the Windows package check reports offline

Use each existing harness on its separately authorized Windows host. The
clean MSI case and the upgrade/downgrade case require separate disposable
snapshots and operator opt-in. The Corporate synthetic-package run uses its
own approved offline setup. Do not run the interactive development suite
or these installer scenarios as part of the collection command.

Both native package runners verify the Windows guest/host and PowerShell
architecture before starting. Use AMD64 Windows and native x64 PowerShell;
variable declarations alone are not accepted.

Copy only the structured run summaries into a private, stable evidence
directory beside the [pre-signing candidate plan](PRE-SIGNING-INVENTORY.md).
Keep raw logs local. From any machine with Python 3:

```text
python tools/validation-runs/collect-windows-package-evidence.py candidate.json --expected-source-commit <reviewed-source-sha> --msi-clean reports/clean.json --msi-upgrade reports/upgrade.json --corporate reports/corporate.json --previous-msi-sha256 <trusted-previous-hash> --previous-msi-size-bytes <trusted-previous-byte-count>
```

Supply the independently reviewed full lowercase source commit with
`--expected-source-commit` when freezing a candidate. A different declared
commit blocks collection before reading artifacts or reports, including in
scoped mode. The check binds the supplied declaration; it does not authenticate
the commit, the build environment, or the artifacts.

The collector reads the exact Windows candidate packages and their producer
receipts referenced by the plan. It checks the two MSI lifecycle summaries
independently and matches both to the current installer bytes. The upgrade
summary must also match a distinct previously accepted installer identity.
Before that lane starts, the runner opens both MSI databases
[read-only](https://learn.microsoft.com/windows/win32/api/msiquery/nf-msiquery-msiopendatabasew)
and requires a matching UpgradeCode and a strictly newer, three-part
[candidate ProductVersion](https://learn.microsoft.com/windows/win32/msi/productversion).
An equal-version rebuild is a separate install diagnostic, not upgrade/downgrade
evidence. The runner records observed versions and the shared family in
`upgradePair`. The current evidence consumers require schema 5 and validate
the declared pair. Schema 4 lacked run identity/time binding; earlier
summaries are historical. The clean lane explicitly records a null pair.

The migration from the historical
[PaRuX 4.10.0](https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases/tag/v4.10.0)
installer is still open in the execution plan. Its published asset was
`PaRuX-4.10.0-win-x64.msi`, 966209536 bytes, SHA-256
`96fe09b88d5f8849d36d999f1bb956b838469e0391630b9905240b5881b54a3a`.
The [5.0.0 release notes](https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases/tag/v5.0.0)
supersede 4.10.0 as a publication, but mark that earlier native migration
NOT RUN.
For this exact historical comparison, either offline evidence tool accepts
`--msi-baseline v4.10.0` instead of its explicit previous digest and size flags.
The flag checks the receipt's reported bytes and previous ProductVersion; it does
not download, authenticate, install or accept the historical MSI. Publication alone does not mark an installer as an accepted
native baseline. When freezing a newer candidate, check the latest public
release, record the separately accepted installer identity for the intended
lane, and verify the local bytes and publisher under the operator's policy.
A candidate still on 4.10.0 cannot prove the historical migration. On a shared interactive Windows desktop, coordinate
and serialize FlaUI use with any other development session first.
Use MSI evidence version 5 from the updated harness. Both runs must report
`rebootCheck: PASS`: a [Windows Installer restart result](https://learn.microsoft.com/en-us/windows/win32/msi/error-codes) (3010 or 1641)
stops the lane and is not credited as completed install, upgrade, downgrade
or uninstall. The harness does not resume a run after reboot; keep this
evidence and investigate the restart requirement on the disposable host.
Version 2 reports also lack this reboot check.
The current runner rechecks the relevant MSI's length and SHA-256 immediately
before each install, downgrade attempt or uninstall, then checks the inputs
again at the end. Use stable local copies; a point-in-time check does not
hold the package path open while Windows Installer runs.
Installed payload evidence checks parent directories before observing each
leaf. Observed linked, offline or recall-required ancestors and leaves
cannot prove an ordinary installed payload; the missing-CLI probe uses the
same metadata rules for its parents. This does not acquire a directory lease
or prove files cannot change between observations.
The current harness checks the same named MSI-owned payload slots after
uninstall as after install, including license and third-party notices. An
occupied slot fails the check; unrelated directories and the user-state
sentinel are not treated as package residue. Older schema-5 summaries remain
readable but do not show that the stronger post-uninstall check ran.
The cross-platform synthetic check is `pwsh -NoProfile -File tools/validation-runs/test-msi-payload-evidence.ps1`.
The current native runner also reads the exact candidate/baseline ProductCodes
from the same held inputs that supply the artifact digests. It checks Windows
Installer registration for only those codes before mutation, after install
or upgrade, after the rejected downgrade, after opt-in repair and after
uninstall. Only a scoped installed or unknown observation can satisfy the
expected state. Advertised, other-user and unavailable results cannot certify
this check; the report names the observed stage without retaining ProductCodes.
An older summary without `productRegistration` has no such observation.
This is not a census of other users or of unrelated MSI products. The check is
read-only and is not part of `-InspectUpgradePair` or `-PinsOnly`.

The Corporate summary must match both the candidate ZIP and source commit
explicitly confirm exact-artifact verification, and include the observed
recovery, Unicode, read-only and low-memory stages. An unsupported or unbound
summary cannot count as a pass.

When collecting a run produced by
[the strict Windows wrapper](CORPORATE-PACKAGE-LOCAL.md), also pass
`--corporate-lane-receipt reports/corporate-package-lane.json`. The collector
then requires the wrapper to identify the same ZIP, source commit, run, stage
results and SHA-256 of the unmodified summary supplied through `--corporate`.
The wrapper declares `prerequisites.json`. To check the exact bytes of
the diagnostic inventory as well, pass
`--corporate-prerequisites reports/prerequisites.json` with both the
summary and wrapper flags. The updated wrapper binds the bytes by SHA-256;
the collector also checks the declared native Windows runner and
`NOT RUN` diagnostic scope. Older wrappers without the digest still work
without the optional flag. No result attests the host or marks prerequisite
inventory as a native test pass.
Copy the summary as bytes instead of reformatting its JSON. A supplied receipt
that fails verification blocks a pass; omitting the optional flag is recorded
as `NOT SUPPLIED` and makes no wrapper-consistency claim.
An optional `--corporate-not-before-utc YYYY-MM-DDTHH:MM:SSZ` rejects a
Corporate summary whose declared run time is older than the cutoff. The
MSI summaries now declare their run ID and start/completion in UTC; a
missing, future, out-of-order or inconsistent timestamp is rejected. Two
separate summaries cannot reuse the same MSI run identity. Use
`--msi-not-before-utc YYYY-MM-DDTHH:MM:SSZ` to require both MSI runs to have
started at or after the cutoff, independently of the Corporate cutoff.
Add the same flag to the standalone MSI checker when using it. These are
declared times, not proof of clock accuracy or separate native hosts. No
file name or filesystem modification time substitutes for a run receipt.

To check that the upgrade report names the intended candidate version, add
`--candidate-msi-product-version MAJOR.MINOR.PATCH` to either offline tool.
Use the canonical Windows Installer ProductVersion from the release plan,
without a leading `v`. This option checks the report's declared upgrade
candidate version in addition to the byte identity. It does not inspect an
MSI database, change the clean or Corporate evidence, or start an installer.

### Inspect the pinned upgrade pair before using a disposable Windows VM

Use independently reviewed local file digests and byte counts for both the
candidate and the selected prior installer. From ordinary PowerShell on
Windows AMD64, without requesting elevation:

```powershell
pwsh -NoProfile -File scripts/test-msi.ps1 -InspectUpgradePair `
  -CurrentMsi '<absolute materialized candidate MSI>' `
  -ExpectedCurrentSha256 '<reviewed candidate SHA-256>' -ExpectedCurrentSizeBytes '<candidate bytes>' `
  -PreviousMsi '<absolute materialized baseline MSI>' `
  -ExpectedPreviousSha256 '<reviewed baseline SHA-256>' -ExpectedPreviousSizeBytes '<baseline bytes>'
```

This checks both exact byte identities first and reads only ProductVersion
and UpgradeCode through the same read-only database checker as the authorized
installer harness. Both original files stay open for reading across the two
observations. It does not open a product session, install, repair, start
PaRuX, elevate, or save lifecycle reports. The JSON is stdout only; a matching
pair neither verifies signatures nor qualifies an install (`NOT RUN`).
It refuses mixing with `-DisposableHost` or `-VerifyRepair`.

For a byte-only check on any workstation, append `-PinsOnly`. That mode does
not call the Windows Installer database reader and marks pair validation
`NOT RUN`. Without it, non-Windows can check the same pins but marks the
Windows metadata check `BLOCKED`. Use stable, ordinary local files; a
point-in-time comparison does not lease the files for a later installer run.

### Carry the reviewed MSI input pins into the separately authorized run

A successful read-only inspection does not freeze package files for a later
installer run. On the already-authorized disposable Windows host, opt into
`-PinLifecycleInputs` together with the existing required `-DisposableHost`.
Provide the independently reviewed SHA-256 and exact byte length for the
absolute, materialized candidate path using `-ExpectedCurrentSha256` and
`-ExpectedCurrentSizeBytes`. For an upgrade run also provide the distinct
previous MSI path, SHA-256 and size using `-PreviousMsi`,
`-ExpectedPreviousSha256` and `-ExpectedPreviousSizeBytes`. A clean run must
not have previous MSI pins. Do not mix this mode with `-InspectUpgradePair`
or `-PinsOnly`.

Reviewed lengths and hashes should come from the already reviewed inventory
and prior accepted installer identity, not from measuring an unchecked file
immediately before testing. Both inputs must match before reading upgrade
properties, preparing test state or dispatching an installer command. Every
install, downgrade, repair and uninstall still rechecks the exact expected
bytes and ordinary local path. These checks are point-in-time, not a held
lease while Windows Installer runs. This mode does not bypass host,
elevation, installer, signing or native acceptance requirements. The summary
format and its offline checks do not change.

### Optional missing-CLI repair observation

On an already authorized disposable Windows run, the optional
`scripts/test-msi.ps1 -VerifyRepair` probe produces `repair-observation.json`
alongside that run's `run-summary.json`. To check the two observed reports
offline, add `--repair-report reports/repair-observation.json --repair-lane clean`
to the standalone `check-msi-lifecycle-evidence.py` invocation, with its normal
clean and upgrade report and exact candidate and baseline inputs. Use
`--repair-lane upgrade` if that was the run which performed repair.
The checker requires passing lifecycle consistency and a schema-2 sidecar with
the same full run ID and candidate MSI, valid observed restored-file identity,
and length and SHA-256 of the exact selected lifecycle report. Keep both
original JSON byte streams; reformatting the selected summary breaks the
binding. The checker rereads all three bounded files; it rejects aliases
of the same physical file and a report observed changing while checking.
Schema-1 sidecars lack the summary binding and are not accepted.

The nested `repairObservation` result checks the consistency of those supplied
declarations, not Windows execution, installer authenticity, or the restored
file itself. It is not a schema-5 repair gate or release collector input.
Without the explicit sidecar and lane flags there is no repair result.

For an explicit second content measurement, add
`--rehash-candidate-artifacts`. The collector rereads each Windows candidate
used by a supplied, initially bound lane once: clean and upgrade share the
same MSI read, and the Corporate ZIP has its own read. Android is not reread.
An observed package mismatch rejects only the lanes using that package.
The report records `candidateArtifactRecheck` as `CONTENT HASH` for a requested
pass with bound lanes, `NOT RUN` if no such lane is available, or `METADATA ONLY`
by default. This is a measurement method, not a verdict. Keep the input
directory stable even in the more expensive mode; the rechecks are not atomic.

The redacted output includes `reportSha256` for each checked report and
`corporateWrapperSha256` when the optional receipt is matched. Keep the
original bytes with the collection record rather than reformatting the JSON.
A report observed changing before collection finishes is rejected for its
lane; its digest is no longer credited. These checks do not freeze the input
directory as an atomic snapshot, so keep it stable during collection.

With no report flags, all lanes stay NOT RUN. A supplied report that cannot
be read, does not match, or has missing required results cannot pass.
Exit 0 means only that the three supplied Windows package reports match the
candidate and their declared lanes; exit 1 means a report is missing,
blocked or inconsistent; exit 2 means the candidate plan or arguments are
invalid. The collector does not authenticate a supplied receipt, prove
clean or independent machines, certify clean-host Corporate acceptance,
run Windows UI or physical gaming tests, or establish overall readiness.
It emits only redacted summaries to stdout. It never elevates, installs,
launches, signs, deletes or copies packages.
