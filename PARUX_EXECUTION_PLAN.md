# PaRuX execution plan

The single operational plan. Read it with [CLAUDE.md](CLAUDE.md) (contract and rules), [HANDOFF.md](HANDOFF.md)
(latest session state), [docs/MASTER_GAP_REGISTER.md](docs/MASTER_GAP_REGISTER.md) and
[docs/REQUIREMENTS_TRACEABILITY_MATRIX.md](docs/REQUIREMENTS_TRACEABILITY_MATRIX.md) (per-requirement status) and
[docs/RELEASE_READINESS.md](docs/RELEASE_READINESS.md) (gates). Truth order: current code, current tests, real runtime
evidence, this plan, historical documents.

Keep this file short. Long chronological evidence belongs in commit messages, `docs/validation/` or the frozen
[history archive](docs/validation/PARUX_EXECUTION_PLAN_HISTORY_2026-12-06.md), which holds every dated entry, work queue
and slice report that used to live here (status words in it are historical, never current).

Allowed item status: **DONE / PARTIAL / MISSING / BLOCKED-EXTERNAL**, plus **NOT RUN** for a check that was never executed.
A mock, a simulator, a skipped test or a compile-only change is never DONE; a simulated result must be labelled as such.

## Current status

**PARTIAL — active software gaps; PHYSICAL_PC_ACCEPTANCE_REQUIRED**

- **Published:** `v4.10.0` (signed). It certifies nothing about later `main` commits.
- **In progress:** 5.0.0 candidate (owner, 2026-12-06: move to 5.0.0 if appropriate; adopted because the changes since 4.10.0 are broad). Nothing is signed, tagged or published for it. No candidate-wide evidence exists
  yet: every gate below must be re-run on the exact final clean commit.
- **Reference PC for real evidence:** Windows 11, RTX 5080 16 GB + Radeon 780M, 26 GB RAM, USB4, one physical HID
  controller, Playnite with the Aniki ReMake theme (AnikiHelper not on disk). No Windows Sandbox/Hyper-V (Home edition),
  no Android phone or emulator attached.
- **Never claimed without new real evidence:** clean-PC MSI lifecycle, AppContainer isolation on a candidate build,
  HDR/VRR, eGPU hot-unplug, sleep/resume, managed corporate PC (AppLocker/EDR/8 GB), paired phone, signing, installer.

### Verified on the reference PC (2026-12-06)

