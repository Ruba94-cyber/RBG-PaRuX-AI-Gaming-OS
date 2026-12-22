# Validation runs (developer tools)

Scripts used on 2026-11-23 to validate the Corporate packages on a real PC. They contain no data of any real file or company: the documents are generated (`tests/corporate/make-*-samples.py`) and anything private (own files, questions about them) is read from local files that are **not** part of the repository.

| Script | Purpose |
|---|---|
| `verify-main-local.ps1` | Windows-only, manual Release x64 WinUI/server build and focused regressions; optional full xUnit, real AppContainer smoke and interactive UI tests; saves local TRX evidence, never creates releases or runs GitHub Actions |
| `start-clean.ps1` | Starts an extracted package with a scrubbed environment (no developer PATH, no DOTNET_*, redirected profile) |
| `idle-test.ps1` | Chat once, then idle for N minutes while sampling the RAM of every PaRuX process (proves the model is released and reloads on demand) |
| `eval_embeddings.py` | Offline retrieval comparison of embedding models (hit@k, MRR) per language pair, plus score calibration |
| `eval_rerankers.py` | Same for cross-encoder rerankers (order quality and sign of the score of the right passage) |
| `calibrate_e5.py` | Score distributions of multilingual-e5-small used to set `RelevanceThreshold` |

`start-clean.ps1` accepts a fresh bounded bootstrap observation only when its
endpoint matches Core's exact numeric IPv4 HTTP origin with an explicit port and
its PID and UTC start time are supplied once under their canonical names. It
does not authenticate the file, check the listener, contact Core, or certify a
clean host. `test-start-clean-evidence.ps1` under PowerShell 7 uses synthetic
receipts and does not start PaRuX.

Environment: `PARUX_WORK` = a working folder containing `pylib` (pip --target install of onnxruntime, tokenizers, numpy, huggingface_hub), `retrieval-eval/passages.json` (written by the opt-in test `Dump_passages_for_offline_retrieval_evaluation`) and `office-samples/questions.json`. Optional `retrieval-eval/private-questions.json` holds questions about files that must not be published.

## Owner handoff: start with one read-only command

From the checkout root, this command prints a metadata-only inventory to the
terminal without launching PaRuX or Playnite, building, installing, downloading,
pairing a phone, or requesting elevation:

```powershell
pwsh -NoProfile -File tools/validation-runs/get-acceptance-prerequisites.ps1 -HardwareProfilePreflight -NativeDpiPreflight
```

Check the Windows, .NET SDK, Playnite Fullscreen and DPI artifact observations
in the result before selecting a validation lane. Adapter class and reported
eGPU link are not game or GPU-performance evidence. Keep any saved output local;
the inventory is not a test result and cannot turn a native `NOT RUN` into a pass.

