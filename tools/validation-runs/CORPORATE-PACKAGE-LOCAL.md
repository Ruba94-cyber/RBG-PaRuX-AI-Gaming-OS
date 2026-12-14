# Strict Corporate package check on a disposable Windows PC

The runner requires an observed AMD64 Windows guest or host running native x64
PowerShell. A detected ARM/WOW process or an unavailable architecture probe
blocks before package extraction or report files. This is a validation-runner
prerequisite, not a change to the installed application's runtime policy.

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