| Area | Result | Scope |
|---|---|---|
| Critical branch coverage ≥ 90 % | PASS 90.20 % (5,132 / 5,689), perimeter unchanged | `44c32031` only; re-run on the candidate |
| Static audits (UI Italian, IT/EN pairs, licenses, direct third-party coverage, dependency boundaries, NuGet vulnerabilities) | PASS, 0 vulnerabilities | `44c32031` only |
| Release x64 build, five Windows projects + UI tests | PASS, 0 errors | `44c32031`; Debug app rebuilt after later commits |
| Server xUnit, full suite | 19,900 passed / 1 failed / 68 skipped of 19,969; `focused` 909/0/6; AppContainer smoke PASS | the one failure was a test race (live `FileSystemWatcher` event vs fake-clock debounce), fixed, 0/60 afterwards. Full suite NOT re-run since |
| WinUI/FlaUI full suite | 308 passed / 21 failed / 3 skipped of 332 on a fresh Debug app | 15 of the 21 fixed and re-verified individually (see below) |
| Real controller (`RealDevicesAndGamesUiTests`) | 4/4 PASS: detect, live view, guided mapping (20 steps), display modes/HidHide read-only, driverless Xbox shim read/vibration/remove | physical HID pad attached |
| Playnite read-only probe | PASS: detected, Fullscreen present, Aniki ReMake 3.6.0 selected; 19 games importable, 1 skipped | read-only, on a copy of the library |
| Corporate Lite acceptance (`measure-corporate-lite.ps1`) | chat grounded 4/4 + abstention, Unicode path, read-only `PaRuXData`, hard-kill recovery, clean exit PASS; **low-memory stage not PASS** (see open work) | package built from `44c32031` |
| Model advice per PC (2026-12-07) | Server tests PASS (809 related + new `PerPcQuantChoice`/`AnyModelQuantChoice`) | For ANY repository: the advisor builds quantisation variants from the repository's real file listing (`QuantVariantBuilder`: complete sets only, quantisation-independent table found by identical SHA in ≥3 sets), picks the file with `QuantLadderPolicy` from detected VRAM/RAM, MoE from the publisher's naming, and checks the installed llama.cpp lists the architecture. Catalog entries need no hand list (Qwen4 keeps one only as an offline fallback). NOT yet: measured local speed feeding the Model Hub choice; a "trending" discovery cohort |
| Server xUnit in throttled batches (2026-12-07) | 20,023 total: 19,957 passed / 65 skipped / 1 failed, the failure fixed (shim unmap) and its batch re-run PASS | `b6c8f90e` + `2320e61e` |
| Critical branch coverage and AppContainer smoke (2026-12-07) | PASS 90.18 % (5,203 / 5,769; 2,882 passed / 13 skipped / 0 failed); AppContainer smoke 3 / 3 executed | `401193d2`; re-run on the final commit |
| Audits, SBOM, Android release (2026-12-07) | PASS: dependency, IT/EN, license, notices, public-safety, NuGet 0 vulnerable; CycloneDX 223 components; Android 183 tests, lint, unsigned APK | `2320e61e` |
| WinUI/FlaUI full suite, 5.0.0 (2026-12-07) | 327 passed / 1 failed / 5 skipped of 333 in 36 min; the failure was a test race (dialog button not yet in the tree), fixed and its class passed 3 times | `6063a7e1` + that test fix |
| Corporate Lite acceptance, 5.0.0 (2026-12-07) | PASS, all stages (offline chat/RAG, Unicode path, read-only data root, low memory at 3.33 GiB with the busy notice, hard-kill recovery). ZIP SHA-256 `D8BC7839B92EFE3914448095AA55F046DE1D5E8AB752CCCC59E2A8823B4C379D`, unsigned shell, llama.cpp CPU b12283 | `69f5ffea`; found and fixed: no busy notice when the GPU engine started. Not a clean-machine or 30,000-page certification |
| Android Companion release | 183 unit tests, 0 lint errors, unsigned APK, 12/12 native libs 16 KiB aligned | `44c32031`; no device |

**Bugs found by this run and fixed (each with a test that fails without the fix):** raw `SYSTEM_DETECTED` shown in the
onboarding Console components; provider-credential form marked "dirty" on load because WinUI raises `TextChanged` after
the loading flag is cleared; a real HID pad could never save a mapping (its `NonRoamableId` contains control characters;
ids are now canonicalised in `WindowsRawGamepadSource`, the store contract is unchanged); a rejected mapping save hid its
reason. Stale tests were realigned with shipped behaviour: Cancel install hidden when idle, first-model action label,
provider description wait, Games install-stage navigation, `NumberBox` mapping fields, 20 wizard steps, shim DLL released
before removal, Resume flow after an interrupted download.

### Validation prerequisites (learned the hard way — do not skip)

- `tests/PaRuX.UITests` drives the **Debug** app (it has test-only hooks). The default path is
  `src\PaRuX.App\bin\x64\Debug\...\PaRuX.exe`; a stale Debug build gives meaningless failures. Rebuild it first.
- Beside that exe the harness needs `PaRuX.Server\PaRuX.Server.exe`: build `src\PaRuX.Server` with
  `-c Release -r win-x64 --self-contained true` and copy `bin\Release\net10.0\win-x64` there (a framework-dependent build
  does not start).
- The XInput shim must exist first: `scripts\build-xinput-shim.ps1` writes `artifacts\xinput-shim\{x64,x86}`; the Server
  project packs it only if present at build time.
- Real-hardware UI tests need the app in the foreground and the PC otherwise idle. Do not run them while a memory-hogging
  or other desktop-driving job runs.
- Full server xUnit: `tools\validation-runs\verify-main-local.ps1 -FullSuite -SandboxSmoke` (about 40 minutes). No GitHub
  Actions: validation is local.
- Playnite library probes read a copy of the library from a normal folder; a path under `%TEMP%` that crosses a link is
  rejected by design.

## Open work

### 1. Gates that must be run on the exact final candidate commit (NOT RUN)

Full server xUnit + AppContainer smoke; full FlaUI suite; critical branch coverage ≥ 90 % without narrowing the
perimeter; static/security/license/dependency audits and SBOM; Android release tests + lint + 16 KiB check; Corporate
build and acceptance; MSI build, signature and lifecycle (see section 4); `tools\check-public-safety.ps1` before every push.

