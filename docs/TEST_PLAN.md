> **Reference, not a plan.** The only plan and the current status are in [PARUX_EXECUTION_PLAN.md](../PARUX_EXECUTION_PLAN.md); where this file disagrees, the plan wins. This file is kept as dated detail and history.

# Current release validation plan

The [traceability matrix](REQUIREMENTS_TRACEABILITY_MATRIX.md) owns requirements and evidence
mapping. The [evidence ledger](release-evidence.json) stays unfrozen until all required, distinct
checks have been mapped. A Linux or emulator pass does not replace a native or hardware check.

| Lane | Run on | Required acceptance evidence |
|---|---|---|
| Core and critical managed logic | Authorized Linux for portable checks; Windows for the final suite | Fresh Release build, explicit selection/discovery parity, failing and skipped outcomes retained, TRX + exact source; current critical branch target is at least 90% |
| Installed desktop UI | Interactive Windows on the candidate package | FlaUI, keyboard and focus, UI Automation, scaling 100/125/150% plus TV/touch/controller, suspend/resume and long operations; reproduce failures on matching source and scope |
| MSI lifecycle | Separate authorized disposable Windows environments for clean and upgrade cases | Exact MSI SHA-256 and same-source reports for install, launch, upgrade, downgrade refusal, uninstall and reinstall where required; no unreviewed elevation or installed-user-data changes |
| Corporate Portable | Clean non-admin Windows with the exact CPU-capable model-bearing archive, then 8/16 GB physical lanes | Offline boot, timeout/retry, memory reclaim, local RAG, restricted policy, disk-full recovery, relocation, Unicode/read-only access, network interrupted and no unauthorized transfer |
| Local/runtime AI | Supported CPU and GPU configurations | Live model startup/fallback, streaming/Stop, recovery, RAG citations, native desktop voice, coding approval and user-approved automation of a disposable fixture |
| Connected/cloud AI | Authorized test accounts and approved connections only | Trusted provider consent and revocation, real network behavior, permitted reads/writes and no cross-account disclosure; no production data |
| Gaming and Console | Physical Windows, real Playnite and Aniki, multiple display/controller types | Desktop/Console/TV focus and return, HDR/restoration and eGPU reconnect, authorized game store/launcher behavior, exercise save/mod rollback using disposable copies |
| Gaming performance | Reference ONEXPLAYER/RTX 5080 OCuLink and representative additional hosts | At least five matching measured in-game A/B pairs, exact artifact/source and frame scope, strict FPS loss below 2%; separately measure startup, idle CPU/RAM, VRAM, inference and soak |
| Android | Offline Gradle for build/unit; paired physical device for acceptance | Candidate APK identity and unsigned status, installed functional sessions/restart/recovery, media and pairing against exact Core, negative reconnect tests |
| Security and package integrity | Exact disposable source/artifact and then authorized Windows/Android | Secrets/log review, supplied dependencies and SBOM across each artifact, explicit privilege/data isolation and verified defensive behavior, no signed-release certification before signing |

## Existing runners

- The [Android Maven advisory procedure](../tools/validation-runs/ANDROID-MAVEN-OSV.md)
  compares the exact resolved runtime graph to one complete public advisory
  response. Device, packaging and the remaining artifact supply-chain lanes stay separate.

- [Main local Windows verification](../tools/validation-runs/verify-main-local.ps1) has explicit full,
  AppContainer smoke and UI switches. For exact-source evidence pass
  `-ExactSourceCommit <full-sha>` on an isolated Windows test checkout. It refuses dirty tracked or
  untracked source before and after validation and records that proof in the summary. A run without
  this flag is diagnostic. The script is not a hardware or packaging acceptance proxy.
- [Pre-signing artifact inventory](../tools/validation-runs/PRE-SIGNING-INVENTORY.md) checks the supplied
  exact bytes and receipts; the [Windows package report collector](../tools/validation-runs/WINDOWS-PACKAGE-EVIDENCE.md) joins separate reported lifecycle lanes without running them. Neither certifies provenance or native behavior by itself.
- The [strict Corporate package command](../tools/validation-runs/CORPORATE-PACKAGE-LOCAL.md) binds the ZIP and source hash on an explicitly authorized clean disposable Windows x64 profile. It checks the required evidence receipt; MSI, physical gaming, signing and other native lanes stay separate.
- The [opt-in Windows PCM fixture](../tools/PaRuX.WinRtSpeechAcceptance/README.md) checks native drain,
  cancellation and a fresh turn without claiming synthesis, actual audibility, or first-audio latency.
- [Physical acceptance procedures](validation/PHYSICAL_PC_ACCEPTANCE.md) contain the user-approved
  fixture workflows; actions against real accounts and actual registered integrations require separate authority.
- [Release readiness](RELEASE_READINESS.md) reports current gates; [QA evidence](QA_EVIDENCE.md) contains
  dated reference-PC history, not proof for a subsequent revision.

### Portable game abrupt-exit fixture

Run against an exact clean checkout in an authorized disposable test profile.
It requires the trusted project .NET SDK and more than 256 MiB available on
the temporary test volume. It builds/tests only fixture data: the two test
rows terminate their own spawned test process, never a live PaRuX instance.
They compare state before and after the folder rename and library write, and
verify read-only inspection and unchanged fixture bytes. On Windows in a
dedicated PowerShell session, execute this block from the repository root:

```powershell
$env:PARUX_PORTABLE_INSTALL_TEST_DOTNET = (Get-Command dotnet -CommandType Application).Source
$env:PARUX_RUN_PORTABLE_INSTALL_PROCESS_TESTS = '1'
try {
  dotnet test tests/PaRuX.Server.Tests -c Release --filter 'FullyQualifiedName~PortableGameInstallProcessRestartTests.Kill_owned_install_host_and_inspect_exact_restart_boundary_without_repair' --logger 'trx;LogFileName=portable-process-restart.trx'
  if ($LASTEXITCODE -ne 0) { throw "Portable restart fixture failed." }
} finally {
  Remove-Item Env:PARUX_RUN_PORTABLE_INSTALL_PROCESS_TESTS,Env:PARUX_PORTABLE_INSTALL_TEST_DOTNET -ErrorAction SilentlyContinue
}
```

A passing Linux run does not prove this Windows lane. An actual power loss,
physical game execution, and desktop Downloads interaction are separate
scenarios; do not run this opt-in against real app/profile data.

Record PASS, FAIL, NOT RUN, BLOCKED or reasoned NOT APPLICABLE separately, with exact source and
artifact identity. Capture actionable warnings, use sanitized evidence, and do not loosen assertions
to turn a failure into a pass. Anything not executed stays NOT RUN or BLOCKED.

See [competitive acceptance references](validation/COMPETITIVE_ACCEPTANCE_2026-12-03.md)
for vendor-documented comparison scenarios. These are not measured results or new release gates.

### Execution truthfulness and offline environment

Run broad validation only with approved, enforced egress controls. Tool
opt-outs reduce startup networking but are not containment. If unexpected
network activity is blocked, retain the interrupted record separately and
do not publish coverage or suite success from that run. A targeted
in-process assertion executed without external interfaces is a different
result from a source-bound VSTest receipt.

A benchmark gated by an absent opt-in must be explicitly reported as
skipped or NOT RUN, never as a fast successful test. Preserve each required
workload case in the test inventory. A missing configured fixture is a
failure or a stated blocker, not an accepted empty path.
