# Strict Corporate package check on a disposable Windows PC

The runner requires an observed AMD64 Windows guest or host running native x64
PowerShell. A detected ARM/WOW process or an unavailable architecture probe
blocks before package extraction or report files. This is a validation-runner
prerequisite, not a change to the installed application's runtime policy.

## Inspect the candidate archive before reserving a disposable PC

From the checkout, use the same bounded archive verification as the Windows
harness without creating report or workspace folders:

```powershell
pwsh -NoProfile -File tests/corporate/measure-corporate-lite.ps1 -InspectArchiveOnly `
  -ZipPath '<absolute materialized local ZIP path>' `
  -ExpectedZipSha256 '<independently reviewed lowercase SHA-256>' `
  -ExpectedSourceCommit '<expected lowercase full source commit>'
```

This works in PowerShell on a workstation without the target runtime. It
requires the explicit local archive and refuses linked/deferred inputs and any
runtime, report, or work-directory options. It hashes the held ZIP, matches
the embedded commit, verifies all declared member sizes and hashes, and
checks the required offline startup bundle. That includes all seven app-local
Visual C++ runtime DLLs beside the desktop App, Core, bundled CPU engine and
the single declared Vulkan engine. The copies of each name must have the same
verified bytes. This detects a missing or diverging packaged copy before a
clean PC test without attesting signatures, loader behavior or the host. It rejects known machine-local
state by member name (including browser/Core bootstrap state, local account
anchors, vault files, and their sidecars). The producer checks the same names
before preparing the candidate's file hashes. This is not a content audit for
arbitrarily renamed files. It does not extract files, run
binaries, install software, write a report, authenticate provenance/signatures,
or establish native acceptance. The redacted JSON is stdout only. A passing
archive may still fail on Windows: keep native acceptance and signing NOT RUN.
Keep the input on stable local storage without concurrent writers.

## Run the native synthetic package lane

Boot a dedicated disposable Windows x64 snapshot into a non-elevated user
session. Set up the intended offline test environment before the run. Review the
existing synthetic Corporate harness, including its hard-kill/restart and
read-only tests, and confirm that you authorize those tests on this host. The
authorization flag is not proof that the PC is clean or network-isolated.
Do not use a personal or production profile. Local policy must allow both scripts
and the trusted candidate binary; do not change policy, security settings or
drivers to make the check run.

From the trusted PaRuX harness checkout, use 64-bit PowerShell:

```powershell
.\tools\validation-runs\verify-corporate-package-local.ps1 `
  -AuthorizeDisposableCorporateHost `
  -ZipPath 'C:\candidate\PaRuX-Corporate-Lite-Offline-win-x64.zip' `
  -ExpectedZipSha256 '<independently verified lowercase 64-character hash>' `
  -ExpectedSourceCommit '<trusted lowercase full 40-character commit>' `
  -WorkspaceParent 'C:\acceptance-work'
```

Both paths must be plain, absolute paths on a local fixed volume. The workspace
parent must exist and be access-restricted to the disposable operator. Each run
creates and checks new work/report directories with a random name. Their ACLs
are inherited, not proof of isolation. Extracts and read-only tests operate only
in that run; do not use a workspace shared with another writer.
No development SDK or Git checkout resolution is performed; the candidate ZIP
hash and its embedded source identity, not an assumed checkout commit, are
checked.

The wrapper stores a diagnostic prerequisite inventory, child logs, the harness
summary and a normalized `corporate-package-lane.json`. PASS requires the exact
ZIP and embedded commit; one fresh, matching strict summary that explicitly
confirms individual member hashes; and passing hard-kill recovery, Unicode paths, read-only root and low-memory fallback
evidence. A candidate without an observed low-memory stage does not pass this
lane. An older summary that verified only the outer ZIP must be rerun and is
not current acceptance evidence. This does not replace the optional long-PDF test, each MSI lifecycle
snapshot, physical gaming or Android, signing, or independent clean-host
certification. None is marked PASS.

The runtime limit is one hour by default (`-TimeoutSeconds` to adjust). Normal
cleanup is the existing harness's responsibility. On timeout, the wrapper tries
to terminate only its exact PowerShell child. **Package process cleanup is
unconfirmed**: retain the private logs, stop using that disposable host, and
restore its snapshot before retrying. Do not use an unrelated process sweep or
browse private profiles to recover this run. Other failures require reading the
first local error and rechecking candidate identity, permissions and the isolated
environment. Do not publish the raw report folder.

Offline helper checks, with no Windows package/process launch:

```powershell
pwsh -NoProfile -File tools/validation-runs/test-corporate-package-local.ps1
```

The low-memory stage PASS uses the Core runtime status API for notice evidence. It does not verify that the native application displayed either notice; native notice UI acceptance is separate (NOT RUN by this harness).

## Named Corporate synthetic acceptance (native Windows)

Run from a clean checkout in a **non-elevated native Windows AMD64** PowerShell 7.4+ process
with the repository's .NET SDK, locally restored build dependencies and an ordinary, local fixed NTFS temporary
directory. The existing diagnostic runner still applies its shared machine-wide throttling gate,
free-memory threshold and below-normal priority.

```powershell
pwsh -NoProfile -File tools/validation-runs/run-server-tests-throttled.ps1 -Configuration Release -CorporateNamedSynthetic
```

This opt-in lane selects six exact synthetic cases: four required cases and two whose
local fixture support is checked separately. It runs available cases serially at no more
than two CPU cores and one test thread. The build uses `--no-restore` and will fail if the required dependencies are not
already restored. It does not open the installed application, use any real named account, access
actual Corporate documents, start a model, download assets, request elevation, change policy,
or modify production storage. The test data is a temporary package-shaped fixture.

The four required tests cover Windows DPAPI and protected owner-only storage,
the reviewed account lifecycle across a Core restart, the named Operator's held
MiniLM check and revocation, and the configured offline Chat starter check.
The other two cases test refusal of synthetic NTFS Offline-flagged files and links
in the leaf or ancestor; these require existing filesystem and policy support. If a probe
doesn't confirm support, that exact case is **BLOCKED** and other available cases still run;
no UAC/Developer Mode/MDM change is offered and no skip earns a pass. The Offline attribute
fixture is not a real cloud provider or an actual recall.

The named-synthetic summary and logs/TRX stay local under
`.ai/artifacts/corporate-named-synthetic/`; do not commit or share the raw files. Diagnostics
are bound to the exact clean commit and only fresh exact-name pass rows count; successful case
TRX files are identified by their SHA-256 digest. A pass is evidence
for the scoped fixtures on that machine, not a clean installed package, WinUI, connected-socket
attestation, live corporate accounts, managed-device policy, real cloud placeholder, or general
native release acceptance. Without this Windows run those checks remain **NOT RUN**.