### 2. Open test and harness findings

- Closed 2026-12-07: `SignInAppListUiTests` and `ManualGameModInventoryUiTests` PASS. Root cause was the tests: FlaUI
  `Keyboard.Press` only holds a key down (CheckBox and Button act on release) and left keys logically held; 30 single
  presses in 16 files now use `Keyboard.Type`. The earlier "locked workstation" explanation was wrong.
- The PC powered off unexpectedly on 2026-12-07 03:46 (Kernel-Power 41, no bugcheck; 3 similar events in the previous
  9 days). Cause unknown. Run the server suite with `tools\validation-runs\run-server-tests-throttled.ps1`.
- Closed 2026-12-07: Corporate low-memory stage follows the owner decision (admit busy with a visible notice) and PASSES.

### 3. Missing code (priority proposal, confirm with the owner)

1. Security/reliability: signed or attested receipts for Computer Use actions (UAI-07); OS-level egress confinement of
   the browser (UAI-06); complete Corporate audit log, roles and users.
2. AI: Wan 2.2 14B beyond 640x352x17 and I2V/S2V; resident diffusers session in production (BIC-13); exact token count
   for MCP/non-llama providers (BIC-11); AST/LSP symbols (BIC-10); coding/reasoning/tool-use quality suite for
   promotions (BIC-16); parallelise the 0.65 s fit estimate.
3. Gaming (Playnite is optional, native Console/Home is paused): per-game controller profile at launch, glyphs per
   controller type, runtime remap, transactional HDR/VRR. Native library, store, emulator and torrent items are SUPERSEDED
   by the 2026-11-22 direction unless the owner decides otherwise.
4. Connectors UAI-08…UAI-19 (Microsoft 365, Google, external writes): not started; need a product decision (cloud account
   versus local-first).

### 4. Needs real evidence (code exists)

**Goal-driven automation (PRX-AUTO-001…005, owner priority; section "Goal-driven Automations" below): PARTIAL.** Live
acceptance through the real WinUI app with a local Qwen3.5-4B and the real Internet (`RealGoalAutomationUiTests`, opt-in,
about 1 h). Verified on screen: Internet switch, goal preview, owner-approved source scope, saved local-draft approval,
schedule review ("Nothing is published"), enabling, a real scheduled run one interval later, nothing published. Search no
longer blocks it: PaRuX installs its own local SearXNG on request (`f7d838d1`) and the real collection read 4 of 4 pages.
That run still produced no draft; cause found and fixed in `3a4a764d`. On `a6942dc2` the whole real UI run PASSED with
Qwen3.8-27B: a scheduled run one interval after enabling saved 10 sourced ideas and 10 STL files about 6 minutes after
collection. Ideas were mostly concepts (service, kit), so many shapes were meaningless; printing goals now require one
physical object with sizes per idea. Re-run through the real UI on `4660d642` (2026-12-07): draft ready, both stages on
Qwen3.8-27B, 10 concrete objects with sizes (organizer, stands, trays, bookends…) and 9 STL files with sensible shapes; one
idea (bookends) got no STL. Limits:
"trend" searches also return old articles; all3dp.com refuses automated clients; the 4B model often gives fewer than ten ideas.
Social-post drafts are NOT implemented by this flow. PRX-AUTO-002 (per-step real model routing evidence),
PRX-AUTO-003 (Stop, Gaming pause, interrupted-run recovery) and PRX-AUTO-005 (paired phone) remain NOT RUN. Drafting must
never authorise publishing.

Goal stages ask for the strongest installed model (reasoning role, maximum intelligence); the real run used the 27B for
both stages. Choosing a stronger model that is not the Standard one has tests only.

**Printable objects (STL) from Chat: PARTIAL.** A request for an STL or a 3D-printable object is designed by a large local
model (9 GB or more; verified Qwen3.8-27B IQ4_XS) as solids that PaRuX turns into a closed STL with a preview; no model-written
code runs. `RealPrintableModelUiTests` PASSED once on the real app (4-compartment box, correct on the preview). Shape quality
is NOT reliable: in direct probes simple objects came out right, a desk cable clip and a phone stand came out wrong.
Letting the model reason first gave no answer within 10 minutes. NOT RUN: printing a file, follow-up edits ("make it taller")
are not supported.