| When ready | Use |
|---|---|
| Run exact-source Windows build and automated regressions | Use the single opt-in command below. It restores project dependencies and runs the existing full server diagnostic through its throttled runner. Do not start a second validation or run anything else heavy concurrently. |
| Record paired-phone Incognito observations | See [the paired-device procedure](#verify-incognito-on-the-paired-windows-pc-and-android-device). The assessor's `--template` option prints a blank form without opening either client. Complete it only from actual authorized synthetic observations. |
| Exercise real hardware or an installer | Run the owner-authorized native check separately: TV/HDR, Playnite/game/controller, eGPU/FPS, separate clean Corporate PC, or MSI lifecycle. The commands in this handoff do not grant any of those permissions or collect those results. |

## Manual integration acceptance (main)

Only when build/restore and the selected local tests are authorized, run this
from a clean checkout on trusted native Windows x64 with the .NET 10 SDK pinned
in `global.json` and the Windows/WinUI build prerequisites installed. Replace
the placeholder with the full 40-character commit SHA you intend to verify:

```powershell
pwsh -NoProfile -File tools/validation-runs/verify-main-local.ps1 -ExactSourceCommit '<reviewed-commit-sha>' -FullSuite -SandboxSmoke
```

Use native x64 PowerShell on Windows AMD64. The runner uses [Windows process and native OS architecture](https://learn.microsoft.com/en-us/windows/win32/api/wow64apiset/nf-wow64apiset-iswow64process2), not environment variables; unverified architecture, ARM64 and WOW/emulated PowerShell are refused before a run receipt is created. This architecture check does not attest physical hardware or replace the separate native acceptance lanes.

To include FlaUI UI automation, add `-UiSmoke` from a logged-in interactive desktop session. If the current PowerShell process does not report an interactive session, the wrapper refuses this option before creating run evidence or starting any build. The default non-UI run is unaffected. A positive session signal does not tell whether the desktop is unlocked or can receive input. The default run compiles the actual Server test graph and WinUI desktop, then runs a focused regression subset. Test reports are saved under the Git-ignored `artifacts/local-validation/`; never commit, publish or upload customer logs. A failing native AppContainer test remains a failure rather than falling back to an unrestricted process. Real controller, actual Playnite game process, HDR/eGPU performance, clean Corporate PC and release packaging need separate physical acceptance. **Source consolidation on main is not a release certification.** GitHub Actions remain disabled.

Each admitted invocation writes to a new child directory under `-ResultsDirectory`.
A mismatched or unclean `-ExactSourceCommit`, or an unavailable or unclean
`-FullSuite` source, is refused before a report, dependency restore or build.
A diagnostic run with neither option still permits a dirty checkout.
Keep the source checkout unchanged while it runs. `-FullSuite` holds the same
source identity across the wrapper and delegates to `run-server-tests-throttled.ps1` in a separate PowerShell
process using Release/x64; do not start a parallel validation. Its exact-commit
batches retain their own TRX files and the wrapper copies the fresh
`server-throttled-summary.json` into the run directory. Debug and Release/x64
do not reuse each other's reports. The local `run-summary.json` records the
Git commit, tracked-tree cleanliness and per-suite results. A full diagnostic
with skipped rows is `PASS_WITH_SKIPS`, not an all-executed test pass.
Treat an unknown or dirty source as diagnostic evidence only. A passing run means
the **selected** suites passed; skipped tests remain visible in `notExecuted`
and unselected suites are `NOT RUN`. A successful summary is accepted only
when every counted pass or skip has a matching result row in one results
section; counter-only, incomplete and contradictory reports are rejected.
The focused lane also requires a passing
TRX result for each listed regression class, so a partially matched filter
cannot pass silently. The AppContainer smoke requires one passing row for each of the three exact
Windows-only Facts, without skips or substitute results, not just discovery. Physical peripherals, clean Corporate
acceptance, installer lifecycle, Android device checks, and signing are not
covered by this runner. Keep raw TRX reports private.

### Verify exact reviewed candidate selection (BIC-16)

Before testing the actual selection, the existing file-custody and owner-intent
primitives can be exercised independently on native Windows x64 with local NTFS.
Use a clean checkout and its already built Release/x64 server test output:

```powershell
pwsh -NoProfile -File tools/validation-runs/run-native-candidate-custody-prerequisite.ps1 -Run -ExactSourceCommit <full-commit>
```

This runs only four disposable fixtures: held native identity and conflicting
writes/renames, same-metadata wrong bytes, an outstanding writer, and a retired
or cancelled intent while the correct file remains held. No client, Core,
network, inference, production profile or actual Candidate selection is used.
Keep the raw TRX and runner log private. Passing this prerequisite is not
evidence of digest-at-Use, a child open, inference or release readiness.

This is a manual native Windows check, separate from the combined runner and
from the live discovery/benchmark campaign. **Today the candidate-specific
digest-at-Use route is not implemented. Record this check as NOT RUN on that
build; a successful generic local selection or prior download hash does not
count.** Use this checklist only after the reviewed candidate route exists and
the owner authorizes a disposable test profile. Keep AUTO off. Do not use the
working profile, installed personal models or private history.

1. Record the exact reviewed client and Core build revisions, the applicable
   native runner status from [the read-only prerequisite check](get-acceptance-prerequisites.ps1),
   and whether the profile is isolated. Start from a known synthetic baseline selection.
   Use only a reviewed test candidate and private local fixtures. There is no
   need to fetch new files or launch inference for this check.
2. On compatible builds, open Model Hub and use **Use in Chat** for the exact
   reviewed Standard candidate. Confirm that the route reports the matching
   receipt and that reopening the routing preference shows only the intended
   selection. Check ordinary generic local selection separately as a positive
   control; it must not be used to retry a refused reviewed action.
3. Exercise the dedicated acceptance fixtures for wrong reviewed bytes despite
   matching metadata, unconfirmed file or path custody, and a conflicting
   outstanding writer. For each, the reviewed action must refuse and the
   persisted selection must remain unchanged. An unavailable fixture is NOT RUN,
   not an inferred pass.
4. Exercise cancellation and a newer Manual choice while verification is
   pending. A stopped action must not change the stored preference; a delayed
   result must not replace the newer Manual preference or appear as a successful
   selection. Repeat with an older Core lacking the dedicated route: the reviewed
   action must refuse, without sending a generic selection request.
5. Record a separate PASS, FAIL, BLOCKED or NOT RUN for the positive selection,
   generic control, each custody case, cancellation, newer Manual choice and
   older-Core refusal. A status message alone is not evidence that the stored
   preference stayed unchanged. Retain raw evidence only in the isolated local
   profile; report only build revisions, case outcomes and fixed reason codes,
   not file paths, hashes, candidate names, prompts or raw logs. No results
   here establish live GPU speed, promotion, or release readiness.

### Verify interrupted storyboard recovery and narrated montage on Windows

Run this one-command guided check only in an authorized, isolated synthetic
Windows workspace with an already configured supported local image/video
renderer and managed Story encoder. Use the reviewed client and Core
executables and a trusted existing **decoder** `ffmpeg.exe` with sibling
`ffprobe.exe`; that decoder is independent of PaRuX's managed encoder. The
command will not start PaRuX, contact Core, open histories, read credentials,
modify journals, install anything, download models or touch unrelated files.

```powershell
python tools/validation-runs/run-storyboard-recovery.py --windows-client $clientExe --core $coreExe --ffmpeg $trustedFfmpeg --new-fixture-dir $newLocalFixtureDirectory
```

The runner creates a small fictional character PNG and distinct 0.6-second
PCM WAVs within the new directory. Its manual prompts guide two **16:9**
scenes (strongly different red and blue backgrounds, each 1–6 seconds),
individual animation of A then B, closing only Desktop after B's accepted
job is recorded but before attachment, and reopening the same saved Chat.
If a reviewed local diagnostics view exposes B's accepted job ID before the
close, enter it when prompted. The runner compares it to B's final verified
receipt without retaining or printing it; if that ID is unavailable, the
interrupted-recovery evidence remains blocked even if the montage can be
decoded. Keep the existing Core and local renderer running. If the close cancels the
job, the accepted job cannot be identified, the same Core cannot be
confirmed, or the exact completed B cannot be recovered, record `BLOCKED`
or `NOT RUN` rather than retrying. Do not edit the durable media or Chat
journals to manufacture the interrupted state. After recovery, attach A/B's
respective WAVs, move B before A, and run `Check storyboard scene 1` and
`Check storyboard scene 2` **after the reorder** to obtain two distinct Core
JSON receipts. Export using `/character story assemble-narrated`. Confirm
the same output stays attached after reopening and test a different synthetic
Chat for safe recovery refusal.

When asked to inspect, supply read-only local copies of the original A MP4,
the recovered B MP4, their exact one-scene verified JSON receipts in that
post-reorder state, and the final montage MP4. Only use synthetic copies
from this run (each MP4 up to 16 MiB). The checker binds each source's hash,
size and order to the corresponding verified receipt; then it decodes
distinct frame samples, checks B before A, and measures 880 Hz then 440 Hz
plus silence after each short cue. The final normalized H.264/AAC
container and duration cannot substitute for these decoded checks. The
offline helper does not read raw model/job logs or authenticate who observed
the workflow, which model served, continuity, or GPU use; the operator
records native workflow and GPU observations separately. A `PASS` content
result alone is not native evidence, nor is a Linux synthetic fixture.

Keep the local fixture and its new `storyboard-observations.json` private.
The report and stdout contain only statuses and exact tool/build hashes,
not paths, source frames, job IDs or prompts. Exit 0 means a complete
operator record plus verified decoded fixture content, **not** release
certification and **not** necessarily a GPU observation. Noninteractive or non-Windows runs report `NOT RUN` without creating files. The combined Windows
validation report does not infer a native result from this check.

### Verify Incognito on the paired Windows PC and Android device

This is a separate physical acceptance check. The combined runner always
reports `pairedIncognitoIsolationNative: "NOT RUN"`; local smoke, endpoint
tests and emulator results cannot update this field. Use the same reviewed
builds, an authorized pair and synthetic prompts only. Keep notes local and
record only outcomes, exact build identifiers and any missing steps.

For an owner-guided run, use this single command in an interactive Windows
terminal with Python 3.11 or later. Supply the real reviewed `PaRuX.exe`
application apphost (not a portable outer launcher), APK installed on the paired
phone, and `PaRuX.Server.exe` apphost. Both Windows apphosts must sit beside
their canonical compiled `.dll`, `.deps.json` and `.runtimeconfig.json` files.
Paths must be on a local fixed drive. The ZIP option is optional; it is opened only after separate
confirmation that this exact export is authorized and synthetic-only. Omit
that option if you cannot authorize/inspect the portable backup.

```powershell
python tools/validation-runs/run-paired-incognito.py --windows-client $clientExe --android-apk $reviewedApk --core $coreExe --receipt $newLocalReceipt --inspect-synthetic-archive $newSyntheticZip
```

The runner hashes the two reviewed Windows apphost stacks and the APK before
the observations, then rechecks those same nine files before writing a v4
receipt. If a reviewed file cannot be re-confirmed, it creates no receipt.
The terminal reports NOT RUN, or a redacted FAIL when the operator reported
a privacy acceptance failure. Keep the files available and unchanged during
the trial. Equal local hashes do not establish what either device installed
or ran, nor do they inventory any other dependencies. Legacy v1–3 receipts
remain readable as historical summaries with apphost/APK digests only; they
are not v4 stack evidence.
Use the six initial synthetic markers only in the indicated turns. After both
clients restart and the same pair is confirmed, use the two separate ordinary
markers that are then shown, not the earlier ones. The archive inspection still
checks the six initial markers. Append a request that relies on the preceding private turn when
sending a private follow-up. Keep the terminal private: its prompts display
these synthetic markers locally, but the new receipt and standard output
contain metadata only. Do not capture or share the terminal transcript. The
runner cannot confirm what is actually installed, establish a pair, drive
either client, view live history, perform a restart or initiate an export.
An absent marker cannot pass without its ordinary control and both private
turns from that origin. Press `q` to finish with unchecked items marked `NOT RUN`.
A valid result without an authorized archive stays `NOT RUN` or `BLOCKED`.
Exit 0 means only **MANUAL RECORD COMPLETE**, never native certification.
The same procedure can also be followed manually:

1. Enable the ordinary history-sharing mode and verify an ordinary synthetic
   conversation appears on the other client. Test both directions before using
   absence as evidence; an inactive sync path cannot prove isolation.
2. On the phone, send a distinct synthetic prompt in Incognito. In the same
   private chat, continue with a synthetic follow-up that relies on the prior
   turn. Leave the private conversation, refresh ordinary Windows history and
   search, and verify both private turns are absent. Repeat with different
   synthetic content starting on Windows and check Android.
3. Restart both apps, re-establish the same authorized pairing if needed and
   refresh ordinary history and search. Check that the private conversations
   are absent on both the originating and receiving clients. Send new ordinary
   synthetic turns as a positive control in both directions.
4. In a separate authorized synthetic test configuration, verify each client
   refuses private sending when its managed private route is unavailable and
   does not send the prompt through the ordinary route. If this condition or
   the absence of fallback cannot be observed, record `BLOCKED` or `NOT RUN`.
5. Only if the owner separately authorizes export, use Windows **Settings →
   Data → Backup & Restore → Export backup…** in the isolated synthetic test
   profile on the same pair. This is the portable ZIP, not the Markdown chat
   export, an automatic rollback snapshot, or an import. First confirm that
   ordinary synthetic turns from both origins have synced into Windows history;
   the desktop export can use that local copy. Save a separate local test
   archive, and verify in its retained history (the `conversations.db` entry)
   that both ordinary controls are included and every synthetic private turn
   and follow-up from each origin is absent. Inspect only the test archive,
   locally and read-only; there is no need to restore it or share it. A missing
   ordinary control cannot prove absence. If export or inspection is not
   authorized or available, record `BLOCKED` or `NOT RUN`.
6. Mark any observed private history visibility (including in that archive) or
   ordinary fallback on refusal as `FAIL`, even if a positive control is
   missing. If ordinary sync is unavailable, pairing is unconfirmed or any step
   was not exercised, record `BLOCKED` or `NOT RUN`, not a pass. Do not copy
   private message text, pairing codes, endpoints, screenshots, archive paths,
   archives or raw history into the report.

For the optional export step, an offline helper can check the four portable
archive outcomes without opening SQLite manually. In the isolated test profile,
put a different synthetic marker of the form `PARUX-TEST-` followed by 32
uppercase hexadecimal digits in each of the two ordinary control turns and the
two private turns plus their follow-ups. Use random distinct markers and put only
those six markers in a separate local JSON object with fields `ordinaryPhone`,
`ordinaryWindows`, `privatePhone`, `privatePhoneFollowUp`, `privateWindows`,
and `privateWindowsFollowUp`. Do not reuse those markers while editing titles or
sending other turns, and do not point the command at a real history backup.

```powershell
Get-Content -Raw -LiteralPath 'synthetic-incognito-markers.json' | python tools/validation-runs/inspect-synthetic-incognito-archive.py --authorized-synthetic-archive 'synthetic-backup.zip'
```

The helper needs Python with SQLite deserialize support (Python 3.11 or later),
bounds the ZIP at 128 MiB and its root `conversations.db` at 32 MiB, and
reads only the logical title and document rows of that database in memory without
extracting or modifying the archive. Its four fixed fields can be copied into
`portableBackup`; the operator must still record `authorizedPortableExport`.
It prints no markers, paths, or history and does not inspect deleted pages,
file-system remnants, or the live clients. Unsupported archives and missing
ordinary controls do not establish absence; an observed private marker still
fails its origin's absence check even without those controls.

Assess a manually recorded outcome file offline; the checker does not connect
to a client, create or inspect a backup, read history, authenticate the
observations, or change the
combined runner's `NOT RUN` result. Enter SHA-256 identifiers of the exact
reviewed Windows client, Android APK and Core artifacts. Use only the fields
below and outcomes `PASS`, `FAIL`, `BLOCKED` or `NOT RUN`. A private-send
pass requires observing that send in the originating private chat, not merely
its absence on the other client. Post-restart ordinary controls and absence
checks must be from the same authorized pair. A private absence item is `FAIL`
if the named client displayed that private history; inspect title, preview,
history and search together. Each archive absence item is `FAIL` if any named
origin's private turn appears in the inspected archive; mark it `PASS` only with
both ordinary controls present in that same archive. Schema 1 and 2 records
preserve reported outcomes but cannot complete the expanded check.

Print a current-schema blank form first. It contains empty build identifiers
and only `NOT RUN` outcomes. Copy it into a new local file; never submit the
unfilled form or reuse the illustrative identifiers below.

```powershell
python tools/validation-runs/assess-paired-incognito.py --template
```

```powershell
Get-Content -Raw -LiteralPath 'paired-incognito-summary.json' | python tools/validation-runs/assess-paired-incognito.py
```

Schema example only, with synthetic build IDs and no observed results:

```json
{
  "schema": 4,
  "builds": {
    "windowsClientSha256": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
    "androidApkSha256": "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB",
    "coreSha256": "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC",
    "windowsClientAssemblySha256": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd",
    "windowsClientDepsSha256": "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
    "windowsClientRuntimeConfigSha256": "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
    "coreAssemblySha256": "1111111111111111111111111111111111111111111111111111111111111111",
    "coreDepsSha256": "2222222222222222222222222222222222222222222222222222222222222222",
    "coreRuntimeConfigSha256": "3333333333333333333333333333333333333333333333333333333333333333"
  },
  "before": {"authorizedPair":"NOT RUN","syntheticOnly":"NOT RUN","ordinaryPhoneToWindows":"NOT RUN","ordinaryWindowsToPhone":"NOT RUN"},
  "immediate": {"phonePrivateSend":"NOT RUN","windowsPrivateSend":"NOT RUN","phonePrivateAbsentOnWindows":"NOT RUN","windowsPrivateAbsentOnPhone":"NOT RUN","phonePrivateFollowUp":"NOT RUN","windowsPrivateFollowUp":"NOT RUN"},
  "afterRestart": {"windowsRestarted":"NOT RUN","androidRestarted":"NOT RUN","sameAuthorizedPair":"NOT RUN","ordinaryPhoneToWindows":"NOT RUN","ordinaryWindowsToPhone":"NOT RUN","phonePrivateAbsentOnWindows":"NOT RUN","windowsPrivateAbsentOnPhone":"NOT RUN","phonePrivateAbsentOnPhone":"NOT RUN","windowsPrivateAbsentOnWindows":"NOT RUN"},
  "refusedRoute": {"phoneRefusedWithoutOrdinaryFallback":"NOT RUN","windowsRefusedWithoutOrdinaryFallback":"NOT RUN"},
  "portableBackup": {"authorizedPortableExport":"NOT RUN","ordinaryPhoneIncludedInArchive":"NOT RUN","ordinaryWindowsIncludedInArchive":"NOT RUN","phonePrivateAbsentFromArchive":"NOT RUN","windowsPrivateAbsentFromArchive":"NOT RUN"}
}
```

Exit 0 means **MANUAL RECORD COMPLETE**, never native PASS. Exit 1 reports
a failure, blocking control, or not-run observation; exit 2 rejects malformed or
overlarge input. The report emits no build IDs, prompt content, or paths.

### Assess one packet-observation summary offline

`prepare-packet-capture.ps1` remains preparation only. After an authorized
owner-operated observation, use `assess-packet-observation.py` on a manually
prepared aggregate JSON summary, not an ETL or text capture. The checker only
reads stdin and cannot authenticate the native observation or certify isolation.
Use relative seconds from the same observation session, not absolute times.

```powershell
Get-Content -Raw -LiteralPath 'private-summary.json' | python tools/validation-runs/assess-packet-observation.py
```

This schema example is synthetic and is not evidence:

```json
{
  "schema": 2, "observation": "Egress", "component": 17, "maximumWindowSeconds": 20,
  "samePathConfirmed": true, "onlyIntendedActivity": true,
  "control": {
    "component": 17, "family": "IPv4", "transport": "TCP", "pathKind": "direct",
    "startSecond": 0, "endSecond": 10, "lost": false, "wrapped": false,
    "positiveObserved": true, "outboundPositiveObserved": true
  },
  "workload": {
    "component": 17, "family": "IPv4", "transport": "TCP", "pathKind": "direct",
    "startSecond": 11, "endSecond": 21, "lost": false, "wrapped": false,
    "attributedOutbound": 0, "unattributedOutbound": 0, "attributionComplete": true
  }
}
```

Use one component, family (`IPv4` or `IPv6`), protocol (`TCP` or `UDP`) and path
(`direct`, `vpn`, `virtual`, `loopback`) per summary. Do not mark coverage or
attribution confirmed if you cannot actually verify it. In schema 2, set
`outboundPositiveObserved` to true only if you saw the owner-generated control
going outbound on the exact component, family, protocol and path under review.
An ingress-only or direction-unknown observation cannot support a scoped zero.
Schema 1 still supports attributed positive findings and loopback diagnostics,
but a legacy zero is inconclusive. Loopback-only control does not measure egress.
A zero with confirmed outbound visibility is reported only as
`NONE_DETECTED_IN_SCOPED_WINDOW` and never as an isolation pass. Keep all raw
material private; do not include addresses, hosts, ports, PIDs, or payloads.

### Dedicated AMD or Intel adapter memory

On the authorized native Windows AMD64 host, select only the installed
discrete vendor and do not run a second heavy suite in parallel:

```powershell
pwsh -NoProfile -File tools/validation-runs/run-server-tests-throttled.ps1 -Configuration Release -DedicatedGpuMemory AMD
```

Use `Intel` for the corresponding Intel lane. The passing TRX must carry
two contemporaneous, redacted observations in the exact selected test result.
A passing method name or counters alone, missing/contradictory samples or a
different vendor do not certify the check. This checks dedicated DXGI/PDH
memory only: not UMA, runtime residency, game performance, release readiness
or NVIDIA. Keep raw TRX local.

### One 50,000-file indexing benchmark

From a clean native Windows x64 checkout, run one cohort at a time:

```powershell
pwsh -NoProfile -File tools/validation-runs/run-server-tests-throttled.ps1 -Configuration Release -SemanticIndex50k JavaScript
```

The dedicated lane runs the exact selected synthetic test, takes the same local
validation lock, limits CPU and test threads, and does not reuse a previous
receipt. Other choices are `Legacy`, `TypeScript`, and `MixedAst`. The latter
two require the existing local parser prerequisites; this benchmark does not
install them. The v5 cohort performs a **second sequential fresh-state
index of the exact post-churn repository** in a separate disposable store.
Allow time and local disk for both indexes; do not run another heavy suite.
It compares the full file fingerprint manifest, exact file and declaration
rows, containment/dependency relations and topology inputs, plus the 25
ranked searches with exact symbol positions. Independent-store IDs and graph publication
timestamps are not compared; observed ties and duplicate rows are not collapsed.
Within the warm workspace, one untouched file per language must keep its exact
saved declaration, file/symbol IDs and manifest entries after bulk churn, no-op
and a distinct one-file edit. The separately timed one-file sync must report
one change, no adds or removals, and publish the exact same-length rename
without leaving the old declaration. These are spot checks, not all-file ID
stability. Fresh-state index time measures a new index, not a cold OS cache.
Old v4 receipts do not satisfy v5. Use
`.ai/artifacts/semantic-index-50k` for the local receipt and raw TRX.
Treat results as a measured synthetic diagnostic, not a full regression run,
native LSP parity, competitor speed verdict or release gate.

Run the portable TRX-reader regressions with:

```powershell
pwsh -NoLogo -NoProfile -File tools/validation-runs/test-trx-evidence.ps1
```

From a potential Windows development or clean acceptance host, run the
read-only prerequisite inventory (no installs or registry changes):

```powershell
powershell -File tools/validation-runs/get-acceptance-prerequisites.ps1
# For a nonstandard local Playnite installation:
powershell -File tools/validation-runs/get-acceptance-prerequisites.ps1 -PlayniteFolder "C:\Portable\Playnite"
```

It reports basic OS, RAM, CPU thread count, Playnite discovery and video
adapter classes without recording host, account, device identifiers or the
Playnite folder path. The explicit folder inventories only the presence of
the Desktop executable, Fullscreen executable and portable marker. For both
standard and explicit discovery, separate flags report whether Desktop and
Fullscreen were observed in a common folder, and whether Fullscreen and the
portable marker were observed together. Observing individual files in
different folders does not imply either common-folder result. An invalid
or unavailable explicit folder is reported separately and does not trigger a
fallback to standard locations. The script does not start Playnite, validate
themes or controller behavior, or certify a ready installation. A non-Windows
host reports native tests as `BLOCKED`. Inventory schema 2 also reports
`BLOCKED` on Windows if the same native AMD64 Windows/x64 PowerShell guard
used by the acceptance runners cannot verify the current runner. The
environment's architecture hint is reported separately and never upgrades
this status. A positively observed runner only advances to `NOT RUN`. The Windows `uiSmokeSession` field reports the current process's interactive session signal, not foreground desktop or FlaUI acceptance.
Clean setup, an interactive desktop and physical controller/HDR/eGPU still
need explicit confirmation; a Windows x64 VM does not prove physical tests.
For native partial-install launcher validation, use a disposable Windows
instance with no reachable personal Playnite profile/process. Isolating the
PaRuX data directory alone does not isolate Windows Playnite discovery. The
managed mode-availability tests require no actual Playnite install and do not
count as native rendering, launch or Aniky acceptance.

## Exact Corporate package acceptance

For the strict, bounded one-command run on an authorized disposable Windows
x64 host, use [the Corporate package lane](CORPORATE-PACKAGE-LOCAL.md). It
binds ZIP and source, isolates outputs, and refuses incomplete evidence. The
underlying command below remains available for explicit diagnostics.

On the isolated offline Windows test host, use the expected ZIP hash and source
commit from the reviewed candidate evidence, not from an unverified ZIP:

```powershell
powershell -File tests/corporate/measure-corporate-lite.ps1 -EnforceAcceptance `
  -ZipPath 'C:\candidate\PaRuX-Corporate-Lite-Offline-win-x64.zip' `
  -ExpectedZipSha256 '<64-hex ZIP hash>' -ExpectedSourceCommit '<40-hex source commit>'
```

All three arguments are required for exact binding. After checking the whole ZIP
and its manifest inventory, the runner streams each member through SHA-256
against the producer manifest (up to 32 GiB of expanded file data). Any
disagreement stops before extraction or app execution. Check that the local JSON
shows `package.exactArtifactVerified: true`, `package.memberHashesVerified: true`
and the requested measurement status is `PASS`. An earlier report without the
member field does not prove that the contents were checked individually. Binding
does not authenticate the manifest or establish a clean host, physical hardware
acceptance, or release readiness. Running without the identity pair remains
available for diagnostics; its package binding is `NOT RUN`.

## MSI artifact acceptance

On disposable clean Windows environments, run `scripts/test-msi.ps1`
once with `-CurrentMsi` for clean install/uninstall and separately from a
fresh snapshot with `-CurrentMsi` and `-PreviousMsi` for the
upgrade/downgrade/uninstall lane. Both runs require explicit
`-DisposableHost` and elevation, and never run over an existing installation.
The reports include each supplied installer's byte length and SHA-256, checked
before and after the lifecycle. Compare both reports against the exact
candidate manifest. The filename or source checkout cannot identify the MSI.
The harness reports the other lane as NOT RUN; neither report alone certifies
all MSI requirements.

The standalone checker uses the package collector’s strict bounded JSON
reader. It rejects duplicate keys, linked or oversized reports, and reuse
of the same physical summary for both MSI lanes.

Use `python3 tools/validation-runs/check-msi-lifecycle-evidence.py --help` to
compare the two reports with the expected current and previous installer hashes
and sizes from their manifests. It rejects missing stages, same-artifact
upgrades, and reports for other bytes. A PASS applies only to checking MSI
lifecycle evidence, not to the release overall.

## Branch-coverage evidence

Generate a Cobertura report from the explicitly declared critical source
scope with a pinned [Coverlet console](https://www.nuget.org/packages/coverlet.console/10.1.0).
Run `python3 tools/validation-runs/check-branch-coverage.py <coverage.xml>`
to check the default 90% branch target from covered/total counts. The displayed
percentage is truncated to two decimal places, the verdict uses exact integer
counts, and the JSON includes the SHA-256 of the input bytes. Use
`--require-branch-details` to verify that the original Coverlet method lines
add up to the report totals, as the release dashboard requires. Without it,
summary-only counts are diagnostic. This check does not identify the instrumented source or certify test success: pair it with
an exact source revision, instrumentation scope, and passing TRX evidence.
Keep raw results local; paths and test details may be sensitive.

## Unsigned Android technical evidence

After building on a clean checkout with `PARUX_SOURCE_COMMIT` set and signing
variables unset, run `python3 tools/validation-runs/inspect-unsigned-android-apk.py --help`.
Supply the exact source commit, APK, trusted installed Android SDK build-tools
and JDK executable. The inspector checks the compiled DEX marker, Android
application/SDK levels, deliberately absent signature and stable byte length
and SHA-256. It never signs, installs or uploads the APK. This is not proof
of published provenance, native pairing or device acceptance: signed builds
must still pass the existing signed-asset release verifier.

## Android runtime dependency inventory

Use the clean checkout and exact `PARUX_SOURCE_COMMIT` from the unsigned APK
report. From `src/PaRuX.Android`, use the same local Gradle/JDK/SDK that
built the APK and run `gradle --offline -I <repo>/tools/validation-runs/dump-android-runtime-graph.init.gradle -PparuxAndroidRuntimeGraphOut=<graph.json> :app:paruxDumpReleaseRuntimeGraph`.
Choose a new local output file. The task exports the resolved Maven runtime
artifacts and edges; it fails rather than hiding unsupported local artifacts
or unresolved dependencies.

Then run `python3 tools/validation-runs/build-android-runtime-sbom.py --runtime-graph <graph.json> --apk-evidence <unsigned-APK-evidence.json>`.
The [CycloneDX 1.5](https://cyclonedx.org/docs/1.5/json/) report links the
declared revision and APK checksum to that Android dependency graph. It does
not infer release-wide dependency licenses, bytecode kept by R8, trust of a
self-supplied manifest, or Windows/Corporate contents.

Optional evidence for the same scoped Android BOM:
`python3 tools/validation-runs/android-maven-license-evidence.py --runtime-sbom <runtime.cdx.json> --gradle-module-cache <GRADLE_USER_HOME>/caches/modules-2/files-2.1`.
It reports only direct cached POM declarations and hashes the metadata used.
Missing or ambiguous declarations remain explicit; this does not infer
inherited licenses, decide obligations, or replace third-party notices.

## Structured SQLite path regression check

Run `python3 tools/validation-runs/check-structured-sqlite-paths.py` from a
development checkout. It reports known direct Core SQLite constructor
concatenation/interpolation forms that can misread ordinary paths. Prefer
`SqlitePoolIsolation.BuildConnectionString` or a structured builder with the
original open settings. The check is scoped source evidence, not a parser
or a substitute for actual persistence, backup and restore tests.

## Reproduce the selected 3 December Linux rehearsal

This is a managed regression filter, not the full mandatory suite or native
acceptance. Use the intended exact source and an isolated Linux environment
with the .NET SDK and installed Python packages required by the synthetic
Office fixture generator. For the recorded result, use the managed source at
`3d7808e4` and the member list below from this runbook (copy it outside that
checkout before selecting the historical revision).

From the source root, export `MEMBERS_FILE` with the absolute path to the
copied `focused-rehearsal-2026-12-03.members` when comparing with the recorded revision.
For a new rehearsal the checked-in list can be used directly:

```bash
members=${MEMBERS_FILE:-tools/validation-runs/managed-linux-shards/focused-rehearsal-2026-12-03.members}
test -s "$members" || exit 1
work=$(mktemp -d)
mkdir -p "$work"/{data,home,config,cache,tmp,office,results}
python3 -B tests/corporate/make-office-samples.py "$work/office"
for name in Contratto_Fornitura.docx Manuale_Tecnico.pdf Ordini_2026.xlsx Piano_Progetto.pptx Verbale_Riunione.eml; do
    test -s "$work/office/docs/$name" || exit 1
done
filter=$(sed 's/^/FullyQualifiedName~/' "$members" | paste -sd'|' -)
HOME="$work/home" XDG_CONFIG_HOME="$work/config" XDG_DATA_HOME="$work/data" \
XDG_CACHE_HOME="$work/cache" TMPDIR="$work/tmp" PARUX_DATA_ROOT="$work/data" \
PARUX_OFFICE_SAMPLES="$work/office" dotnet test tests/PaRuX.Server.Tests \
    -c Release -m:1 -p:UseSharedCompilation=false --filter "$filter" \
    --results-directory "$work/results" --logger 'trx;LogFileName=focused-rehearsal.trx'
```

Preserve the exact revision, selected members, TRX and generated-fixture
presence. Count skipped native cases as unexecuted, and do not infer mandatory
pass rate, coverage, FPS or Windows/phone readiness from this rehearsal.

### Read-only Playnite TV observation

Hot-plug, non-target hot-plug, startup and controller switch/return are separate observations.
None of these commands starts or configures PaRuX, Playnite, games or displays.

- **Hot-plug:** On an interactive Windows desktop, leave PaRuX running and
  Playnite closed. Select the TV and enable the TV-connection preference in
  PaRuX; select the output in Playnite. With the TV disconnected, run
  `pwsh -File tools/validation-runs/watch-playnite-tv-connection.ps1 -ConfiguredForTest`.
  At **ARMED**, connect the TV without manually starting Playnite.
  For the compound hot-plug trial, add `-ExpectedRemovedDisplay '\\.\DISPLAY5'`
  using the exact alias of the other, currently connected display. At **ARMED**,
  connect the selected TV and disconnect only that companion. Both observations
  must occur within three seconds of one another. The same PaRuX instance must
  remain present, and window placement must then stay on the new display for
  three seconds. Display aliases and passive process observations do not prove
  physical identity or automatic launch attribution.
- **Non-target hot-plug (negative control):** Use a controlled Windows
  interactive session and review two distinct Windows display aliases for this
  trial: the non-selected display expected to appear and the selected-TV alias
  expected to stay absent. Leave the existing PaRuX selected-TV preference
  configured; both aliases must be absent at baseline. Keep one PaRuX instance
  running with Playnite closed. If either alias cannot be identified for this
  trial, or Windows renumbers an alias, leave this result unconfirmed.

  ```powershell
  pwsh -File tools/validation-runs/watch-playnite-tv-connection.ps1 -Scenario NonTargetHotPlug -TargetDisplayDevice '\\.\DISPLAY2' -ExcludedSelectedDisplay '\\.\DISPLAY3' -ConfiguredForTest
  ```

  Substitute your reviewed aliases. At **ARMED**, connect only the non-selected
  display. Do not start Playnite manually or change any other display. The exact
  reviewed addition (no removals), same PaRuX instance and absence of either
  Playnite process must remain coherent at observed samples for 15 seconds
  after the first complete post-addition sample. Leave enough time within the
  configured deadline. Playnite observed inside the exact wrong-target scope
  is a failed observation. Ambiguous topology, an unobserved sampling gap or a
  missing/mixed trial is NOT RUN. The receipt is bounded and passive: it does
  not prove which hardware the alias belongs to, which option PaRuX applied,
  attribution, or absence between samples. Run the separate positive
  chosen-TV trial as well.

- **PaRuX startup:** With the TV active, note its current Windows display alias
  from its PaRuX Console / TV display card (it can change between sessions).
  Choose the output in Playnite and enable the chosen-TV startup option in
  PaRuX. To isolate that option, disable unconditional Console startup, hot-plug
  launch, and both standalone and unconditional Playnite autostart before the
  test. Quit PaRuX and Playnite; leave the TV connected. Then run:

  ```powershell
  pwsh -File tools/validation-runs/watch-playnite-tv-connection.ps1 -Scenario PaRuXStartup -StartupDisplayDevice '\\.\DISPLAY2' -ConfiguredForTest
  ```

  Replace the example alias with the exact connected TV alias. At **ARMED**,
  start only PaRuX through its normal shortcut (no arguments). Do not launch
  Playnite or a game. Keep the display topology unchanged. The startup lane
  checks for one newly started PaRuX instance followed by one Playnite Fullscreen
  instance, whose visible, non-minimized window stays on the operator-identified
  display for at least three seconds. Increase `-TimeoutSeconds` (maximum 180)
  when the test machine starts slowly.

- **Controller switch and return:** With the TV active, leave PaRuX and just one
  authorized, visible Playnite Desktop instance open. Use the configured
  PaRuX controller Switch binding. Keep the display arrangement unchanged.

  ```powershell
  pwsh -File tools/validation-runs/watch-playnite-tv-connection.ps1 -Scenario ControllerSwitchReturn -TargetDisplayDevice '\\.\DISPLAY2' -ConfiguredForTest
  ```

  Substitute the TV's current Windows display alias. At **ARMED**, use the
  binding without manually launching another app. At **CLOSE NOW**, close
  Playnite Fullscreen normally and do not bring PaRuX to the foreground
  yourself. The observer checks that Desktop exits, one same-installation
  Fullscreen window is in the foreground on the target for three seconds,
  and the original PaRuX instance regains the foreground for three seconds
  after Fullscreen exits. Each phase gets its own timeout. Controller input
  attribution is operator-reported, not independently measured; this does
  not validate in-game controller mapping, HDR, boot or hot-plug.

The machine-readable result is PASS (exit 0), FAIL (exit 1), or NOT RUN (exit 2).
Observation alone cannot attribute the launch to PaRuX if the operator
preconditions are violated. A PASS does not prove cold boot/logon behavior,
exclusive fullscreen, theme, controller support or an HDR change. No hardware
IDs, display aliases, window titles, process IDs or executable paths are emitted
in the JSON report. Keep operator notes and evidence local.