**Real local-model behaviour on the Standard edition: PARTIAL.** `RealChatAndDocumentsUiTests` (real UI, Qwen3.5-4B on the
RTX 5080, about 75-84 tok/s): plain chat and a document answer with the right code and owner PASSED 7 consecutive times on
`3a4a764d`. Two earlier runs the same morning answered "not enough information" with the document indexed; the cause is
not established. Since `957c3aaf` a search that fails says so instead of claiming the documents lack the answer. NOT RUN:
abstention and citations checks, the coding agent with real models on this build, CPU speed, with/without eGPU.

MSI install / upgrade from 4.10.0 / downgrade block / repair / uninstall on a clean PC; gaming regression < 2 % with and
without PaRuX under identical conditions; HDR/VRR and TV display switching; eGPU behaviour including hot-unplug;
sleep/resume; Android on a physical phone and the pairing path; managed corporate PC and the 8 GB profile; NPU/WinML;
network capture proving no outbound traffic; same-hardware competitor comparisons for every performance claim.
Evidence that cannot be produced because hardware is missing is recorded as NOT RUN with the exact remaining
procedure; a simulator may be used to exercise code paths but is labelled SIMULATED and never promoted to PASS.

### 5. Carried forward from the archive (checked 2026-12-06: not tracked in the gap register or matrix)

Re-check each against current code before working on it; the archive entry has the original context.

- Support apps (XOutput, pad bridge) are not stopped when Console ends unless `stopWithConsole` is set per app.
- Opt-in Internet tunnel for paired phones: the named-tunnel token path was never run against a real Cloudflare account,
  and the tunnel was never exercised from a physical phone or the Corporate package.
- Xbox Game Bar: only the opt-in HKCU block exists; Win+G itself is not blocked.
- Abliteration of models: legal review first, no implementation before it.
- Platform scope not started: Linux/macOS, physical 2+ GPU training host.

### 6. Owner decisions (work stops at the pending ones; do not decide silently)

**Decided 2026-12-06 (owner, in session):**
- Corporate low-memory: admit the default model "busy" with a visible notice; do not fall back automatically. The
  acceptance stage must therefore require chat 200 **and** an explicit user-visible busy notice, and must still require the
  small-model fall-back path to work when the planner actually refuses (e.g. commit exhaustion). Code and
  `tests/corporate/measure-corporate-lite.ps1` follow this.
- Target version is 5.0.0 (not 4.11.0). `v4.10.0` is the published baseline for the MSI upgrade test.
- Goal-driven automation live probe may read public pages only from `all3dp.com`, `hackaday.com`, `www.printables.com`
  and `www.tomshardware.com`; Internet is switched on only inside the isolated probe server. Drafting never publishes.
- MSI lifecycle may run on the reference PC with a prior copy of the PaRuX local data folder and a full uninstall at the
  end; Playnite, HidHide and other user-managed components are never touched.
- Gaming benchmark game: chosen by the assistant from the Playnite library and announced before it is launched.

**Still pending:**

2. The five owner decisions of `docs/GAMING_REMOVAL_MAP_2026-11-22.md` (native Gaming/Console removal steps) and whether
   any SUPERSEDED native-library item should return.
3. Connectors UAI-08…UAI-19: cloud accounts versus local-first.
4. Which public hosts the owner approves as default research sources for goal-driven automation, and the scope of
   anything outward-facing (drafting never authorises publishing).
5. Tagging and publishing 5.0.0: authorised in advance by the owner mandate (push to `main`, definitive tag, signed GitHub release) **only if every gate passes on the exact final commit**. If any gate fails or stays NOT RUN, nothing is tagged or published and the state is recorded in HANDOFF.md.

## Active competitive-gap backlog — 2026-09-10

**Audit baseline and rules.** The detailed per-item narrative (S-slices, evidence, carry-forwards) is archived; each row below is the live status. Recheck a row against the current commit before working on it.

### Execution and closure rules

- Work directly from current code and these IDs, highest-priority actionable item first. Missing internal functionality is implementation work. Split unavailable hardware/credentials from software that can be completed now.
- Use small coherent implementation slices; add meaningful behavioral regression coverage, update the affected row with commit/evidence/remaining work, and continue. Allowed item status: **DONE / PARTIAL / MISSING / BLOCKED-EXTERNAL**. All rows start PARTIAL because existing capabilities are real but incomplete or insufficiently validated.
- **GitHub Actions remains disabled.** Do not add, enable or dispatch workflows or introduce a cloud-CI requirement. GitHub read/write interactions may deliver commits; execute validation locally in an available environment. Record unavailable Windows, GPU or signing checks as not run, with the exact remaining procedure.
- **First cross-cutting correction — completed 2026-09-23:** `ActiveReleaseStatusContractTests.cs` now asserts exact active status sections and all 16 backlog rows while allowing clearly historical wording to remain historical. README, releasing policy, current validation/reference status and the closeout's current-status preface now identify BIC-01–BIC-16. `release-gate.ps1` counts open P0/P1/P2 rows; `validate-software-complete.ps1` refuses a completion claim while any active BIC row remains open. This correction changes no BIC implementation status.
- Keep Chat as home, Normal/Advanced disclosure, Detect → Locate existing / Install with PaRuX / Skip, and PARUX_MANAGED / USER_MANAGED / SYSTEM_DETECTED ownership. Preserve pairing, LAN authorization, Gaming hard-off, STOP/cancellation, backup safety and user data. Never silently alter USER_MANAGED installations.
- DONE requires the applicable implementation, focused/regression tests, production integration, failure/recovery, platform/resource/security checks and truthful status reconciliation. A descriptor, text-contract assertion, mock, successful compile or newly committed test that was not run is insufficient.

| ID | Priority | Status | Deliverable / closure focus |
|---|---|---|---|
| BIC-16 | P0 | PARTIAL | Autonomous model discovery, validation, promotion and beginner-safe Simple mode |
| BIC-01 | P1 | DONE | Correct active ledger state beyond 1,000 events |
| BIC-02 | P1 | DONE | Immutable benchmark start and complete edit-scope audit |
| BIC-03 | P1 | PARTIAL | Representative independent evaluation and valid winner rules |
| BIC-04 | P1 | PARTIAL | Unified GPU/backend inventory and correct shared-memory budgets |
| BIC-05 | P1 | PARTIAL | Explicit, tested Ollama request/response compatibility |
| BIC-06 | P1 | PARTIAL | All workspace navigation reachable under real WinUI layouts |
| BIC-07 | P1 | PARTIAL | Commit-linked release artifacts and usable signed update delivery |
| BIC-08 | P1 | PARTIAL | Honest ONNX capabilities, request cancellation and warm recovery |
| BIC-09 | P2 | PARTIAL | Efficient coding orchestration and native editor review |
| BIC-10 | P2 | PARTIAL | Incremental semantic indexing for add/remove and project-file coverage |
| BIC-11 | P2 | PARTIAL | Tokenizer-bound cache identity and final prompt budget correctness |
| BIC-12 | P2 | DONE | Native workbook formulas, editing, charts and validation |
| BIC-13 | P2 | PARTIAL | Media, training and voice depth, reproducibility and measured latency |
| BIC-14 | P2 | DONE | Browser/mobile workflow coverage and paired-client acceptance |
| BIC-15 | P2 | PARTIAL | Isolated backup pools, strict local inference and listener-race checks |
| BIC-17 | P1 | DONE | Universal Local AI Gateway and one-click Claude Code/Codex/OpenCode integrations |

### 2026-10-06 Release Classification: Mandatory Gates vs Documented Residuals

| BIC ID | Classification | Priority | Status | Rationale & Gate Definition |
|---|---|---|---|---|
| **BIC-16** | Mandatory Gate | P0 | PARTIAL | S3a/S3b versioned ld1 launch descriptor, S4 manual-selection gate linearization, S5 recommendation coordinator (Pending/Active CAS, rollback, restart reconcile, STOP/Gaming guards), S6 routing consult (0-overhead probe), S7 discovery endpoint gating, S8 Gaming cancellation of evaluation jobs. All implemented and verified PASS. Fresh cohort promotion evaluated NoWinner on RTX 5080 (fails closed, AUTO authority disabled as safety guard). |
| **BIC-01** | Mandatory Gate | P1 | DONE | Correct active ledger state beyond 1,000 events verified. |
| **BIC-02** | Mandatory Gate | P1 | DONE | Immutable benchmark start and complete edit-scope audit verified. |
| **BIC-03** | Mandatory Gate | P1 | PARTIAL | Evaluation harness with 30 tasks (parux-eval-v1.json), quality floor 80%, 8 mandatory cases, immutable verifiers, objective verdict rules (-VerdictSelfTest). Complete multi-provider matrix is a documented performance residual. |
| **BIC-04** | Mandatory Gate | P1 | PARTIAL | DXGI unified hardware inventory, accurate NVIDIA device-wide memory.free VRAM sampling, dynamic RAM admission, UMA single pool, Gaming resource release. AMD/Intel live dedicated VRAM query is a documented residual. |
| **BIC-05** | Mandatory Gate | P1 | PARTIAL | Ollama HTTP protocol mapping (/api/chat, /api/generate, /api/tags, /api/show, /api/ps), typed upstream timeout diagnostics (elapsed ms, requested model, resolved model), mid-stream backend crash NDJSON terminal error frames ({"done":true,"done_reason":"error","error":"..."}), capability advertising ["completion", "chat", "tools"]. All 43/43 tests pass. |
| **BIC-06** | Mandatory Gate | P1 | PARTIAL | Complete WinUI workspace reachability (narrow 560x560, compact, wide, collapsed rail), 50-item bounded history, in-process Win32 SHBrowseForFolder STA thread fallback for sandboxed sessions. FlaUI suites 59/59 Smoke, 7/7 ExplicitDiscovery, 1/1 Narrow Reachability 100% green. OS DPI scaling (100/125/150%) is a documented owner-manual residual. |
| **BIC-07** | Mandatory Gate | P1 | PARTIAL | Version bump 1.9.6, automated MSI build (build-msi.ps1 -Release), signed update manifest envelope, CycloneDX SBOM (79 components), local-only Android APK build (publish-android-apk.ps1 -LocalOnly), asset verification (verify-release-assets.ps1). Third-party Authenticode certificate is BLOCKED-EXTERNAL (unsigned MSI with Unknown Publisher accepted). |
| **BIC-08** | Documented Residual | P1 | PARTIAL | ONNX GenAI request cancellation, warm recovery, CPU fallback, and thinking control rejection verified. AMD XDNA NPU execution provider on Windows ML is BLOCKED-EXTERNAL (unsupported hardware profile). |
| **BIC-09** | Mandatory Gate | P2 | PARTIAL | 4 low security findings closed (benchmark mode disable-only, typed exit code, desktop execution lease, Completed parent cascade), AppContainer path length guard (< 185 chars), real Core-owned coding task S4 UI confirm+apply verified PASS (1m09s, real-s4.trx). |
| **BIC-10** | Mandatory Gate | P2 | PARTIAL | Incremental SQLite semantic indexing, transactional add/remove, prefix deletion, parity with full rebuild verified. 50k multi-language benchmark is a documented residual. |
| **BIC-11** | Mandatory Gate | P2 | PARTIAL | Tokenizer bound cache identity (alias + file identity), direct-engine pre-inference token calculation, strict token budget bounds verified (46/46 tests green). Non-llama counting estimation is a documented residual. |
| **BIC-12** | Mandatory Gate | P2 | DONE | Native Excel workbook formulas, charts, styles, and validation verified. |
| **BIC-13** | Mandatory Gate | P2 | PARTIAL | Media engine isolation, speech cancellation protocol, isolated CPython managed toolchain (voice-core-preflight-01), PCM-to-WAV streaming. Radeon 780M LLM/Vision training is BLOCKED-EXTERNAL / unsupported. Subjective human media quality is a documented unperformed evaluation. |
| **BIC-14** | Mandatory Gate | P2 | DONE | Browser/mobile workflow coverage and paired-client acceptance verified. |
| **BIC-15** | Mandatory Gate | P2 | PARTIAL | SQLite pool isolation, exclusive IPv4/IPv6 listener binding, strict local inference (CloudFallback disabled). Elevated loopback-only packet capture (bic15-v4 pktmon/netsh with positive control) is a pre-release gate. |
| **BIC-17** | Mandatory Gate | P1 | DONE | Universal Local AI Gateway and one-click integrations verified. |

## 2026-12-05 — Goal-driven Automations with a model per step (PARTIAL)

Owner priority for Oarux / RBG PaRuX: describe a result once, preview and
run it, then save and optionally schedule it, without manually assembling
agents or choosing models. Real trend research must use owner-approved public
Internet sources, while inference in every AI step uses the best suitable
local model. Drafting a social post must not authorize its publication.
3D-print ideas are one example, not a limitation. This extends the mandatory plan. Continue the
existing gaps after the first actual workflow; no gate or release scope
is removed. Reuse WorkflowService/TaskStore, the local Smart Router,
automation trigger store and the existing permission and Gaming controls.

| ID | Acceptance | Status |
|---|---|---|
| PRX-AUTO-001 | In Simple mode enter a goal and select approved read-only sources. Preview a bounded DAG, step purposes, information passed, triggers/limits, and actions needing approval. Do not execute, save an enabled schedule, or give additional permissions from generated text. Advanced exposes those same settings and model decision details. | PARTIAL: preview and exact-scope Desktop approval/activation are in main; paired operator proposal and owner review are integrated. Complete generic workflow editing and native UI acceptance remain open. |
| PRX-AUTO-002 | Rank a compatible model for each step using operation, complexity, evidenced fit/capability, live resources and the chosen policy. Do deterministic sorting/deduplication without inference. Explain selected model, reason, fallback/refusal. This automation lane remains local for all inference and does not fall back to a cloud model. | PARTIAL: extraction and synthesis route separately to verified local runtime bindings. Missing/unsuitable models fail without cloud fallback; real model routing, comparative quality and multi-profile validation remain open. |
| PRX-AUTO-003 | Run an editable version on demand and optionally on an owner-approved schedule. Persist one run per trigger, bounded outputs and sourced predecessor evidence; make Stop, deadline, retry, pause for Gaming and interrupted run recovery visible. No email, posting, filesystem mutation, shell or desktop automation from the generated read-only template. | PARTIAL: approved-scope scheduling, bounded sources and drafts, pause/Stop, expiration and interruption recovery are integrated. No catch-up replay; general editing/on-demand parity and native acceptance remain open. |
| PRX-AUTO-004 | Validate the read-only example end to end: scan user-approved public sources for 3D-print trends, deduplicate, produce and rank ten proposals when evidence supports them, cite source links/dates and separate observations from predictions. Verify a second real run that researches public trends and produces social drafts, never publishing them. Reuse the same contract with authorized project material for a test-priority digest and with mod release notes for a compatibility digest. Prove real tool failure/no-source states, offline local execution, exact runtime selection on two model profiles, and WinUI accessibility. | NOT RUN for live acceptance. Scoped fixtures do not verify true trend independence, model quality or native behavior. |
| PRX-AUTO-005 | Use a paired phone to propose a workflow, manage an exact approved revision, view explicitly shared results and stop a selected run; require PC owner approval for new scope. The PC runs without the phone app open. | PARTIAL: Android operator proposal, Desktop review, exact-revision share, pause and Stop are integrated. Whole-device, Windows UI, and end-to-end LAN validation remain NOT RUN. |

Standing scope and Android: approve a saved, versioned scope once: outward
query, permitted hosts, page and runtime budgets, schedule, output location
and allowed read-only actions. Subsequent scheduled runs collect within
that same scope without asking per link or per run; changing the scope
requires a new approval. Paired Android can prepare the workflow, review
its scope, manage the schedule and pause/stop a run, and read results and
sources, according to the paired principal's privileges. Existing viewers
do not gain execution authority; a permitted operator can work with an
approved scope, not expand it silently. Scope changes must be owner-approved,
not inferred from a web page. The paired PC runs local inference without
requiring the Android app to stay open. The bounded batch now also runs on the PC scheduler after explicit owner
approval and activation. Published content and new outward scope remain
separate decisions.

Research quality gate: require a focused question, period and locale where
relevant; prioritize original, dated, relevant sources; retain the exact
link and supporting excerpt per observation. Treat retrieval time as
distinct from publication date. Collapse republished copies; distinguish
independent corroboration from repeated reporting. Where the evidence is
old, thin or contradictory, report the gap instead of presenting a trend
or inventing enough ideas to meet a quota. Label creative hypotheses
separately from observed demand. The current Deep Research no-finding and
citation guards are prerequisites, not trend validation.

First launch uses read-only sources and local inference, with no arbitrary
commands, offensive workflows or externally visible actions. A template,
its scheduled execution and any later side effects are separate permissions.

## Physical Windows PC acceptance — required alongside the software backlog

The former "Sole remaining gate" interpretation is superseded: BIC-01 through BIC-16 contain actionable software work. After implementing the relevant fixes and reconciling stale status-only contracts, run the full local gate on the target workstation without diagnostic skip switches:

```powershell
powershell -ExecutionPolicy Bypass -File tools\validate-software-complete.ps1 -IncludeAndroid
```

Then execute the produced binaries and acceptance matrix on that same PC. The run must cover:

- clean restore/build/test/publish plus MSI install/upgrade/uninstall lifecycle;
- WinUI, tray, overlays, clipboard/file pickers, local browser, Computer Use and OS integration;
- real GPU selection, model load/unload, VRAM/RAM pressure, cancellation/recovery, sustained load and thermal behavior;
- ComfyUI/Diffusers and image/video/audio/3D/training execution on the installed hardware stack;
- Windows ML provider discovery/readiness, resident ONNX Runtime GenAI generation, cancellation/reload/fallback and any actual GPU/NPU/CPU EP present;
- same-hardware Engine Race for eligible GGUF/EXL3/ONNX variants and proof that only exact, same-quality measured winners promote;
- same-machine competitor benchmarks for every performance claim intended for release;
- Android test/lint/APK build and optional emulator paired-client smoke/instrumentation from the same workstation.

Promote the reference status to `REFERENCE_VERIFIED` only when the active software backlog and all applicable acceptance rows are closed with evidence for the exact candidate commit/configuration. An explicitly unsupported hardware profile is not a passed profile, and publication credentials are assessed separately. Until those conditions are met, retain an honest PARTIAL/BLOCKED-EXTERNAL item status and **PHYSICAL_PC_ACCEPTANCE_REQUIRED** for the remaining Windows acceptance; do not restore the blanket software-complete conclusion from historical text or descriptor tests.

## Release 5.0.0 runbook

Not started for publication. Follow this order and stop at the first failing gate.

1. Freeze one clean commit on `main`; bump `<PaRuXProductVersion>` in `Directory.Build.props` and the Android version
   consistently with the repository rules (`v4.10.0` is already published).
2. Run every gate in "Open work" section 1 on that commit; fix root causes and add a regression test for each failure.
3. Build the artifacts from the same commit: Windows MSI (`scripts\build-msi.ps1 -Release`, needs the owner-accepted WiX 7
   EULA via `PARUX_ACCEPT_WIX7_EULA=1`, an Authenticode PFX via `PARUX_SIGN_PFX` / `PARUX_SIGN_PFX_PASSWORD` and the
   manifest key via `PARUX_RELEASE_PRIVATE_KEY`), Corporate Lite offline ZIP (`scripts\build-corporate-lite.ps1`),
   Android APK (`scripts\publish-android-apk.ps1`, keystore through `PARUX_ANDROID_KEYSTORE` and the two password
   variables), CycloneDX SBOM (`scripts\generate-sbom.ps1 -Scope all`). Signing material stays outside the repository;
   never print, log or commit keys, passwords or tokens. Recompute SHA-256 after signing.
4. Verify: Authenticode and update envelope, `apksigner` and 16 KiB alignment, Corporate manifest and offline smoke,
   `scripts\verify-release-assets.ps1`.
5. Update `HANDOFF.md`, `docs/TEST_RESULTS.md`, `docs/RELEASE_READINESS.md`, the gap register, the traceability matrix,
   the changelog and the install/update/rollback guide with the real SHAs, artifacts, hashes and outcomes.
6. `tools\check-public-safety.ps1 -Mode Range -Range origin/main..HEAD` must exit 0, then a normal push (never a force
   push, never GitHub Actions), tag, and publish the release with signed assets, checksums, SBOM and notes. Tagging and
   publishing need the owner's explicit confirmation in the session.

## Where the evidence is

- Frozen history of every dated entry and work queue: [docs/validation/PARUX_EXECUTION_PLAN_HISTORY_2026-12-06.md](docs/validation/PARUX_EXECUTION_PLAN_HISTORY_2026-12-06.md).
- Row-by-row audit of the old plan against code (2026-12-01): [docs/PLAN_AUDIT_2026-12-01.md](docs/PLAN_AUDIT_2026-12-01.md).
- Test and validation records: `docs/TEST_RESULTS.md`, `docs/validation/`, local runs under the ignored `.ai/artifacts/`.
- Competitor and performance measurements: `docs/COMPETITOR_BENCHMARK_2026-11-27.md`, `docs/COMPETITOR_BENCHMARK_2026-11-28.md`.
