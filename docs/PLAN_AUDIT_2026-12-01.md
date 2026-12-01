# PARUX_EXECUTION_PLAN.md — full status audit (2026-12-01)

Every PARTIAL / MISSING / BLOCKED / "not verified" entry of `PARUX_EXECUTION_PLAN.md` (4,904 lines at audit time) was re-checked
against the working tree by four read-only audits (one per quarter of the plan). Status values:
DONE-CODE (code + automated tests present), NEEDS-REAL-EVIDENCE (code present; acceptance needs hardware, real weights, a clean PC
or an owner action), MISSING-CODE, SUPERSEDED.

Caveats: evidence is file/symbol presence, not a test run per row; rows marked "not located" are low-confidence MISSING;
plan line numbers refer to the plan before the 2026-12-01 consolidated section was prepended.

Closed after the audit on 2026-11-30/12-01 (working tree, tested): ComfyUI-GGUF pin + real install/verify (L1/L3, L4902);
audio/music Model Hub navigation (L4904, done earlier); production SQLite ClearAllPools (L3876-3937); McpServerPresetCatalog tests
(L4054); setup-profile failure text IT (L4852); premature "context too small" log (L4706); SEC-F01 tuning-flag loopback hardening;
SEC-F09/SEC-F11 confirmed already fixed; foreign listener on the text port causing 503 (new, real run); Qwen-Image 2.1 sampler hint
routing (new, real run); MSI search-property casing (new, MSI build); real first-token and FLUX/Qwen-Image/Wan 5B generation evidence.



## Mainline development continuation (2026-12-01, after v4.10.0)

The historical counts below are the original audit snapshot, not a recalculated backlog. The following source changes were integrated directly on main, without GitHub Actions:

| Audit row | Source progress | Evidence | Remaining |
|---|---|---|---|
| L295: RAG disk-full handling | PARTIAL — explicit job failure and actionable UI implemented | KnowledgeIndex.IsIndexDiskFull (SQLITE_FULL and Windows disk-full HRESULTs); large-PDF catch propagates full-volume failure instead of writing another problem; KnowledgeJobService publishes terminal index_disk_full inline; bilingual Settings message; KnowledgeIndexTests synthetic classification and interrupted-folder recovery. Commits 59dd7238, e8464a78, b7235c6b, 1681072f. | Run focused tests, real SQLite full-volume/large-PDF checkpoint and restart acceptance; physical Corporate PC. |
| L45: controller bridge stop at Console end | PARTIAL — new catalog-located XOutput defaults to StopWithConsole, existing saved choices remain unchanged | SupportAppCatalog.DefaultStopWithConsole; Settings passes the catalog ID only for the creation default, keeping located copies USER_MANAGED. Exact process PID/start-time/path required; unverifiable stops fail closed and failed stale replacement cannot launch duplicates. SupportAppTests regressions. Commits 26ad2a0e, 682ccd2a, a4d60a61, 149f8747, 71eebaeb. | Run focused tests; physical XOutput/Playnite lifecycle and already-running external copy; existing entries may need the owner to enable StopWithConsole. |
| L73 / BIC-11: token usage in tool-loop replies | PARTIAL — per-reply aggregation implemented | StreamingMcpToolLoop captures explicit provider usage and timings per round, preserves explicit counts regardless of arrival order, emits one final OpenAI-style usage snapshot before DONE. Unknown fields in any round stay unknown; no cross-round speed averaging. ChatTokenUsage prevents integer overflow and /usage reports per-metric coverage. StreamingMcpToolLoopTests, ChatTokenUsageTests, ToolCallRepairTests. Commits d18cc86a, 06450730, aa5b77c6, d4e126e5, 50d99773, cd73ec3b, 01806825. | Windows build, focused xUnit and live llama-server /usage verification; tokenizer accuracy for non-llama and actual MCP provider payloads remains a separate gap. |
| L300 / L1148 / GOS-07: HTTP restart-resumable downloads | PARTIAL — durable HTTP queue and explicit resume implemented | Separate DPAPI CurrentUser sidecar with bounded authenticated recovery records; save before transfer, restore paused with original ID and independently supplied checksum; revalidate destination and partial identity; derive byte count from disk; never auto-start or restore installer consent; delete recovery record on cancellation/publication. GameDownloadManagerTests includes encrypted source, partial Range, checksum, corrupt manifest, foreign partial and Gaming guards. Commits 7762e1fe, 31ba1b84, 2a9bf1f5. | Windows build, focused xUnit, abrupt Core termination and real download acceptance. External qBittorrent restart recovery is still excluded; unavailable destinations and ambiguous already-published files are conservatively skipped. Expired signed URLs require a fresh source; encrypted recovery is best effort if storage fails. |
| L355: System.Drawing.Common mismatch (sub-item) | Already aligned before this continuation | App, Server and UITests project references all specify 10.0.15 on the v4.10 mainline. | Gradle license fields remain a separate check; no new dependency change. |

Validation: source reviewed and tests authored; no native .NET build, xUnit, FlaUI, release or physical PC run performed in this connector-only session. Do not mark the rows DONE or adjust historical totals until the focused suites and relevant acceptance run. Suggested local filter: `dotnet test tests/PaRuX.Server.Tests/PaRuX.Server.Tests.csproj --filter "FullyQualifiedName~KnowledgeIndexTests|FullyQualifiedName~KnowledgeLargePdfTests|FullyQualifiedName~SupportAppTests"` (Windows .NET 10 checkout).

The root execution plan is too large for the connector to return its complete text. This continuation is recorded in its existing referenced per-row audit rather than risking truncation of the root plan.

---

## Part 1

# PARUX_EXECUTION_PLAN.md audit, lines 1-1230 (read-only)

Scope: plan lines 1-1230 (chronological log, newest first). Method: every entry was read; non-DONE items were checked against the working tree on `main` (Grep/Glob/Read, file presence, `git branch`/`git show`). No files were edited, no `dotnet` build/test was run, no secrets were read.

Status meanings: DONE-CODE = implementation and automated tests exist in code. NEEDS-REAL-EVIDENCE = code/tests exist, acceptance needs hardware, a real model, a real account, a clean PC or owner action. MISSING-CODE = required code or tests are absent (or the plan explicitly lists them as not built and this audit found no implementation). SUPERSEDED = removed or replaced by a later decision or evidence (later line cited).

Key supersessions: L70 (2026-11-22 owner direction) and the removal map `docs/GAMING_REMOVAL_MAP_2026-11-22.md` (steps 1-6, 8 DONE; step 7 cancelled by owner; step 9 docs/regression open). Native Gaming/TV/library UI removed in commits `526f9c7e` (step 5: achievements, extensions, Discover, wishlist, smart collections) and `2b929cc6` (step 8). Standard Portable discontinued (L49). Release v4.9.0 published (L11) supersedes the "signed release BLOCKED" entries (L35, L33).

Note on "git branches": only `main` and `origin/main` exist. The `worktree-agent-*`, `wip/*` and `integration/*` branches named in the plan are not present locally.

| plan line | item (short) | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| L1, L3 (2026-11-30) | Screen/streaming display choice and consent (stableId, knownDisplays) | PARTIAL / "MISSING: app never sends target" (L3) | NEEDS-REAL-EVIDENCE | Server `Orchestration/Gaming/StreamingModeService.cs`, `StreamingEndpoints.cs`, `GamingDisplayTopologyService.cs`; App `Services/StreamingDisplayChoice.cs`, `PlayniteClient.cs:110` sends display payload. L1 (newer) supersedes the L3 "MISSING" note | Physical monitor / Sunshine streaming run |
| L1, L3 | ComfyUI-GGUF managed support (pinned commit, hash-locked gguf wheel, SHA check, rollback) | PARTIAL (WIP) | NEEDS-REAL-EVIDENCE | `Server/Assets/config/comfyui-gguf-pin.json`, `managed-locks/lora-convert.lock.txt`, `ComfyGgufNodeService` / `ComfyGgufNodeEndpoints`; test `ComfyGgufNodeServiceTests` | Owner approval of ~100 KB archive download; real install and verify inside ComfyUI |
| L1, L3 | Gaming pad actions: on-screen keyboard, SendHotkey, launch program, close foreground window (double press) | PARTIAL | DONE-CODE | App `Services/PadActionModel.cs` (OnScreenKeyboard, SendHotkey, CloseForegroundWindow); PadActionEngine linked into `tests/PaRuX.Server.Tests` | Physical pad run; check Gaming hard-off blocks hotkey/close |
| L1, L3, L5 | Media: HF metadata search, ComfyUI calibration (no silent fallback, object_info fail-closed), MediaSetup queue race, Runtime Manager per-card install | PARTIAL | DONE-CODE | `Server/ComfyCalibrationHarness.cs`, `MediaDiscoveryService.cs`, `MediaSetupService.cs`, `ModelDiscoveryPolicy` (plan-listed tests not individually re-run) | GPU run of ComfyUI jobs; live search already proven (L3/L5) |
| L1 | Real weights for Qwen-Image / Wan / FLUX generation; text-model first-token benchmark | NOT RUN | NEEDS-REAL-EVIDENCE | plan only | Approved downloads (tens of GB), RTX run, same-hardware benchmark |
| L1, L15, L43, L45, L281, L321 | MSI build and WiX EULA acceptance; clean-machine MSI install/upgrade/uninstall | BLOCKED (owner) / NOT RUN | NEEDS-REAL-EVIDENCE | `installer/PaRuX.Setup/Package.wxs`; release v4.9.0 MSI in L11 | Owner accepts WiX EULA; elevated install/upgrade/uninstall on clean PC/VM |
| L1, L9, L43, L100, L102, L106, L137, L104, L141 | Physical controller, TV, Playnite, cold start, real pads (Stadia 18D1/9400, 8BitDo), real Stadia to HidHide to ViGEm forwarding | BLOCKED-EXTERNAL / UNVERIFIED | NEEDS-REAL-EVIDENCE | `Services/` raw pad code, `VirtualPadForwardingSessionTests`, `PadFeelTests`, `VirtualPadActivationTests` | Physical pads, TV, HidHide + ViGEm installed, real game presses |
| L13 | Model suggestion upgrade (34 curated GGUF, FirstModelAdvisor, EN/IT) | PASS (partial FlaUI) | DONE-CODE | `Server/FirstModelAdvisor.cs`; FlaUI `ModelHubSuggestionsCoverageTests` 2/2 | `ModelHubSuggestionLaneCoverageTests` blocked by UIPI (automation only) |
| L15, L11 | Releases v4.8.0 and v4.9.0 (signed, published) | release assets published | NEEDS-REAL-EVIDENCE | L11 asset list (signed MSI, APK, Corporate ZIP) | Clean-PC MSI install, physical phone, managed corporate PC, multi-GPU profiles |
| L17 | Corporate RAM admission by commit headroom; retrieval server lease and 45 s grace; bounded recovery | PARTIAL | NEEDS-REAL-EVIDENCE | `RuntimeMemoryBudget.EvaluateCorporate`; `LlamaRetrievalServer.cs`; `CorporateCommitAdmissionTests`, `CorporateDynamicMemoryTests`, `RetrievalEngineEmbeddingResilienceTests` | Real corporate PC under load (GetPerformanceInfo trimmable heuristic unmeasured) |
| L19 (supersedes L25, L29 "not done") | Opt-in Internet tunnel for paired phones (cloudflared, TunnelBoundaryMiddleware, DPAPI named token) | PARTIAL / UI_NOT_VERIFIED | NEEDS-REAL-EVIDENCE | `Server/RemoteAccessService.cs`; tests `RemoteTunnelTests` (covers TunnelBoundaryMiddleware, CloudflaredPin) | Desktop UI, physical phone, named token on a real Cloudflare account, non-Windows |
| L21 | Character Studio: dataset policies, trainer component, `/api/v2/characters/*`, CharacterBindingPolicy, image-job binding, wizard | PARTIAL | NEEDS-REAL-EVIDENCE | `Server/CharacterStudio/` (CharacterStudioEndpoints.cs); `CharacterStudioTests` | Live wizard UI, real face-likeness, full `/api/v1/jobs` with CharacterId vs live ComfyUI, managed Install end to end, vision captions on a real photo |
| L23 | Stat-validated text file cache (StampedTextFileCache) | PARTIAL | DONE-CODE | `Server/StampedTextFileCache`; `StampedTextFileCacheTests` | End-to-end gain below noise |
| L23 | Open lead: tool-enabled turns count the rendered prompt twice (3-4 ms) | open lead | MISSING-CODE | no change found | Fix double render |
| L23 | CUDA 13.5 patched llama build (per-request speculative opt-out) | rejected | SUPERSEDED | L23 decision: not bundled | Nothing (decision recorded) |
| L25 | Phone negative prompt and per-job media model choice | not done | MISSING-CODE | no NegativePrompt field in `PaRuX.Contracts` / `PaRuX.Server` media request; none in `PaRuX.Android` | Add server field, Android UI |
| L25, L27 | Android phone-parity slice: runtime load, document upload, incognito, delete/copy/regenerate, IT/EN resources | PARTIAL, no device | NEEDS-REAL-EVIDENCE | `PaRuX.Android/app/src/main/res/values-it` exists; `app/src/test/.../LocalizationResourcesTest.kt` | Physical phone run; Tools/PC Studio/Goals hard-coded strings still open (ratchet) |
| L25, L29 | Chat tools parity: parux_search_chats, parux_propose_setting (allow-list card), per-chat background | PARTIAL, no FlaUI | DONE-CODE | `Server/AgentSkills/AgentSkillTools.cs`, `SkillPermissionPolicy.cs`; `ChatBackgroundImagePolicyTests`, `WorkspaceChatPoliciesTests` | Visual / FlaUI check |
| L25 | Simple/Advanced first-run UX batch, onboarding, LU parity batch | UI_NOT_VERIFIED | DONE-CODE | `WorkspaceNavigationOrder`, `SetupProfilePolicy`, `FirstModelAdvisor` (see rows below) | Live UI check |
| L29 | Marginalia keyless search provider in web-search chain | PARTIAL | DONE-CODE | Server `MarginaliaSearchProvider`; `WebSearchProviderChainTests`, `WebSearchResponseBoundsTests` | Settings toggle not seen live |
| L29 | Per-chat custom CSS (LU parity) | open | MISSING-CODE | no "custom css" match in `src/` | Implement or drop |
| L31 | Perf parity: Wan 1280x704x49, FastWan quality, Desktop UI, warm tiny-prompt TTFT | PARTIAL | NEEDS-REAL-EVIDENCE | `docs/COMPETITOR_BENCHMARK_2026-11-28.md` (plan) | GPU runs, Desktop UI/FlaUI |
| L33 | v4.7.0 physical PC acceptance | PARTIAL | NEEDS-REAL-EVIDENCE | plan | Physical PC acceptance (later v4.9.0 release in L11 partly supersedes) |
| L35 | Chat hot path perf; signed release BLOCKED-EXTERNAL | BLOCKED | SUPERSEDED | L11 (v4.9.0 signed and published) | — |
| L37 | Corporate UI/runtime fix, CUDA single slot, ComfyUI RAM eviction (/free), Goal v2 single-criterion verifier | PARTIAL | NEEDS-REAL-EVIDENCE | `MediaCachedRamAdmissionTests`, `GoalModeV2VerifierTests` | GPU end-to-end ComfyUI eviction; real corporate PC; Windows reboot sign-in test |
| L41 | Training Lab: job submit/refresh takes 40-120 s with "Validating..." only | open | NEEDS-REAL-EVIDENCE | not re-verified in UI | Live UI check |
| L41 | Full-16bit job output path; full-model GGUF export UI | open | SUPERSEDED | L39: "Export GGUF & add to models" for full16 verified in Chat selector | — |
| L43 | v4.6.0 not verified list: corporate PC (AppLocker/EDR/8 GB), 2+ GPU training host, phone, reboot sign-in test, pad with running game, 3D viewer, clean PC, Linux/macOS | NOT VERIFIED | NEEDS-REAL-EVIDENCE | plan | Those hardware runs |
| L45 | Defect: empty `Redist` folder left after MSI uninstall | known defect | NEEDS-REAL-EVIDENCE | `Package.wxs` lines 296-302: `RemoveFolder ... On="uninstall"` for REDISTDIR | MSI uninstall on clean machine |
| L45 | Defect: XOutput/pad bridge not stopped when Console ends unless StopWithConsole set per app | known defect | MISSING-CODE | `Orchestration/Gaming/SupportAppRunner.cs:203` uses StopWithConsole; default false (`SupportAppInstaller.cs:138`); no automatic stop | Decide default or stop on Console/Playnite exit |
| L45, L47 | Multi-GPU training | open | MISSING-CODE | no multi-GPU path found | Implement plus multi-GPU hardware |
| L45 | Linux / macOS support | out of scope | MISSING-CODE | — | Product decision |
| L45 | Competitor benchmarks and usability comparison (Playnite, LU, AnythingLLM, Unsloth) | open | NEEDS-REAL-EVIDENCE | `docs/COMPETITOR_*` | Same-hardware graceful runs |
| L47 | Compiled-not-exercised integration batch (Canvas preview, token usage, prompt variables, doc pins, chat appearance, group regenerate, MCP REST, loop guard, OpenAPI bodies, ONNX error surfacing, managed Python in chat, etc.) | compiled only | DONE-CODE | `CanvasPreviewPolicy`, `ChatTokenUsage` tests, `ProjectChatSettingsTests`, `ChatAppearancePolicyTests`, `AgentLoopGuardTests`, `ConstrainedOutputGuardTests`, `McpClientRegistry.cs`, `OpenApiBodySchemas.cs` | FlaUI / real-app exercise; Paperless and Confluence connector tests not located by name |
| L47 | Abliteration | open | MISSING-CODE | — | Legal review first (owner) |
| L49 | Standard Portable discontinued | decision | DONE-CODE | `scripts/build-portable.ps1` absent; `portable-layout.ps1`, `portable-offline-assets.ps1` remain | — |
| L52 (1) | Corporate automatic fallback to smaller bundled GGUF when memory plan refuses default | implemented, partial acceptance | NEEDS-REAL-EVIDENCE | plan L52; `CorporateCpuMemoryPlannerTests` | Rebuilt package low-memory stage, UI rendering, restricted corporate PC |
| L52 (2) | Portable layout with only PaRuX.exe at root | PARTIAL | NEEDS-REAL-EVIDENCE | `scripts/portable-layout.ps1` | Full package build with real assets; AppLocker/EDR; signing |
| L52 (3) | Corporate real-PC evidence, signing, WiX EULA, APK, FlaUI, physical Playnite/TV/pad | open | NEEDS-REAL-EVIDENCE | — | Same owner hardware |
| L54 | Aniki install reverses swap on failed ownership write; streamed AI tool executor needs explicit `tool_calls` finish, 4 KiB SSE bound | source-only | DONE-CODE | `ConstrainedOutputGuardTests` / tool admission (per plan L56, L67); individual test names not located | Windows build, xUnit, FlaUI; real Playnite/Aniki |
| L56 | AI preflight rejects unadvertised tool names, duplicate keys, oversized args; Playnite handoff cleanup | source-only, not run on Windows | DONE-CODE | `ConstrainedOutputGuardTests`; Playnite files in `Orchestration/Gaming/Playnite/` | Native Windows run |
| L58 | Playnite-first direct fullscreen with native Console fallback | PARTIAL | SUPERSEDED | L70; removal map step 3 (native TV presenter removed) | — |
| L61 | Console priority: Aniki Helper detection, native Console Home removal after handoff | PARTIAL | SUPERSEDED | L70; removal map step 3 | Aniki Helper physical acceptance (see Playnite row) |
| L63, L65 | Keep six `worktree-agent-*` WIP branches until reviewed; resume-on-other-PC notes | process | SUPERSEDED | `git branch --all`: only `main`, `origin/main` | Owner confirms whether L47 branch list was integrated or retired |
| L67 | Slice A: ConstrainedOutputGuard, agent loop guard, MCP REST lifecycle (start/stop/reload/timeout), OpenAPI bodies, in-chat Python approval card, Code execution settings | PARTIAL | DONE-CODE | `Server/Gateway/ConstrainedOutputGuard` (+`ConstrainedOutputGuardTests`), `AgentLoopGuardTests`, `McpClientRegistry.cs`, `Gateway/OpenApiBodySchemas.cs` | Real llama-server grammar run, AppContainer run from app, FlaUI, MCP stop/start against a live server, approval preview cut at 1,800 chars |
| L73 | Slice B: Canvas HTML/SVG preview, server token usage, project prompt variables and pins, chat appearance/theme import, group regenerate | PARTIAL | DONE-CODE | `CanvasPreviewPolicy`, `ChatTokenUsage` tests, `ProjectChatSettingsTests`, `ChatAppearancePolicyTests`, `GroupChatService.cs` | FlaUI, WebView2 live sandbox check, real-model usage check, pin token counts estimated |
| L73 | Tool-loop turns report no token usage | open | MISSING-CODE | plan L73 | Usage reporting for tool-loop turns |
| L75 | Playnite Console Mode component: locator, launcher, session tracker, session service, installer, owner routes, settings | PARTIAL (fakes only) | NEEDS-REAL-EVIDENCE | `Orchestration/Gaming/Playnite/*`; App `PlayniteLauncherTests`, `PlayniteLauncherSurfaceTests`, `PlayniteLauncherRequestPolicyTests` | Real Playnite install/launch, Steam/Epic child detection, pause, installer switches, display placement |
| L81, L84 (Gaming Home hero/shelves/focus) | Native Gaming Home checkpoint | PARTIAL | SUPERSEDED | removal map step 4 (`GamingHomeView`, `GameHeroCard`, `GameShelfFeed` deleted); L70 | — |
| L84, L144-146 | After-sign-in app list (schema, store, runner, trigger policy, owner API, Settings UI) | PARTIAL | NEEDS-REAL-EVIDENCE | `SignInAppListTests`, `SignInAppListPersistenceTests`, `SignInTriggerPolicy` (Server) | Real sign-in trigger and launch; import always saves disabled |
| L84, L144-146 | FlaUI test for after-sign-in app list | not done | MISSING-CODE | no FlaUI test located (plan L146) | Add FlaUI test |
| L84 | HDR streaming display journal | MISSING | MISSING-CODE | `GamingDisplayModeService.cs` refuses HDR/WCG mode changes; no HDR journal | See HDR row (L234) |
| L84 | Live `TextLoad` (-lv 4) pass by PaRuX | not passed | NEEDS-REAL-EVIDENCE | plan only | Run with PaRuX-managed runtime |
| L90 | Sign-in start: scheduled task "PaRuX at sign-in", window choice, last-sign-in health check | PARTIAL | NEEDS-REAL-EVIDENCE | `LogonStartupTests`; `LogonStartup` Server code | Real sign-in with new build; MSI uninstall removes task? (not verified) |
| L94 | Sign-in support apps: SupportApps, runner, pinned downloader, never-pause list | PARTIAL | NEEDS-REAL-EVIDENCE | `SupportAppTests`; `Orchestration/Gaming/SupportApp*.cs` | Real sign-in; real helper download (only one pinned entry); Console session |
| L100, L102 | ViGEmBus + HidHide bundling in MSI (optional, consent) | "NOT DONE" at L100 | DONE-CODE | `Package.wxs` optional VIGEMBUS / HIDHIDE / SUNSHINE Redist features (lines 210-248) | Clean-PC install with consent |
| L104 | TV mode with any controller (View switch, raw-pad navigator, WinUI focus fixes) | real-app with simulated pad | SUPERSEDED | L70; removal map step 3 (native TV presenter deleted) | Physical TV/pad (see Console navigation row) |
| L106 | SteamGridDB per-game artwork gallery (dialog not opened, live API not called) | PARTIAL | SUPERSEDED | removal map step 4 deleted `SteamGridDbArtworkDialog`, `SteamGridDbGallery` | — |
| L106, L118, L137 | Direct cloud-save providers (Steam Cloud/Drive etc.) | BLOCKED-EXTERNAL | MISSING-CODE | only local save backup sync found (`Orchestration/Gaming/GameSaveBackupSync.cs`, `GameSaveBackupConflicts.cs`); no provider integration | Provider implementation plus real accounts |
| L106, L118, L137 | Owned-store install / repair / move (Steam, Epic, GOG) | BLOCKED-EXTERNAL / MISSING | MISSING-CODE | only discovery and launch handoffs (`SteamGameDiscoveryProvider.cs`, Epic/GOG handoffs) | Install/repair lifecycle plus accounts |
| L106, L116, L137, L153, L176 | Cold start (0.7-1.3 s before, 0.54 s median later) vs Playnite 0.4 s; competitor idle and first-token numbers | open perf gap | NEEDS-REAL-EVIDENCE | plan L153, L176 | Reference-PC measurement, graceful Playnite/LU runs |
| L108 | Real-model coding task (Qwen3-Coder-30B) passes end to end | PASS | DONE-CODE | `RealCodingTaskTests` (plan); `CodingAgentService`; `CodingChildScheduler` | Repeat on clean profile |
| L108 | Interpreter root grant once per user instead of per workspace profile | open | MISSING-CODE | plan L108 | Implement (first-task latency ~90 s) |
| L110, L112 | Coding task round 1-2 defects; 4B model cannot complete coding task | defects fixed | SUPERSEDED | L108 later rounds | — |
| L114 | Default GPU choice: Vulkan iGPU vs CUDA on NVIDIA; prefer CUDA after consent | open | SUPERSEDED | L777 (CUDA offered on NVIDIA), L781 (CUDA 13.4 runtime) | — |
| L116 | Undo of applied coding-task changes | PARTIAL | DONE-CODE | `CodeWorktreeApplyService` (UndoAsync); `CodeWorktreeApplyServiceTests`; FlaUI `Applied_coding_task_changes_can_be_undone_...` (2/2) | Click on button in FlaUI not covered in plan |
| L116 | Undo for shadow (non-Git) targets and multi-repository apply | not covered | MISSING-CODE | plan L116 | Implement |
| L122 | Achievements beyond Steam (RetroAchievements), toasts | PARTIAL | SUPERSEDED | removed in commit `526f9c7e` (removal map step 5); no RetroAchievements code on main | Epic achievements remain MISSING (plan) |
| L124 | Game extensions (Documents\PaRuX\Extensions manifests, library themes) | PARTIAL | SUPERSEDED | removed in commit `526f9c7e` (step 5) | — |
| L128 | Dictation: push-to-talk (hold mic / Ctrl+Space), filler removal | PARTIAL | DONE-CODE | App `Services/DictationText.cs`; `DictationTests` (DictationText / PushToTalkGesture) | Real mic, pointer hold/release, transcription |
| L128 | Dictation into any other app via global hotkey | not done | MISSING-CODE | `App/Services/HotkeyService.cs` registers only the app hotkey; dictation is composer-only | Implement system-wide dictation |
| L131 | OpenAI-compatible local server provider (opt-in) and presets | merged | DONE-CODE | `Server/TrainingToolsEndpoints.cs:79` (`/api/v1/ai/openai-compatible/presets`) | Real vLLM / KoboldCpp run (see next row) |
| L131 | Real vLLM / KoboldCpp run | NOT RUN | NEEDS-REAL-EVIDENCE | — | Real backends |
| L131 | Chat rewind with undo; website and watched-folder knowledge sources; accent picker; save-sync conflict preview | merged | DONE-CODE | `KnowledgeWatchAndRetrievalTests`; `GameSaveBackupConflicts.cs` | FlaUI for new UI; save-sync "preferred" choice is a label only (no action) |
| L131 | Emulator recipes shadPS4 / mGBA / ScummVM / Xenia / Snes9x | unverified | NEEDS-REAL-EVIDENCE | plan | Installed-version acceptance |
| L131 | Embedder picker beyond Automatic / Keyword (vector identity tagging prerequisite) | prerequisite | MISSING-CODE | no identity-tagged embedder selection located (low confidence: only generic "embedder" references in App) | Implement identity tagging, then picker |
| L141 | Per-game controller profile (PadFeel) applied to virtual pad | PARTIAL | DONE-CODE | `PadFeelTests`; `VirtualPadForwardingSessionTests` | Full HidHide to ViGEm run with game profile (see controller row) |
| L152-170, L174-198 | Native library / Playnite library / sections / hero / collections / DPI audit (2026-11-19 batch) | PARTIAL | SUPERSEDED | removal map steps 2-4 and 8; L70 | Playnite library import kept (see next row) |
| L174 | Playnite library import (LiteDB, read-only copy) | PARTIAL, real copy verified | DONE-CODE | Server `PlayniteImportEndpoints`, `PlayniteLibraryReader` (kept per removal map C5) | LiteDB advisory re-check on each update |
| L176 | Competitor startup and idle measurements invalid for Playnite / LU | invalid | NEEDS-REAL-EVIDENCE | `.ai/artifacts/competitors` (not in repo) | Graceful-shutdown re-measurement |
| L200, L206 | UAI-04 workbook review in Chat (preview, discard, save) | PARTIAL | DONE-CODE | workbook edit tool; `AgentOrchestratorTests` / related workbook tests; real FlaUI discard/save 73 s (plan) | Full desktop regression; durable resume; real STOP/restart acceptance (NEEDS-REAL-EVIDENCE) |
| L208-220 | Corporate lease serialization, preflight reclaim, recycled-PID ancestry check (`16bbdb31`) | PARTIAL | DONE-CODE | plan commits `c6ab1c48`, `16bbdb31` | Installed MSIX App; explicit-model routing; indexed retrieval; low-memory hardware |
| L208-220, L216 | ONNX concurrent unload race: deterministic reproduction | open | MISSING-CODE | no ONNX unload-race test located in `tests/` | Add deterministic race test |
| L222-227 | Priority 2: UAI-01 to UAI-07 durable agent task with bounded permissions, STOP, recovery | PARTIAL | NEEDS-REAL-EVIDENCE | coding task passes (L108); plan L224 says native STOP and durable resume still open | Native STOP and restart acceptance; durable resume |
| L229 | UAI-08 to UAI-12: connector SDK, delegated Microsoft 365 and Google access, approved writes, cross-app flows | MISSING | MISSING-CODE | no connector SDK / Graph / Google API integration found in `src/` | Implement with consent model |
| L229 | UAI-19: optional connector and plugin lifecycle and trust | MISSING | MISSING-CODE | plugin uninstall exists (see plugin row); connector lifecycle absent | Connector lifecycle and trust |
| L225 | UAI-13 to UAI-15: model/creation workflows, held-out training, export and reload | PARTIAL | NEEDS-REAL-EVIDENCE | real generation (L43 CUDA, L43 3D), training and export (L39, L41, L43) | Held-out eval, unsupported-hardware matrix |
| L227 | UAI-17 to UAI-18: clean MSI, real 8 GB Corporate, firewall-blocked, OCR, disk-full, browser and Android pairing, controller, TV/HDR, RTX/eGPU | open | NEEDS-REAL-EVIDENCE | — | Hardware and owner runs |
| L234-251 | PR #9 HDR/TV draft: read-only CCD HDR probe, per-game HDR Require policy, mode-change refusal | PARTIAL, NOT RELEASED | DONE-CODE | `Server/Orchestration/Gaming/GamingDisplayModeService.cs` (refuses resolution/Hz change when HDR/WCG active) | Native Windows acceptance (BLOCKED-EXTERNAL) |
| L249, L234 | Transactional opt-in HDR state toggle with restoration journal (P0 next) | not built | MISSING-CODE | `GamingDisplayModeService.cs:89-94` refuses; no HDR toggle or restore journal found | Implement and accept on native Windows |
| L234, L303, L452 | VRR and HDR streaming handling (GAM-007) | NOT IMPLEMENTED | MISSING-CODE | only UI display panels mention VRR (`GamingDevicesPanel.cs`, `SettingsView.ConsoleDisplays.cs`) | Implement or document limitation |
| L254, L264 | 4.2.0 open items: MSI clean machine, firewall-blocked network, real 8 GB PC, OCR, disk-full, Android real-Core pairing, Store certification (owner), SmartScreen | open | NEEDS-REAL-EVIDENCE | plan | Hardware and owner actions |
| L264, L281 | Roles, per-user policies (Corporate) | MISSING | MISSING-CODE | no multi-user role model found (`RoleProfilePolicy` is model-role selection) | Design and implement |
| L264, L281 | Audit log | MISSING | MISSING-CODE | `Server/AuditLogService.cs` exists (hash-chained) but records plugin install/remove only | Extend to Corporate-relevant actions |
| L266-268 | QA-052: real game check for AI child processes under Gaming hard-off | pending | SUPERSEDED | L312 (2026-11-14 real proof for speech, retrieval, uv, LoRA children) | — |
| L270-285, L312 | GOS-09 hard-off of AI children: in-game FPS delta | FPS NOT RUN | NEEDS-REAL-EVIDENCE | L312 children proof done; `tools/test-gaming-hardoff-children.ps1` | Real FPS measurement in a game |
| L279 | Game ZIP drop-in mods: enable / disable / update missing; no mod entry on game card | PARTIAL | MISSING-CODE | gap stated in plan L279 (not re-grepped) | Enable/disable/update and card entry |
| L279 | Temporary game patch on suspended game | NOT RUN | NEEDS-REAL-EVIDENCE | plan | Real suspended game |
| L279, L280 | Plugin bundle uninstall and reinstall (no endpoint, per plan) | MISSING (per plan) | DONE-CODE | `Server/ProductV2Endpoints.cs:159` DELETE `/api/v2/plugins/{pluginId}/{version}`; `PluginBundleService.cs:251` | Reinstall after uninstall not verified by test |
| L281 | Corporate Lite Offline Portable 4.2.0: firewall-blocked, real 8 GB PC, clean non-developer PC, OCR, disk-full | NOT RUN | NEEDS-REAL-EVIDENCE | — | Admin, hardware |
| L281 | LAN access and browser passphrase portal on real app | unit tests only | NEEDS-REAL-EVIDENCE | `WebSignInHardeningTests.cs` | Real browser and LAN test |
| L283 | Corporate 503 root cause: router fit with CPU-only profile | FIXED | DONE-CODE | `CorporateFitPolicy`; `CorporateFitAndOnboardingTests.cs` | — |
| L285 | Gaming hard-off answers 409 for uv engine installs | fixed | DONE-CODE | plan L285 | — |
| L291 (Core) | SEC-F05 default-deny browser sessions; real browser check | real browser NOT RUN | NEEDS-REAL-EVIDENCE | `WebSignInHardeningTests.cs` | Real browser |
| L291 (Core), L353 | SEC-F09: pairing code length and rate limits done; bearer/device token expiry open | PARTIAL | MISSING-CODE | pairing-code expiry in `Server/RemoteAccessService.cs`; no bearer token expiry found | Token expiry design and tests |
| L291 (Core), L353 | SEC-F11: one-use loopback browser launch codes | fixed | DONE-CODE | `WebSignInHardeningTests.cs` | — |
| L291, L341 | exFAT state folder: honest refusal | NOT RUN | NEEDS-REAL-EVIDENCE | `Server/ServerState.cs` references exFAT | Real exFAT volume |
| L291, L346 | Gateway falls back to another port (fixed client URL) | design gap | MISSING-CODE | plan L346 | Optional port fallback |
| L292 (AI Engine), L273 | SEC-F01 ComfyUI API unauthenticated (llama-server key done) | open | MISSING-CODE | plan L273 (ComfyUI still unauthenticated) | Per-launch key for ComfyUI |
| L292, L339 | Diffusers image generation, ExLlamaV3, CUDA torch closure, Avatar video | BLOCKED-HW | NEEDS-REAL-EVIDENCE | plan | NVIDIA GPU run |
| L292, L348 | Avatar install on PC without C++ toolchain | typed honest state | NEEDS-REAL-EVIDENCE | plan L348 | PC with toolchain or verified prebuilt wheel |
| L293 | AI Assistant: SEC-F04 residual, SEC-F15, BIC-06, BIC-09 | open | NEEDS-REAL-EVIDENCE | plan | Security review and real agent runs |
| L294 | Training Engine: SEC-F13; LoRA-convert probe-only | superseded by real runs | SUPERSEDED | L39, L43 (real QLoRA, DoRA, GGUF export) | — |
| L295 | RAG: OCR, resume, disk-full handling | open | DONE-CODE | `Knowledge/KnowledgeIndex.LargePdf.cs` (paged OCR, checkpoints, `ocr_mode`); `KnowledgeLargePdfTests` | Scanned/mixed-language PDF gate; 30k-page run |
| L295 | RAG: explicit disk-full handling in indexing | open | MISSING-CODE | no explicit disk-full handling in `Server/Knowledge/` | Implement and test |
| L296, L373-375 | Computer Use: instance identity bound to PID/path/window plus process creation time; keyboard recheck before key-down | DONE (code) | DONE-CODE | `App/Services/ComputerUseTaskAppLease.cs`, `ComputerUseGuiProofLedger.cs` (ProcessStartTimeUtcTicks) | Real UIA and process-replacement E2E |
| L296, L375 | Check-to-input race not eliminated; real keyboard/focus/revocation test | known limit | NEEDS-REAL-EVIDENCE | plan L373-375 | Real desktop test |
| L297 | Gaming engine: in-game FPS delta; SEC-F16 | open | NEEDS-REAL-EVIDENCE | plan | FPS measurement |
| L298, L315, L343, L449 | Game library GAM-004 (virtualization, cover-size control, grouping) | partly done | SUPERSEDED | virtualization verified L315 (2026-11-14); View menu cover-size and grouping L152/L190; native UI removed (removal map step 4) | — |
| L298, L450 | GAM-005: save-folder detection / hints (PCGamingWiki-style table) | NOT IMPLEMENTED | MISSING-CODE | save-folder suggestion exists in `GameSaveBackupEndpoints.cs`; no PCGamingWiki table | Add hints table or drop |
| L299, L451 | Store providers: itch.io | MISSING | MISSING-CODE | no itch.io provider in `src/` | Implement or drop |
| L299 | Steam/Epic/GOG real scan on reference PC | not run | NEEDS-REAL-EVIDENCE | plan | Real scan, GAM-003 first-visit prompt (see row) |
| L300 | Download manager: torrent transports (embedded MonoTorrent and external qBittorrent) | PARTIAL | DONE-CODE | `Orchestration/Gaming/Downloads/EmbeddedTorrentTransport.cs`, `ExternalTorrentClientTransport.cs`, `GameDownloadManager.cs` | Seeded-peer proof; real qBittorrent client (L890) |
| L300, L1148 | Download manager: restart recovery of interrupted downloads | not persisted | MISSING-CODE | L1148: interrupted jobs intentionally not persisted | Design and implement |
| L300, L340 | Download archive-size limit 8 GiB (download side) | not verified | MISSING-CODE | only backup-import limit found (`BackupImportGuardMiddleware.cs:20`) | Implement download-side limit |
| L300 | Quota test and two real concurrent portable installs | not run | NEEDS-REAL-EVIDENCE | plan | Real concurrent installs |
| L301 | Emulator Manager: one installed emulator launched from library with passing FlaUI test; GOS-14 templates unverified | open | NEEDS-REAL-EVIDENCE | `EmulatorManagerTests` (plan) | Installed emulator plus FlaUI |
| L302 | Input Hub: per-controller-type button labels | MISSING | MISSING-CODE | no controller-type label mapping found | Implement |
| L302, L312 | Input Hub: physical button presses; virtual Xbox pad needs ViGEm driver | BLOCKED-HW / BLOCKED-EXTERNAL | NEEDS-REAL-EVIDENCE | plan | Physical pads, driver |
| L303, L1039 | Display routing: TV routing for windowed games (OwnedGameWindowPlacementService) | DONE in code | NEEDS-REAL-EVIDENCE | `OwnedGameWindowPlacementPolicyTests`, `GamingDisplayTopologyTests`; `Server/Orchestration/Gaming/` | Dual-monitor and TV physical tests |
| L303, L1039, L914 | Native exclusive-fullscreen monitor selection; generic window routing; per-emulator native screen setting | not possible universally | MISSING-CODE | plan L1048, L1011 | Per-emulator integration (design work) |
| L303 | Moonlight session starts Gaming via Sunshine trigger and restores display | not run | NEEDS-REAL-EVIDENCE | Sunshine trigger in `GamingProfileStore.cs` | Real Moonlight session |
| L304 | Voice Home: speech children stop on Gaming entry (GOS-09) | proven | SUPERSEDED | L312 (real proof 2026-11-14) | — |
| L305 | Hardware & performance: low-spec profile, CPU-only, RAG latency; 2 h soak | PARTIAL | NEEDS-REAL-EVIDENCE | 2 h soak PASS in L331; low-spec and RAG latency not run | Low-spec runs |
| L306 | Extensions: MCP OAuth review; SEC-F05 browser routes | open | NEEDS-REAL-EVIDENCE | `Server/McpOAuthCoordinator.cs` exists; security review not evidenced | Security review and real browser |
| L307 | Corporate Services: clean non-developer 8 GB PC, network off, OCR, disk-full, SEC-M3, SEC-F08 ACL | open | NEEDS-REAL-EVIDENCE | SEC-F08 implemented: `ServerState.cs` refuses publish when ACL cannot be restricted (L407) | Clean PC and ACL tests on NTFS, FAT, reparse point |
| L308 | Update and distribution: MSI elevated install/upgrade/uninstall, APK on physical device, WACK | partly done | NEEDS-REAL-EVIDENCE | L43, L45, L11 real MSI work | Clean install, APK device, WACK |
| L310 (#3), L324 | Discovery promotion setting persisted but not enforced | open | DONE-CODE | `Server/CandidateRecommendationService.cs:164` calls `ModelDiscoveryPolicy.DecidePromotion` | Confirm with UI test |
| L310 (#4), L457 | PERF-003 escalation swap timing | NOT PROVEN | NEEDS-REAL-EVIDENCE | plan | RTX eGPU attached |
| L310 (#9) | Computer Use real-desktop proof | open | NEEDS-REAL-EVIDENCE | plan | Real desktop run |
| L310 (#10), L320, L342 | Localization remainder: Android Italian, Model Hub catalogue English, Integrations strings | partial | MISSING-CODE | `values-it` exists; `LocalizationResourcesTest.kt` ratchet; English strings noted in plan | Finish remaining strings |
| L321, L416 | Rebuild all packages from one clean commit; sign; verify; WACK | open | NEEDS-REAL-EVIDENCE | v4.9.0 packages (L11) | Clean rebuild evidence, signing verify on new build |
| L322 | Corporate on throttled 8 GB CPU-only profile (SIMULATED) | open | NEEDS-REAL-EVIDENCE | plan | Throttled run |
| L329-332 | MSIX first run, package identity, WACK, Store screenshots | owner-elevated | NEEDS-REAL-EVIDENCE | `scripts/build-msix.ps1`; `docs/store/` | Owner runs trust-and-install, WACK |
| L334 | Store screenshots: screenshot 8 and Detect/Locate/Install/Skip screen blocked; Italian screens English | partial | NEEDS-REAL-EVIDENCE | `docs/store/screenshots/` (9 PNG per plan) | Missing screens; Italian copy fix (see localization row) |
| L336 | Display topology simulation (1 or 2 monitors, negative coordinates, hot removal) | DONE in tests | DONE-CODE | `DisplayTopologySimulationTests` (38 cases) | Physical TV / second monitor |
| L341 | Real browser pairing after SEC-F05 / F09 / F10 fixes | owed | NEEDS-REAL-EVIDENCE | plan | Real browser and Android pairing |
| L346, L349 | CreateProcess "not a valid application" dialog: cause unidentified | open | NEEDS-REAL-EVIDENCE | plan L327, L349 | Investigate on clean environment |
| L347 | uv hashes only named build requirements (Low) | open | DONE-CODE | `packaging` build-constraints lock (plan L276) | — |
| L355 | SEC-F11 token in URL query (browser login) | open | NEEDS-REAL-EVIDENCE | plan L361 | Browser check |
| L355 | Gradle licence fields; System.Drawing.Common version mismatch between App and Server | open | MISSING-CODE | plan L361 (not re-checked in this audit) | Align versions and licence fields |
| L355, L370 | ROUTE-KW: keyword routing outside document mode; Corporate auto document mode when folders indexed | open | MISSING-CODE | plan L370 (not re-checked) | Decide and implement |
| L355 | Store MSIX edition: install, WACK, Partner Center | built, not run | NEEDS-REAL-EVIDENCE | `scripts/build-msix.ps1`; `docs/store/` | Owner-run install and WACK |
| L366-369 | Cross-encoder reranking in KnowledgeIndex; spreadsheet rows as Header=value | done | DONE-CODE | plan L368 | — |
| L385-416 | Corporate standalone P0 gates: non-developer PC, 8-16 GB, missing/corrupt model or DLL, unwritable USB, no free disk, signed packages, Android pairing | open | NEEDS-REAL-EVIDENCE | plan | Clean-PC acceptance |
| L405 | GAM-003: first-visit Steam/Epic/GOG discovery prompt | PARTIAL | NEEDS-REAL-EVIDENCE | plan L405 (code claimed); FlaUI not run | FlaUI and real scan |
| L407 | SEC-F08 Corporate token refused when ACL cannot be restricted | PARTIAL | NEEDS-REAL-EVIDENCE | `ServerState.cs` | NTFS, FAT/exFAT, reparse-point tests |
| L420-430 | Competitor-gate table: Detect/Locate/Install/Skip first run; Hydra-class restartable downloads; FitGirl-style installer progress and rollback | open | MISSING-CODE | Hydra restart resume and FitGirl rollback not implemented (see rows L1148, L1176) | Implement or record as gap |
| L438-459 (REL-004) | FlaUI Regression intermittency: final run on final commit | intermittent | NEEDS-REAL-EVIDENCE | plan L443 | Full regression on final commit |
| L444 (UX-002) | Return to AI reachable from every Gaming section | NOT IMPLEMENTED | SUPERSEDED | removal map step 4 and L70 | — |
| L445 (REL-005) | Mode tab >= 44 px touch target | IMPLEMENTED, visual pending | SUPERSEDED | removal map step 6 (tabs collapsed) | — |
| L446 (GAM-001) | Per-game completion status and 0-10 score | TESTED (unit) | DONE-CODE | `Tests: GameCompletionStatusTests.cs` | FlaUI pending |
| L447 (GAM-002) | Compact toolbar so covers are above the fold | IMPLEMENTED, not visually verified | SUPERSEDED | removal map step 4 (native library UI removed) | — |
| L448 (GAM-003) | First-run "scan my stores" prompt | NOT IMPLEMENTED (then done L405) | NEEDS-REAL-EVIDENCE | see L405 row | — |
| L451 (GAM-006) | Update detection (Steam buildid), library export/backup, itch.io, achievements | NOT IMPLEMENTED | MISSING-CODE | buildid pending-update detection exists (`SteamGameDiscoveryProvider.cs` `UpdatePendingFromManifest`); export, itch.io missing | Library export/backup; itch.io |
| L452 (GAM-007) | Sunshine/Moonlight and HDR/VRR handling | NOT IMPLEMENTED | MISSING-CODE | see HDR/VRR row (L234) | Implement or document limitation |
| L453 (PKG-001) | MSI, Portable, Portable Corporate, APK installed on clean profile and signed | TESTED locally | NEEDS-REAL-EVIDENCE | plan | Clean profile install |
| L455 (PERF-001) | TTFT, tokens/s, VRAM, startup, in-game FPS (<2% regression) | PARTIAL | NEEDS-REAL-EVIDENCE | in-game FPS, OOM, CPU-only, RAG latency NOT RUN | Benchmarks |
| L456 (PERF-002) | Core idle memory and CPU | PARTIAL | SUPERSEDED | 2 h idle soak PASS (L331) | — |
| L458 (SEC-001) | Vulnerability scan (`dotnet list package --vulnerable`) and SEC-F01..F06 remediation | PARTIAL | NEEDS-REAL-EVIDENCE | `docs/SECURITY_REVIEW.md` (plan) | Run scan, re-review |
| L459 (REL-006) | Native verification of 17 SOURCE PARTIAL sections | NOT IMPLEMENTED | NEEDS-REAL-EVIDENCE | `.ai/artifacts/native-verification-matrix.md` not re-checked | Run native matrix |
| L460 (UX-001) | Scaling 100/125/150/200%, QHD/4K/TV, multi-monitor, WCAG AA | PARTIAL (200% only) | NEEDS-REAL-EVIDENCE | plan | Scaling and TV runs |
| L462-467 | Video-thumbnail cache: staging-file recovery, junction guard, invalidation of broken images | source-only | DONE-CODE | `MediaGalleryVideoThumbnailPolicy` / `Service.TrimCache`; `MediaGalleryVideoThumbnailPolicyTests` | Power-loss, junction, 10k-video native tests |
| L470-478 | Gallery video thumbnails via Windows shell (bounded cache 256 files / 32 MiB) | PARTIAL | DONE-CODE | `MediaGalleryVideoThumbnailService` (App) | Native acceptance (codecs, 10k, Gaming during extraction) |
| L470, L506 | Server-side video first-frame extraction | MISSING | SUPERSEDED | App-side Windows shell thumbnails (L470) | — |
| L480-488 | Gallery output recovery; Create preview decode bound (1280 px); Preview video on demand | PARTIAL | DONE-CODE | `MediaGalleryOutputRecoveryTests`; `MediaGalleryPreviewPolicy` | Native codec, Gaming teardown, 4K/8K memory |
| L490-498 | Gallery ownership-safe deletion (`MediaGalleryDeletionPolicy`) | PARTIAL | DONE-CODE | `MediaGalleryDeletionPolicyTests` | Hardlink alias and same-length+mtime replacement race (MISSING-CODE row below) |
| L490-498 | Deletion: hardlink alias and same-length+mtime race protection | follow-up | MISSING-CODE | plan L498 | Stable file identity (OS handle) |
| L500-506 | On-demand local image/video previews (no autoplay, decoder teardown) | PARTIAL | DONE-CODE | `MediaGalleryPreviewPolicyTests` | Real codecs, GPU/media decoder release |
| L508-514 | First-run automatic setup Italian presentation and recovery UX | PARTIAL | DONE-CODE | `OnboardingAutoSetupTests`; `OnboardingAutoSetupPresenter` | Dynamic Core strings not all translated (MISSING-CODE row) |
| L508, L514 | Dynamic Core detail and progress strings in Italian | open | MISSING-CODE | plan L514 | Translate |
| L516-522 | Runtime recovery guidance (Gaming guard, OOM, GGUF, bind conflict, timeouts) EN/IT | source-only | DONE-CODE | `RuntimeRecoveryGuidanceTests` | Low-spec validation, 13-inch FlaUI |
| L524-530 | Model Hub safe defaults and manual GGUF pin continuity | PARTIAL | DONE-CODE | `ModelHubQuantAdviceTests` | FlaUI on 4/8/16 GiB profiles |
| L532-541 | Runtime-authoritative quant advice; fail-closed controller binding; UMA budget | PARTIAL | DONE-CODE | `ModelHubQuantAdviceTests`; `VirtualPadActivationTests` | eGPU, UMA, two identical pads, 17+ devices, FPS |
| L543-556 | Chat model Quick Compare, browse sort, Android model browse policy, gallery concurrency | PARTIAL | DONE-CODE | `ChatModelPickerPolicyTests`; `MobileModelBrowsePolicyTest.kt` | Native and device acceptance |
| L558-570 | Chat media jobs: cancelling state, ETA, Android 8 MiB input bound, jobs polling stops on dispose | PARTIAL | DONE-CODE | `ChatMediaJobReconcilerTests`; `ChatScreen.kt` (`MAX_CHAT_IMAGE_BYTES`) | Device and native tests |
| L566 | Android completion notifications: baseline on first sync, no storm | authored | DONE-CODE | `JobCompletionNotificationPolicyTest.kt` | Device notification test |
| L572-581 | History backup safety: only SQLITE_CORRUPT/NOTADB triggers recovery; File.Replace promotion; verified snapshot before move | PARTIAL | DONE-CODE | `HistoryBackupSafetyTests` | Locked DB, full disk, power interruption native tests |
| L572-581, L594 | Group Chat: prompt bounds, unique model files, excerpt, no default-model restore before GPU lease | PARTIAL | DONE-CODE | `GroupChatVerdictTests`; `GroupChatService.cs` | 2-4 real models, single-GPU residency, Gaming hard-off |
| L594, L599 | Group Chat persistent history (parity with competitor) | not parity | MISSING-CODE | no persisted group-history store located in `GroupChatService.cs` (speaker regenerate exists, L47/L73) | Implement or record as gap |
| L599 | Interrupted-generation safe resume in Chat | open | MISSING-CODE | only `ContinueFinalMessage` located (`ChatProxyService.cs:1532`); no interrupted-stream resume found | Implement and test |
| L599 | On-device training quality metrics | open | MISSING-CODE | `DatasetQualityAnalyzer` exists; on-device quality metrics not located | Implement |
| L601-611 | Corporate >1,000 sources: SQL `json_each` allowlist, single-query readiness, top-k exact code coverage, DocumentSourcePicker paging | PARTIAL | DONE-CODE | `KnowledgeIndexTests`; `DocumentSourcePickerTests`; FlaUI `DocumentSearchUiTests` (plan) | 1k-10k folder benchmarks; native run |
| L611, L649, L656 | ANN / partitioned vector search for KnowledgeIndex (>100k chunks, CPU-limited PCs) | P1 MISSING | MISSING-CODE | `HnswVectorIndex.cs` is used only by `RagStore` and `RagVectorAcceleration` (Standard RAG); KnowledgeIndex semantic scan is O(N) | Wire HNSW or partitioned index into KnowledgeIndex |
| L613-637 | Corporate general-purpose grounding (`DocumentChatPlanner.GroundingInstruction`), fail-closed scope (`ChatDocumentScopeState`), scrollable source picker | PARTIAL | DONE-CODE | `DocumentChatPlanner`; `ChatDocumentScopeState`; `DocumentSourcePicker` | Windows and Android acceptance; 8/16 GiB offline runs |
| L635, L656 | Evidence gaps: table and figure OCR, document version authority, cross-source claim verification, document-level summaries | P1 | MISSING-CODE | no table/figure OCR or version-authority model in `Knowledge/`; `/contradictions` skill exists (partial); summary shortcut exists (L623) | Implement remaining evidence features |
| L639-656 | Corporate large PDF: paged text layer and OCR, SHA-bound checkpoints, staging tables, 2 GiB cap, FTS restriction before LIMIT | PARTIAL | DONE-CODE | `Knowledge/KnowledgeIndex.LargePdf.cs`; `KnowledgeLargePdfTests`; `KnowledgeLksTests` | 30k-page benchmark; scanned OCR; crash/restart at page checkpoints |
| L650 | Section-aware streaming `/diff` for giant documents | P1 MISSING | MISSING-CODE | `Knowledge/DocumentSkills.cs:116` refuses >12,000 chunks; no streaming section diff | Implement |
| L650 | Per-claim citation cross-check | P1 MISSING | MISSING-CODE | no independent claim-to-citation verifier found (`DocumentChatPlanner` requires citations only) | Implement |
| L656 | Adaptive indexing scheduler; PDF table/diagram OCR | P1 | MISSING-CODE | not located in `Knowledge/` | Implement |
| L658-665 (P0-AI-RECIPE) | SFT/DPO/KTO JSONL recipes from CSV/JSON/Parquet with SHA before publish | source | DONE-CODE | `Server/DatasetCurationService.TrainingRecipes.cs`; `TrainingDatasetRecipeTests` | Native training run |
| L658 (P0-GOS-HEALTH) | Game-library health/attention summary | source | SUPERSEDED | `GameLibraryHealthPolicy` absent on main (removal map step 8) | — |
| L665, L673 (P0-AI-LARGE-RECIPE) | Quick Training: 2,000-record preview and full-file verification with SHA binding | source | DONE-CODE | `QuickTrainingDatasetValidatorTests`; `QuickTrainingPolicyTests` | GPU run; late-invalid record cases on device |
| L666 (P0-QA) | Windows build, xUnit, exclusive FlaUI, native NVIDIA training, controller/TV, Gaming FPS <2%, Corporate 8 GB | BLOCKED-EXTERNAL | NEEDS-REAL-EVIDENCE | plan | Hardware and owner gates |
| L667 | Training: FP8 / 8-bit training | refused with reason | MISSING-CODE | `Intelligence/TrainingPrecisionAdmission.cs` refuses | Implement or keep refused |
| L667, L693 | Training: multi-GPU training; diffusion LoRA; reward-model fine-tuning; wider multimodal training | not done | MISSING-CODE | no implementation located | Implement with hardware |
| L667 | Training: DoRA, embedding-model LoRA, GSPO, full 16-bit SFT, export verify, GPU sampler, OpenAI-compatible presets, document recipe | source then real evidence | DONE-CODE | real evidence L39, L41, L43; `TrainingToolsEndpoints.cs:63,79`; `TrainingLabService` | Benchmark vs Unsloth (see next row) |
| L667, L677, L687, L693 | Controlled same-hardware benchmark vs Unsloth Studio and quality comparison | open | NEEDS-REAL-EVIDENCE | plan | Same-hardware runs |
| L677 | KTO binary-feedback training (4x4 physical batch, minority weighting) | source | DONE-CODE | `TrainingBatchShapePolicy`; `TrainingBatchShapeTests` | Managed Unsloth KTO run, checkpoint/resume, Gaming hard-off |
| L681 | Completion-only SFT loss (`completion_only_loss`) | source | DONE-CODE | `Server/TrainingLabService.cs` | Token-mask check across template families |
| L687 | 16-bit LoRA, target presets, SFT packing, ORPO | source | DONE-CODE | `TrainingPrecisionAdmission`; runner paths | Native QLoRA / LoRA16 / DPO / ORPO runs |
| L695 | Quick Training LoRA/QLoRA (SFT or DPO only, capped profile) | source | DONE-CODE | `QuickTrainingPolicyTests` | Native SFT/DPO run and negative cases |
| L668 | Store install / update / repair / move; direct cloud-save sync; metadata and achievement APIs | MISSING / PARTIAL | MISSING-CODE | local save sync exists; store install/repair absent; achievements removed (`526f9c7e`) | Implement or record as gap |
| L669 | P2: native recomp adapters, leaderboard/accounts, deep mod ecosystem | MISSING | MISSING-CODE | — | Out of scope / future |
| L701-715 | Corporate CPU runtime readiness: text-cpu backend, onboarding readiness policy, GGUF 4-byte header check | source | DONE-CODE | `SettingsSectionVisibilityPolicyTests`; `OnboardingTextReadinessPolicyTests`; `CorporateCpuWiringSourceContractTests`; `ExternalModelStoreImporter.cs` | Native CPU inference, 7-min cold start, malformed import with disk-full, 13-inch FlaUI |
| L717-727 | Corporate first-run: CPU runtime treated as present, model handoff, invisible-workspace cancellation | source | DONE-CODE | `AdaptiveWorkspaceUiContractTests`; `OnboardingReturnAndReadinessCoverageTests`; `ProfileLifecycleSourceContractTests` | Native release-gate run |
| L729-740 | Setup-aware navigation and settings (Corporate, AI-only, Gaming-only); Corporate Chat-first layout | source | DONE-CODE | `WorkspaceNavigationOrderTests`; `SettingsCategoryPolicyTests`; `SetupProfilePolicyTests`; `SetupProfileTransitionTests` | FlaUI at 13-inch / 125-200% DPI, keyboard, controller |
| L741 | Model import staging with atomic promote after byte-count verification | source | DONE-CODE | `ModelDownloadServiceTests`; `ModelDownloadService.ImportManagedModel` | Disk-full and power-loss on real PC |
| L743-753 | Corporate dynamic GGUF import and "Model Downloads" opt-in launcher | source | DONE-CODE | `scripts/build-corporate-lite.ps1` (launcher generation, line 468); `CorporateLiteSourceContractTests`; `CorporateMode.ModelDownloadsAllowed` | Offline CPU chat with real tokens; egress 403; IT-approved transfer; ZIP size/RSS/TTFT |
| L755-761 | Onboarding phase 1: compact layout, manual expander, Model Hub compact actions, progress bars | source | DONE-CODE | `AdaptiveWorkspaceUiContractTests` | Keyboard, controller, 13-inch, High Contrast FlaUI |
| L755-761 | Global model-download status visible from Chat with accessible pause and cancel | open | MISSING-CODE | not located | Implement |
| L763-768 | Standard Portable: bundled Vulkan runtime and essential-only packaging | source | SUPERSEDED | L49 (Standard Portable discontinued) | — |
| L769 | Game-guide question admission (NUL/control-char rejection) | source | DONE-CODE | plan L769 | — |
| L772-773 | PX Orbit approved icon sheet applied to exe/tray/Android | applied | NEEDS-REAL-EVIDENCE | `tools/branding/verify-px-orbit-assets.ps1`; assets | 16/32 px visual, icon cache, Android device |
| L777-779 | First real-hardware run: CUDA runtime offered on NVIDIA; Vulkan device selector picks discrete GPU | fixed | DONE-CODE | `VulkanDeviceSelectorTests` (plan); `OnboardingView.AutoSetup.cs` | Microphone, controllers, TV routing, real game launch, MSI install |
| L781-791 | Real-app certification open items: MSI install (WiX EULA), repo rename (owner), hi-res icon original, Android pairing and remote control, microphone/voice, SteamGridDB live API, controllers/TV/virtual pad | open | NEEDS-REAL-EVIDENCE | plan | Owner actions and hardware |
| L793-799 | PX Orbit branding integration (source) and GOS-01 | source | DONE-CODE | `tools/branding/verify-px-orbit-assets.ps1` | Visual, icon-cache, Android, trademark review (see GOS-01 row) |
| L801-813 | AI|Gaming top tabs and Playnite/Xbox-style library slices 1-6 (sort/filter, cover grid, edit/remove, play time, AI library tools) | plan | SUPERSEDED | L70; removal map steps 2-6, 8 (tabs collapsed, native library removed) | Slice 1 retained as Games workspace |
| L816-821 | Steam-store style "Discover" recommendations; genre/tag metadata | plan | SUPERSEDED | Discover removed (`526f9c7e`, step 5) | — |
| L823-831 | Startup blocker (McpClientRegistry deadlock) and FlaUI counts | fixed | SUPERSEDED | later full runs (L1 17,105 tests; L284 full xUnit) | — |
| L834-865 | Native Gaming tiles, detail panel, Quick Play launch policy, theme repaint, empty state, Configure gear | source | SUPERSEDED | removal map step 4 (`GameTileGrid`, `GameDetailPanel`, `GamingHomeView` deleted) | Launch-consent logic moved to ManualGameLibraryView |
| L854 | Graphite brand candidate pipeline | source | SUPERSEDED | owner-approved PX Orbit (L793) | — |
| L866-884 | Dark Graphene UI: shared WinUI tokens, Android Compose colours, `tools/test-graphene-design.ps1` | source | DONE-CODE | `Styles/Theme.xaml` tokens; Android colours; `tools/test-graphene-design.ps1` | Light/Dark/High Contrast rendering, 100-200% DPI, Android device |
| L886-890 | Blocker on merged main (Server never completes startup) | resolved | SUPERSEDED | L827 (resolved) | — |
| L892-898 | GPU engine-level verification (RTX 5080, llama.cpp b12050) | engine level | SUPERSEDED | L777, L781, L791 (product-level runs) | — |
| L898 | Download manager: external torrent adapter with re-hash; install hand-off | planned | MISSING-CODE | transports exist (see L300 row); install hand-off not located | Implement install hand-off |
| L900-905 | PCSX2 Qt `-bigpicture` controller-first option | source | DONE-CODE | `EmulatorManagerTests` (plan) | Real PCSX2 + TV run |
| L907-911 | Race-free download worker admission (Gaming check and cancel token capture) | source | DONE-CODE | `GameDownloadManagerTests` | Run on Windows; Gaming during active streaming |
| L914-919 | Fail-closed selected-TV routing: TV role required, topology re-check, placement receipt | source | NEEDS-REAL-EVIDENCE | `OwnedGameWindowPlacementPolicyTests`; `GamingDisplayTopologyTests` | Physical dual monitor, unplug/replug, DPI |
| L921-927 | Immediate Gaming cancellation while staging lease is busy | source | DONE-CODE | `GamePackageStageTests`; `GameInstallerInspectionTests` | Two-process lock contention on Windows |
| L928-934 | Interrupted package-partial recovery (exact name, older than 24 h, bounded) | source | DONE-CODE | `GamePackageStageTests` | Crash mid-copy and storage exhaustion on Windows |
| L928, L1148, L1176 | Installer execution, unpack/install rollback, transactional install/uninstall | open | MISSING-CODE | plan L933, L1001, L1148 | Implement with rollback |
| L935-939 | Immutable cancellation token for instant-exit game (no ObjectDisposedException) | source | DONE-CODE | `GamingTransitionConcurrencyTests` (plan) | Real instant-exit executable |
| L942-948 | Manual-return reason for early-exit or live direct child | source | DONE-CODE | `OwnedGameChildExitGuardTests`; `VerifiedGameReturnSignalTests` | Real TV UI with 6 s bootstrapper |
| L950-957 | Owned child guard: Toolhelp direct-child veto before auto return | source | DONE-CODE | `OwnedGameChildExitGuardTests` | — |
| L950-957 | Launcher and grandchild process lifetime tracking | known limit | MISSING-CODE | plan L955, L1001 | Process-tree tracking (design) |
| L959-965 | Virtual pad worker fault recovery; retry after faulted stop | source | DONE-CODE | `VirtualPadForwardingSessionTests` | Hardware: ViGEm/HidHide, unplug while gaming, duplicate input |
| L968-974 | Store launch discovery guarded by Gaming admission (Steam/Epic/GOG) | source | DONE-CODE | `GamingStoreLaunchAdmissionTests` | Official clients, real game |
| L977-984 | Emulator import: persisted GameFilePath preflight, deleted-file refusal, backward compatible JSON | source | DONE-CODE | `EmulatorManagerTests`; `ManualGameLaunchTests` | Real Eden / Dolphin / PCSX2 launch |
| L987-992 | Portable folder scan streaming, cancellable, refuses linked parents | source | DONE-CODE | `GameFolderInspectorTests` | Large folders on local SSD |
| L995-1001 | Gaming hard-off for store and folder discovery | source | DONE-CODE | `GamingDiscoveryHardOffTests` | — |
| L1004-1011 | Console Home TV re-anchoring (ConsoleHomeRepositionPolicy) | source | SUPERSEDED | removal map step 3 (native TV presenter and re-anchoring deleted); L70 | — |
| L1014-1022 | One-pass emulator discovery across roots; hard-off cancellation | source | DONE-CODE | `EmulatorManagerTests` (plan names EmulatorDiscoverySinglePassTests) | Scan with Gaming transition mid-request; separate SSDs |
| L1027-1036 | Verified owned-game exit event; opt-in Console foreground after exit | source | SUPERSEDED | removal map step 3 (auto-show Console setting hidden, documented obsolete) | — (VerifiedGameReturnSignalTests remain as code) |
| L1052-1061 | TV role per connected screen (`ConsoleDisplaySelectionPolicy`) | source | SUPERSEDED | removal map step 3 (native Console presenter removed); streaming display choice kept (L1) | — |
| L1065-1073 | `LastVerifiedOwnedGameExit` notice; 15 s title read cache | source | DONE-CODE | `GamingTransitionConcurrencyTests`; `GameTitleCatalogTests` (plan) | Real game exit tests |
| L1078-1088 | Console controller search, read cache, GGUF quantizer sticky error, Eden SDL and MAME/Cemu flags | source | DONE-CODE | `GgufQuantizeServiceTests`; `EmulatorManagerTests` | Installed-version flag acceptance (Eden, MAME, Cemu); focus return for all emulators OPEN (MISSING-CODE row) |
| L1078-1088 | Focus return to Home for emulators and child launchers | open | MISSING-CODE | plan L1082, L1116 | Implement |
| L1092-1103 | Playnite-class installation choice (EmulatorName), session accounting, portable launch variants, GGUF SHA recheck | source | DONE-CODE | `GgufQuantizeServiceTests`; `ManualGameLibraryTests` (plan) | Real model quantization |
| L1107-1116 | GOS-11 emulator launch modes (fullscreen/windowed flags), `.partial` sidecar refusal, linked-path rejection | source | DONE-CODE | `EmulatorManagerTests`; `GgufQuantizeServiceTests` | Installed-version acceptance per emulator |
| L1107-1116, L1148 | Physical Gaming gate: fullscreen, controller navigation, TV focus, sleep/reboot recovery, XInput/DirectInput duplication | open | NEEDS-REAL-EVIDENCE | plan | Physical hardware |
| L1121-1129 | GOS-08 display-mode recovery: retain rollback on failed save; restart retry; unavailable mode never applied blindly | source | DONE-CODE | `GamingDisplayModeService.cs`; synthetic tests (plan) | Physical monitor, HDR/VRR, unplug, driver edge cases |
| L1121-1129 | Eden input profile, RetroArch core checks | source | DONE-CODE | `EmulatorManagerTests` (plan) | Physical controller and emulator run |
| L1128 | AI dataset: multimodal content arrays counted as non-text quality issue | source | DONE-CODE | MinHash / chat-template analyzer (`DatasetQualityAnalyzerTests`) | Tokenizer-aware truncation (open) |
| L1131-1146 | Competitive parity reference table: Hydra resumable downloads and store transaction; FitGirl-style installer progress and rollback; Codex diff review UX and app-level E2E | acceptance target | MISSING-CODE | Hydra restart resume, FitGirl rollback absent (rows L1148, L1176); diff review UX not verified | Implement installer transactions and resume; E2E evidence |
| L1148 | GOS-07: restart-resumable download, publisher verification, official installer/store adapters, transactional install/uninstall | open | MISSING-CODE | plan L1148 | Implement |
| L1150-1173 | GOS-07 staged local package flow: independent SHA-256 required, bounded 8 GiB, cross-process quota lock, inventory UI | source | DONE-CODE | `Server/Orchestration/Gaming/` `GamePackageStageService` (plan); `GamePackageStageTests`; `GameInstallerInspectionTests` | Windows filesystem, AV lock, disk-full, Gaming tests |
| L1158, L1162, L1166 | GOS-07 staging UI (inventory, confirmation, delete) | source | DONE-CODE | plan L1158-1166 | FlaUI run on Windows |
| L1172 | GOS-02/03: Quick Chat localization (IT/EN labels, tooltips) | source | DONE-CODE | plan L1172 | UI and screen-reader tests |
| L1174 | Quick Chat flat theme (no hard-coded dark gradients) | source | DONE-CODE | plan L1174 | Visual check |
| L1176, L1194 | ZIP and 7z extraction: per-file atomic publish; built-in ZIP reader; reparse and symlink refusal | source | DONE-CODE | `SafeArchiveExtractor` (plan); `GamingLocalFileSafetyPolicyTests` | Whole-archive rollback MISSING (see L1148); Windows recovery tests |
| L1178 | Playnite launcher identity hardening (image name check, serialised Start/Stop) | source | DONE-CODE | `GamingLauncherSafetyTests` | Real Playnite process acceptance |
| L1180 | Shared `GamingLocalFileSafetyPolicy` for helpers, Steam exe locator, package preflight | source | DONE-CODE | `GamingLocalFileSafetyPolicyTests` | Windows symlink and network-volume checks |
| L1186, L1202 | XOutput / input helper ownership; cancelled starts; Steam Big Picture via located exe; manual game junction-parent refusal | source | DONE-CODE | `GamingLauncherSafetyTests` | Live launcher tests |
| L1188 | GOG GALAXY explicit handoff with rollback | source | DONE-CODE | GOG launch endpoint and tests (plan) | Live GALAXY protocol test |
| L1190 | Branch `feature/parux-ai-gaming-os-foundation` retained until reviewed | process | SUPERSEDED | `git branch`: branch not present locally | Owner confirms it was retired |
| L1192 | Console and TV D-pad and left-stick navigation (`ConsoleNavigationPolicy`) | source | DONE-CODE | `ConsoleNavigationPolicyTests` | Physical controller and FlaUI |
| L1196 | Dependency boundary baseline and offline audit | source | DONE-CODE | `packaging/dependency-boundaries.json`; `tools/audit-dependency-boundaries.ps1` | Run gate on Windows |
| L1198 | GOS-05 first-party suspend default (win32native) | source | SUPERSEDED | L791 real Quick Resume pause/resume verified on Eden | — |
| L1200 | Epic Games Launcher protocol handoff | source | DONE-CODE | `EpicGameLaunchProtocolTests` | Real Epic legacy/preview launch |
| L1204 | Bounded 50-item library page window for store lists | source | DONE-CODE | `GameLibraryPageWindow` (kept per removal map step 8) | 10,000-title responsiveness; controller focus |
| L1206 | Shared store launch-ID policy (Steam/GOG/Epic) | source | DONE-CODE | `GameStoreLaunchIdPolicy` (plan); `GamingStoreLaunchAdmissionTests` | Real Epic manifests |
| L1212 | GOS-00 baseline: full screen inventory and migration matrix | IN PROGRESS | MISSING-CODE | no artifact found | Produce inventory and migration matrix |
| L1219 | GOS-01 rebranding and assets (PX Orbit, ICOs, Android mono, web client) | source | NEEDS-REAL-EVIDENCE | `tools/branding/verify-px-orbit-assets.ps1` | 16/20/24/32 px rendering, icon cache, Android mask, MSI, trademark review |
| L1224 | GOS-02 design system: live theme, keyboard, DPI, high contrast | source | NEEDS-REAL-EVIDENCE | `Styles/Theme.xaml`; `AccessibilityTests`; `ThemeResourceRegressionTests` | Rendered WCAG, DPI, theme switching |
| L1224 | GOS-02: complete hard-coded colour inventory and screen-by-screen migration | open | MISSING-CODE | plan L1226 | Inventory and migrate |


---

## Part 2

# PARUX_EXECUTION_PLAN.md audit 2: lines 1231-2460

Read-only audit. No repository files were edited and no builds or tests were run.

Method: each non-DONE entry in the range was checked against the working tree by path and test-class name (git ls-files, Grep, targeted greps for feature names), and against the 2026-11-22 owner direction (plan line 70) and `docs/GAMING_REMOVAL_MAP_2026-11-22.md` (steps 3-8 DONE 2026-11-25). "Test present" means a test file or class with that name exists. It does not mean the test was executed or passes. Where the plan asserts a thing is missing and I found no file for it, I say "not located".

Status legend:
- DONE-CODE: implementation and automated tests exist in current code.
- NEEDS-REAL-EVIDENCE: code and tests exist; acceptance needs real hardware, real model weights, a physical device, a clean PC, a live provider account, or owner action.
- MISSING-CODE: required code or tests are absent.
- SUPERSEDED: removed or replaced by a later decision or later evidence.

Rows that were already DONE in the plan (BIC-01, BIC-02, BIC-12, BIC-14, BIC-17, and the 2026-10-26 "item 1" real-UI fixes) are out of scope and not listed.

## A. Gaming track (GOS-00 to GOS-14), lines 1231-1431

| plan line | item | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 1231-1232 | GOS-02/03 shared navigation palette, Chat-first Home | PARTIAL (no visual audit) | **NEEDS-REAL-EVIDENCE** | tests/PaRuX.UITests/Tests/CommandPaletteUiTests.cs, NavigationLayoutReachabilityTests.cs, KeyboardTraversalCoverageTests.cs | Per-screen visual, keyboard, DPI and IT/EN audit on the real desktop |
| 1234-1239 | GOS-04 Console Shell: fullscreen Console/TV presenter, D-pad and B routing | IN PROGRESS | **SUPERSEDED** | Plan line 70 (2026-11-22 owner direction: native TV/Console UI removed); docs/GAMING_REMOVAL_MAP_2026-11-22.md step 3 DONE 2026-11-25 (`MainWindow.ConsoleMode.cs` removed). Not present in src: `AppWindowPresenterKind`, `MainWindow.ConsoleMode.cs`; tests/PaRuX.UITests has no ConsoleModeUiTests.cs | None for the presenter. ConsoleModeReadiness.cs and ConsoleStartupPolicy remain for Playnite console support (not audited further) |
| 1241-1244 | GOS-05 Input Hub: native detection, read-only XInput slots, explicit controller snapshot | IN PROGRESS | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/Orchestration/Gaming/Providers/InputProviders.cs, NativeXInputProbe.cs; tests NativeXInputProbeTests.cs, GamingInputSafetyPolicyTests.cs | Physical per-device, deadzone and latency tests |
| 1246-1257 | GOS-06 library and store backend: manual library, Steam/Epic/GOG local discovery, Steam launch handoff, profile store safety, cross-process leases | IN PROGRESS | **NEEDS-REAL-EVIDENCE** (backend KEEP per removal map) | src/PaRuX.Server/Orchestration/Gaming/ManualGameLibrary.cs, GamingProfileStore.cs, SteamInstallLocator.cs, GogGameDiscoveryProvider.cs, EpicGameDiscoveryProvider.cs; tests ManualGameLibraryTests.cs, SteamGameDiscoveryTests.cs, EpicGameDiscoveryTests.cs, GogGameDiscoveryTests.cs, SteamInstallLocatorTests.cs, GamingProfilePersistenceTests.cs | Real Steam, Epic and GOG installs; launch ownership and multi-PC storage tests; Windows build |
| 1246-1251 | GOS-06 native library UI (cards, filters, Detect-all, universal library panel) | IN PROGRESS | **SUPERSEDED** | Plan line 70; docs/GAMING_REMOVAL_MAP_2026-11-22.md steps 4 and 8 DONE 2026-11-25 (GamingHomeView, GameTileGrid, GameMetadataService etc. deleted). Residual `ManualGameLibraryView*.cs` and `GameDownloadsPanel.cs` remain as the kept Games workspace | None for the removed UI |
| 1259-1264 | GOS-07 installer preflight (read-only SHA-256 of a user-chosen local package) | IN PROGRESS | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/Orchestration/Gaming/GameInstallerInspectionService.cs; tests GameInstallerInspectionTests.cs | Windows build, FlaUI, long-file and Gaming-interruption tests |
| 1259-1262, 1370 | GOS-07 install transaction framework: setup EXE, MSI/MSIX, 7z/RAR/ISO adapters, publisher-signature verification, archive sandbox, rollback, official-store ownership | IN PROGRESS | **MISSING-CODE** | Plan line 1370 "Not included"; only ZIP portable deploy exists (Downloads/PortableGameInstallService.cs). No installer adapter or signature verifier found | Every listed item, each with negative tests |
| 1266-1269 | GOS-08 display topology, reversible display mode, HDR readiness | IN PROGRESS | **NEEDS-REAL-EVIDENCE** (the plan's "reversible mode missing" at 1301 is stale) | src/PaRuX.Server/Orchestration/Gaming/GamingDisplayTopologyService.cs, GamingDisplayModeService.cs, DisplayChangeJournal.cs, GamingHdrDisplayProbe.cs; tests GamingDisplayTopologyTests.cs, GamingDisplayModeServiceTests.cs, GamingHdrModeChangeSafetyTests.cs, StreamingModeServiceTests.cs | Physical multi-monitor, HDR and VRR; restore after crash or disconnect |
| 1271-1277 | GOS-09 speech child admission and resource lifecycle (warm, one-shot, continuous paths) | IN PROGRESS | **NEEDS-REAL-EVIDENCE** (admission code DONE-CODE) | src/PaRuX.Server/SpeechProcessAdmission.cs; tests SpeechProcessAdmissionTests.cs, SpeechWarmupCoordinatorTests.cs, SpeechGamingHardOffTests.cs, VoiceGamingTransitionTests.cs | Real microphone release, VRAM measurement, GPU and process checks during gaming |
| 1277 | GOS-09 Windows integration fixture with an owned child process and separate resource measurement | Required | **MISSING-CODE** | Not located by name in tests/ | Fixture plus a physical resource measurement |
| 1279-1289 | GOS-09 voice stop on Gaming entry, serialized Gaming transitions, WorkloadOrchestrator version guard, speech child ownership | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/Orchestration/WorkloadOrchestrator.cs; tests WorkloadOrchestratorTests.cs, GamingTransitionConcurrencyTests.cs, GamingTransitionIntegrationTests.cs, VoiceGamingTransitionTests.cs | Independent review, Windows build, FlaUI, real child-exit measurement |
| 1291 | GOS-06 manual library multi-process write safety (file-share lease) | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | ManualGameLibrary.cs; ManualGameLibraryTests.cs | Multi-instance Windows run |
| 1295-1297 | GOS-05/06 read-only providers (Steam appmanifest/libraryfolders, Epic .item, XInput probe) and FlaUI discovery buttons | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | SteamGameDiscoveryTests.cs, EpicGameDiscoveryTests.cs, ManualGameLibraryUiTests.cs | Real store installs, DPI, controller |
| 1295 | GOS-06 official-store launch ownership, install/discovery reconciliation, storefront game-exit detection | Missing | **MISSING-CODE** | Plan line 1295 and 1299 list these as remaining. Owned-PID observation exists only for direct launches (ManualGameSessionService.cs). Not located for storefront launches | Storefront ownership and reconciliation; each with tests |
| 1299 | GOS-06/09 manual exe launch with owned-PID exit observation, Return to AI | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | ManualGameSessionService.cs; ManualGameLaunchTests.cs, OwnedGameProcessTests.cs, OwnedGameChildExitGuardTests.cs | Real game focus, performance and Windows run |
| 1301 | GOS-08 monitor topology and on-demand XInput diagnostics | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | GamingDisplayTopologyService.cs; GamingDisplayTopologyTests.cs, NativeXInputProbeTests.cs | Multi-monitor, controller and Windows build |
| 1303 | GOS-06 profile store cold-start and migration lease | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | GamingProfileStore.cs; GamingProfilePersistenceTests.cs | Concurrent-Core and antivirus run |
| 1305 | GOS-04/06 Console Home status and Return to AI in the Games workspace | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** (Console focus parts SUPERSEDED) | ManualGameSessionService.cs; GamingEndpoints.cs exit route; GamingReopenRecoveryTests.cs | FlaUI reachability; controller-first behavior is superseded |
| 1307 | GOS-06 custom Steam installs (registry and standard folder locator) | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | SteamInstallLocator.cs; SteamInstallLocatorTests.cs | Registry and moved-library run on a Windows PC |
| 1309 | GOS-05 fail-closed controller input overlap policy | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** (policy DONE-CODE) | Providers/GamingInputSafetyPolicy.cs; GamingInputSafetyPolicyTests.cs | Build and hardware |
| 1309, 1328, 1330 | GOS-05 deduplicated input: no double input with an externally launched mapper; physical binding of RawGameController to HidHide identity | Open | **MISSING-CODE** (dedup); the physical binding proof is NEEDS-REAL-EVIDENCE | Plan states both are open. Only the single-pad admission policy exists | Deduplication admission for external mappers and a verified device-identity binding |
| 1311 | GOS-09 persisted Gaming hard-off after Core restart | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | WorkloadOrchestrator.GetStatus; GamingReopenRecoveryTests.cs | Restart, VRAM and microphone physical run |
| 1313-1316 | GOS-10 QA, performance, security and release: physical hardware matrix | NOT STARTED | **NEEDS-REAL-EVIDENCE** | Hardware matrix requirement | Physical hardware matrix |
| 1313-1316 | GOS-10 direct-game versus PaRuX FPS, frame-time, CPU and RAM benchmark protocol and harness | NOT STARTED | **MISSING-CODE** | GamingTransitionBenchmarkTests.cs and GamingVramMeasurementTests.cs measure transitions and VRAM only; no FPS or frame-time harness located | Benchmark protocol and harness |
| 1319 | Nyrna replacement: win32native suspend and resume of the PaRuX-started game | Covered natively | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/Orchestration/Gaming/Providers/SuspendProviders.cs; GameSuspendControllerPoliciesTests.cs, GameSuspendDebouncePolicyTests.cs | Real game acceptance (plan says NOT RUN) |
| 1320 | XOutput replacement: ViGEmBus client, HidHide, GenericPadMapper, raw source, forwarding lifecycle, mapping UI | BLOCKED (driver) | **NEEDS-REAL-EVIDENCE** (the plan's "forwarding loop missing" at 1320 is stale) | Providers/VirtualPad/ViGEmBusClient.cs, HidHideManager.cs, VirtualPadForwardingService.cs, VirtualPadForwardingSession.cs, RawPadMappingStore.cs, GenericRawPadMapping.cs; src/PaRuX.App/Services/WindowsRawGamepadSource.cs; tests VirtualPadForwardingSessionTests.cs, VirtualPadTests.cs, VirtualPadActivationTests.cs, GenericRawPadMappingTests.cs, RawPadMappingStoreTests.cs | ViGEmBus or HidHide install, a physical non-XInput pad, end-to-end forwarding test. ViGEmBus is archived upstream |
| 1321 | Playnite integration (optional, owner-managed) | Covered | **NEEDS-REAL-EVIDENCE** (KEEP in removal map) | src/PaRuX.Server/Orchestration/Gaming/Playnite/* (per removal map C2); PlayniteComponentTests.cs, PlayniteLibraryReaderTests.cs, PlayniteSessionServiceTests.cs | Real Playnite install run |
| 1322 | Hydra parity: playtime, favourites, custom entries (native library) | Covered natively | **SUPERSEDED** for the UI (removal map steps 4 and 8). Backend stays (GameTitleCatalog.cs, GameTitleStore.cs) | Plan line 70; docs/GAMING_REMOVAL_MAP_2026-11-22.md | None for the UI |
| 1324-1334 | GOS-05 HidHide journal, fail-closed recovery, startup recovery, persisted-Gaming deferral, recovery API | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | Providers/VirtualPad/HidHideManager.cs; VirtualPadUnhiddenForwardingTests.cs | Real HidHideCLI, driver, interruption during multi-step recovery, reboot |
| 1336 | GOS-13 partial-file security: reject linked `.parux-part` and unsolicited 206 | SOURCE + tests added | **NEEDS-REAL-EVIDENCE** | Downloads/GameDownloadManager.cs; GameDownloadManagerTests.cs | Symlink or reparse race and locked-volume run on Windows |
| 1338-1342 | GOS-11 title catalog and overlay: one title with many installations, favourites, tags, playtime | Source + xUnit | **NEEDS-REAL-EVIDENCE** (UI SUPERSEDED) | GameTitleCatalog.cs, GameTitleStore.cs, GameTitleEndpoints.cs; GameTitleCatalogTests.cs, GameTitleLibraryFeatureTests.cs, GameTitleLaunchPolicyTests.cs | Windows run; legacy `manual-games.json` migration check |
| 1338-1342 | GOS-11 cached official covers and artwork; Xbox, Ubisoft, EA and Battle.net discovery | Open | **SUPERSEDED** | GameMetadataService removed (removal map step 8); native library UI removed; Playnite is the optional library source (plan line 70) | None |
| 1344-1348 | GOS-11 local collections, multi-Core overlay lease, local save backups | SOURCE + tests | **NEEDS-REAL-EVIDENCE** | GameSaveBackupService.cs, GameSaveBackupEndpoints.cs; GameSaveBackupServiceTests.cs, GameSaveBackupSyncTests.cs, GameSaveRestoreTests.cs | Windows, physical filesystem and interruption tests |
| 1350-1353 | GOS-12 custom game entries and folder inspector (candidates, no link follow, no execution) | UI DONE (FlaUI verified per plan) | **NEEDS-REAL-EVIDENCE** (DONE-CODE) | GameFolderInspector.cs; GameFolderInspectorTests.cs, GameLaunchProfileTests.cs | Settings-level persistent toggle, if still wanted |
| 1350-1353 | GOS-12 open items: process priority, per-entry controller or graphics profile, save paths, script launchers with explicit cmd.exe consent, antivirus hand-off | Open | **MISSING-CODE** (as located) | Plan line 1352. Not located by name | Each item, with negative path tests |
| 1355-1359, 1374-1382 | GOS-13 HTTP download queue (resume, ETag, SHA-256, priority, limit, pause, cancel) and in-process single-file BitTorrent (MonoTorrent 3.0.2) | HTTP DONE; BT WIP | **NEEDS-REAL-EVIDENCE** | Downloads/GameDownloadManager.cs, EmbeddedTorrentTransport.cs; GameDownloadManagerTests.cs, GameDownloadTorrentTests.cs, EmbeddedTorrentTransportTests.cs, GamingDownloadPauseTests.cs | Windows NuGet restore and build; real MonoTorrent peer fixture; interruption; bandwidth |
| 1362-1372 | GOS-13 DPAPI torrent recovery sidecar, paused resume, owner-authorized portable ZIP auto-install | SOURCE on main | **NEEDS-REAL-EVIDENCE** | Downloads/NativeTorrentRecoveryStore.cs, PortableGameInstallService.cs; NativeTorrentRecoveryStoreTests.cs, PortableGameInstallServiceTests.cs, EmbeddedMultifileTorrentTests.cs | Windows build; real peer; DPAPI; hard-off during extract |
| 1376, 1426 | GOS-13 torrent v2 or hybrid; raw multi-file folder publish; stable restart resume; peer and seeder counts; per-file selection | MISSING (plan) | **MISSING-CODE** | Plan lines 1376 and 1426. Only multi-file packaging into ZIP exists (EmbeddedMultifileTorrentTests.cs) | Each listed capability, with tests |
| 1384-1394 | GOS-13 resume identity fingerprint, publication ordering vs pause, integrity hard-off, consent FlaUI, queue settings, desktop downloads panel | SOURCE implemented | **NEEDS-REAL-EVIDENCE** | GameDownloadManager.cs; GameDownloadManagerTests.cs, GamingDownloadsAndDevicesUiTests.cs, RealDownloadsUiTests.cs | Windows build, FlaUI, long transfer, restart |
| 1396-1398 | GOS-14 bounded game-folder scan and global emulator discovery budget, Gaming refusal | SOURCE + synthetic tests | **NEEDS-REAL-EVIDENCE** | GameFolderInspector.cs, Emulators/EmulatorRegistry.cs; EmulatorDiscoverySinglePassTests.cs | Large ROM-folder stress test; installed emulators |
| 1400-1417 | GOS-13A: opt-in ZIP drop-in mod delivery with receipts, temporary text-config mods with recovery host, process attestation of the selected game exe, missing-mod recovery | PARTIAL | **NEEDS-REAL-EVIDENCE** | GameModDropInService.cs, TemporaryGameModService.cs, TemporaryGameModRecoveryHostedService.cs, GameModProcessGuard.cs; GameModDropInServiceTests.cs, TemporaryGameModServiceTests.cs, GameModProcessGuardTests.cs, GameModDropInErrorMappingTests.cs | Windows run; real loader behavior; filesystem race tests |
| 1410-1424 | GOS-13A: game-independent PNG asset mod with export-only ZIP, Minecraft skin UV restyler, local AI skin studio | SOURCE WIP | **NEEDS-REAL-EVIDENCE** | GameAssetModService.cs, MinecraftSkinUvRestyler.cs, GameSkinStudioService.cs; GameAssetModServiceTests.cs, MinecraftSkinUvRestylerTests.cs, GameSkinStudioServiceTests.cs | Windows build, GPU inference, FlaUI |
| 1410, 1426 | GOS-13A: per-title mod-loader adapter discovery and version matching; confirmed live asset reload; DDS, TGA and 3D model support; transactional install into known mod folders with rollback | MISSING (plan) | **MISSING-CODE** | Plan lines 1410 and 1426 ("MISSING"). No per-title loader adapter located | Each listed capability, with negative and rollback tests |
| 1427-1431 | GOS-14 emulator registry (Eden, Dolphin, Cemu, PCSX2, RPCS3, DuckStation, PPSSPP, RetroArch, MAME), discovery, command builder, game import | Backend DONE-CODE, templates unverified | **NEEDS-REAL-EVIDENCE** | Emulators/EmulatorRegistry.cs, EmulatorRegistry.Playnite.cs; EmulatorManagerTests.cs, EmulatorRegistryAdditionsTests.cs, EmulatorEden2Tests.cs, EmulatorDefinitionExhaustiveTests.cs, EmulatorPostLaunchPolicyTests.cs | Real installed emulator versions; Eden CLI check; FlaUI for emulator controls |
| 1427-1431 | GOS-14 open items: per-emulator controller and graphics profiles, save handling, alternate emulator per game | Open | **MISSING-CODE** | Plan line 1427 "Open". Not located | Each item, with tests |

## B. Computer Use and UAI-07 source items, lines 1436-1520

| plan line | item | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 1436-1438 | UAI-07 OS-attested read-only cross-window UIA observation, multi-window ledger | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | src/PaRuX.App/Services/WindowsUiTreeObservationService.cs, ComputerUseGuiProofLedger.cs; tests WindowsUiTreeObservationServiceTests.cs, ComputerUseGuiProofLedgerTests.cs | Physical multi-window run |
| 1444-1448 | UAI-07 exact multi-control postconditions (up to 8 controls, fresh reread of each) | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | ComputerUseGuiProofLedger.cs, ComputerUseGuiFinalProofTests.cs | Live run |
| 1450-1455 | UAI-07 live allowlist revocation and true modal dialog | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | ComputerUseTaskAppLease.cs; ComputerUseTaskAppLeaseTests.cs; tools/test-agent-native-modal-e2e.ps1 | Windows run of the modal E2E |
| 1456-1461 | UAI-07 process-instance-scoped focus and owned dialogs | SOURCE IMPLEMENTED | **NEEDS-REAL-EVIDENCE** | ComputerUseTaskAppLease.cs, ComputerUseWindowFocusPolicy.cs, ComputerUseWindowSelectionPolicy.cs; ComputerUseWindowFocusPolicyTests.cs, ComputerUseWindowSelectionPolicyTests.cs | Windows run; PID-reuse and signer attestation (see MISSING row below) |
| 1462-1465 | UAI-07 opt-in live PaRuX agent acceptance lane | SOURCE, NOT RUN | **NEEDS-REAL-EVIDENCE** | tools/test-agent-live-computer-use.ps1 | Human-approved live run with a working local model and an installed WinApp CLI |
| 1466-1471 | UAI-07 deterministic GUI mismatch repair budget and native recovery | SOURCE, NOT RUN | **NEEDS-REAL-EVIDENCE** | ComputerUseGuiRepairBudget.cs; ComputerUseGuiRepairBudgetTests.cs, ComputerUseGuiRecoveryContractTests.cs; tools/test-agent-native-ui-e2e.ps1 (-RunRecoveryScenario) | Windows run |
| 1472-1475 | UAI-07 Core-side GUI receipt admission (ComputerUseResultVerifierGate) and Agents UI | SOURCE, NOT ACCEPTED | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/Orchestration/ComputerUseResultVerifierGate.cs; ComputerUseResultVerifierGateTests.cs, ComputerUseGuiReceiptPresenterTests.cs | Windows and LLM run |
| 1476-1479 | UAI-07 redacted GUI run receipt (counts only) | SOURCE, TESTS NOT RUN | **NEEDS-REAL-EVIDENCE** | ComputerUseGuiRunTrace.cs; ComputerUseGuiRunTraceTests.cs | Run |
| 1480-1483 | UAI-07 final GUI readback recheck before done | SOURCE, NOT ACCEPTED | **NEEDS-REAL-EVIDENCE** | ComputerUseGuiFinalProof.cs; ComputerUseGuiFinalProofTests.cs | Run |
| 1484-1487 | UAI-07 focus ownership and executable scope | SOURCE, NOT ACCEPTED | **NEEDS-REAL-EVIDENCE** | ComputerUseWindowSelectionPolicy.cs, ComputerUseTaskAppLease.cs | Run |
| 1488-1492 | UAI-07 running-app discovery ("Find open apps") | SOURCE, TESTS NOT RUN | **NEEDS-REAL-EVIDENCE** | ComputerUseRunningAppDiscovery.cs; ComputerUseRunningAppDiscoveryTests.cs | Run |
| 1493-1507 | UAI-07 open_app launch policy and completion gate hardening | SOURCE, TESTS NOT RUN | **NEEDS-REAL-EVIDENCE** | ComputerUseAppLaunchPolicy.cs, ComputerUseCompletionGate.cs; ComputerUseAppLaunchPolicyTests.cs, ComputerUseCompletionGateTests.cs, ComputerUseGuiTestEvidenceGateTests.cs | Run |
| 1508-1520 | Computer Use app-testing slice: typed read-only ui_assert with fresh same-HWND comparison | SOURCE, NOT ACCEPTED | **NEEDS-REAL-EVIDENCE** | ComputerUseGuiTestEvidenceGateTests.cs, ComputerUseActionParserTests.cs; tools/test-agent-native-ui-e2e.ps1 | Real Notepad or WinUI disposable app run with FlaUI |
| 1436-1508 | UAI-07 signed or OS-attested native action receipt (task-bound, independently verifiable); PID reuse and start-time attestation; signer checks; helper IPC | Open (plan lines 96, 112, 116, 138, 142, 1438) | **MISSING-CODE** | Not located: no signed or action receipt type in src or tests (grep for signed receipt or ActionReceipt returns nothing) | Signed per-action receipt and process-attestation design, with tests |

## C. Universal Agent track (UAI-00 to UAI-20), lines 1529-1607

| plan line | item | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 1544 | UAI-00 audit of main against BIC and Agent V2 | PARTIAL | **NEEDS-REAL-EVIDENCE** (audit, no code gate) | docs/AGENT_PLATFORM_V2.md, docs/UNIVERSAL_AGENT_APP_CONNECTORS_ARCHITECTURE.md | Owner acceptance of the audit |
| 1545 | UAI-01 durable task envelope and state machine: plan, step DAG, receipts, ask-user, recovery, STOP | PARTIAL | **NEEDS-REAL-EVIDENCE** | AgentOrchestratorTests.cs, AgentOrchestratorDelegationSlotTests.cs, ComputerUseWorkerService.cs | Real local task that persists across an app restart; a unified envelope was not verified by name |
| 1546 | UAI-02 Simple and Advanced task UX, approval cards, EN/IT, keyboard | PARTIAL | **NEEDS-REAL-EVIDENCE** | tests/PaRuX.UITests/Tests/ChatSimpleAdvancedCoverageTests.cs | FlaUI zero-click golden path; 400–800px layouts; EN/IT |
| 1547 | UAI-03 common capability and permission broker: consent proofs, bound action receipts, child capability subset | PARTIAL | **NEEDS-REAL-EVIDENCE** for deny-by-default policy; **MISSING-CODE** for bound receipts (see section B) | ComputerUseAuthorizationPolicy.cs, ComputerUseApprovalState.cs, RemoteComputerUseApprovalService.cs; ComputerUsePolicyBypassTests.cs, ComputerUseAuthorizationPolicyTests.cs, RemoteComputerUseApprovalServiceTests.cs | Bound receipts; child capability subset; cross-task reuse tests |
| 1548 | UAI-04 first offline vertical slice: local Word or Excel, research, source-preserving artifact, verification, explicit save | PARTIAL | **NEEDS-REAL-EVIDENCE** | Office writer (DocumentWriteTools / OfficeDocumentWriter per plan); tests/PaRuX.UITests/Tests/WorkbookEditRealChatAcceptanceTests.cs | Real disposable Windows and Excel fixture; source unchanged; STOP and restart |
| 1549 | UAI-05 coding agent parity: isolated worktree, multi-agent roles, build and test receipt, explicit apply | PARTIAL | **NEEDS-REAL-EVIDENCE** | src/PaRuX.App/Services/CodingAgentService.cs, CodingTaskMemoryClient.cs; tests CodingTaskMemoryTests.cs, CodingAgentPromptBudgetPolicy tests | Real WinUI dogfood task on an external target. The 2026-09-21 run failed (plan lines 1842-1846); later fixes are source and tests only |
| 1550 | UAI-06 internet research and safe browser: SSRF and DNS validation, DOM-first navigation, Chromium fixture | PARTIAL | **NEEDS-REAL-EVIDENCE** (policy DONE-CODE) | src/PaRuX.App/Services/BrowserDevToolsService.cs and Browser*Policy.cs; tests BrowserRequestAdmissionPolicyTests.cs, BrowserResolvedAddressPolicyTests.cs, BrowserLiteralAddressPolicyTests.cs, BrowserUiMutationPolicyTests.cs; tools/test-browser-cdp-e2e.mjs | Real Chromium fixture run; prompt-injection and credential-leak negative tests |
| 1550 | UAI-06 OS or process-level egress confinement of the browser | PARTIAL | **MISSING-CODE** | Only job-object containment (src/PaRuX.App/Services/ChildProcessJob.cs) and an application-level BrowserOfflineEgressSink. No WFP or firewall-level confinement located (grep: none) | OS-level egress confinement and its tests |
| 1551 | UAI-07 Computer Use and app QA on Windows | PARTIAL | See section B | See section B | See section B |
| 1552 | UAI-08 app connector SDK and account center: typed manifests, Core-owned network access, OAuth PKCE, tokens, provider errors | MISSING | **MISSING-CODE** | No Graph, Gmail, OAuth or PKCE connector code located (grep returned no connector abstraction) | Entire milestone, with hermetic mock-transport tests |
| 1553 | UAI-09 Microsoft 365 delegated read (Outlook, Teams, OneDrive, SharePoint, Excel via Graph) | MISSING | **MISSING-CODE** | No Microsoft Graph client located | Entire milestone |
| 1554 | UAI-10 Google read (Gmail, Calendar, Drive, Sheets) | MISSING | **MISSING-CODE** | No Google connector located | Entire milestone |
| 1555 | UAI-11 app drafts and explicit external writes with idempotency and readback | MISSING | **MISSING-CODE** | No provider write path located | Entire milestone |
| 1556 | UAI-12 cross-app work | MISSING | **MISSING-CODE** | Depends on UAI-08 to UAI-11 | Entire milestone |
| 1557 | UAI-13 model quality, auto-routing and multi-engine benchmarks | PARTIAL | **NEEDS-REAL-EVIDENCE** | ModelBenchmarkServiceTests.cs, ModelBenchmarkStoreTests.cs, ModelCapabilityScorerTests.cs | Non-NVIDIA and equal-model multi-engine runs |
| 1558 | UAI-14 training depth: dataset import, split, PII review, no-code SFT, DPO and GRPO eligibility | PARTIAL | **NEEDS-REAL-EVIDENCE** (SFT, DPO and GRPO paths present) | TrainingLabClient.cs, LifecycleLabView.TrainingWizard.cs, EvalTrainingDatasetExporter.cs; Training tests present | Real training runs, GGUF export and reload |
| 1558 | UAI-14 dataset PII review and train, validation and test split | PARTIAL | **MISSING-CODE** | Grep for PII review and dataset split returned no matches in src or tests | PII review and held-out split, with tests |
| 1559 | UAI-15 media, voice and vision depth: multi-reference, inpaint, ComfyUI dependency import, interruptible audio | PARTIAL | **NEEDS-REAL-EVIDENCE** | CreateInpaintAndLoraStackTests.cs, CharacterStudioCore.cs, AvatarEngineService.cs, CutoutService.cs | Real GPU runs; interruptible audio |
| 1559-1561 | UAI-15 video families Wan 2.2 14B, HunyuanVideo, CogVideoX, and tiled VAE (plan 1642-1647) | Not proven | **MISSING-CODE** | Grep for Wan 2.2, tiled VAE and VaeTiling returned nothing. Hunyuan and CogVideo appear only in ModelCategoryClassifier.cs and ComfyWorkflowImporter.cs | Runtime and workflow support, with tests |
| 1560 | UAI-16 connector sync, delta and history cursors, automations | PARTIAL | **MISSING-CODE** | Depends on connectors (UAI-08 to UAI-10). No sync code located | Entire milestone |
| 1561 | UAI-17 packaging and resilience: signed installers, clean-PC first run, rollback, full disk, lost network, revoked OAuth | PARTIAL | **NEEDS-REAL-EVIDENCE** | Signed MSI path present (BIC-07 section; scripts/ build and verifier) | Clean Windows PC or VM; full-disk, network-loss and revocation tests |
| 1562 | UAI-18 independent competitive evaluation: 30–50 diverse tasks on equal hardware | PARTIAL | **NEEDS-REAL-EVIDENCE** | benchmarks/coding-agent/parux-eval-v1.json (30 tasks); benchmarks/coding-agent/corpus-v2 (36 tasks); docs/COMPETITOR_BENCHMARK_2026-11-28.md | Equal-hardware runs with statistical reporting |
| 1563 | UAI-19 extensible app ecosystem: Notion, Slack, GitHub, Jira, Linear and others; SDK and signed catalogue | MISSING | **MISSING-CODE** | Not located | Entire milestone |
| 1564 | UAI-20 local, web and mobile continuity: browser access, Android companion, shared task state | PARTIAL | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/RemoteComputerUseApprovalService.cs; tests RemoteComputerUseApprovalServiceTests.cs, BrowserOwnerAndLanHardeningTests.cs; Android PairingScreen.kt | Revocation and reconnect across restart on real devices |
| 1573-1586 | Integration coverage families (Outlook, Teams, OneDrive, Excel, Gmail, Drive) | Routes listed | **MISSING-CODE** (grouped under UAI-08 to UAI-12) | See rows above | See rows above |
| 1587-1607 | Action policy hard gates and cross-product acceptance (golden paths, prompt-injection and mock-success rules) | Requirements | **NEEDS-REAL-EVIDENCE** (partial policy tests; live provider tests cannot run) | Policy tests listed in section B and C | Provider-backed acceptance once connectors exist |

## D. Hardware, UI and release status, lines 1609-1782

| plan line | item | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 1609-1612 | GPU and Core reconciliation in Settings (adapter eligibility, UMA handling) | PARTIAL | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/Orchestration/GpuInventoryService.cs (referenced; 106 files reference GpuInventory); tests GpuInventoryServiceTests.cs, GpuInventoryFixtures.cs | WinUI build; AMD and Intel machines |
| 1613-1618 | CPU-only and RAM-only model-fit candidates, half-RAM budget | PARTIAL | **NEEDS-REAL-EVIDENCE** | ModelHardwareFitEstimatorTests.cs, ModelFitVerdictTests.cs | CPU-only physical PC; live memory pressure |
| 1619-1630 | UI and UX progressive disclosure across Model Hub, Chat, Routing, Tools, Gallery, Settings | PARTIAL | **NEEDS-REAL-EVIDENCE** | ChatSimpleAdvancedCoverageTests.cs, ModelHubModesCoverageTests.cs, SettingsCategoriesCoverageTests.cs | Windows build, FlaUI, clean-install manual pass |
| 1635-1641 | Progressive disclosure follow-up (Model Routing evidence dialog, Settings search) | PARTIAL | **NEEDS-REAL-EVIDENCE** | ModelRoutingCapabilityModesCoverageTests.cs | Same as above |
| 1642-1647 | Release 2.0.0 "NOT proven" list: real microphone speech; non-NVIDIA tuning branches; Qwen-Image-Edit inpaint; character LoRA training; tiled VAE; Wan 2.2 14B; HunyuanVideo; CogVideoX | Not proven | Mixed: microphone, non-NVIDIA tuning and Qwen-Image-Edit are **NEEDS-REAL-EVIDENCE**; character LoRA training path not verified (CharacterStudioCore.cs present); tiled VAE, Wan 2.2 14B, HunyuanVideo, CogVideoX are **MISSING-CODE** (see section C) | VoiceConversationControllerTests.cs; CharacterStudio tests; Qwen registry entries | Real hardware runs; video families |
| 1648-1657 | Media discovery; LTX-Video license review; synchronized music-video orchestration | PARTIAL | Discovery: **NEEDS-REAL-EVIDENCE**. Music-video orchestration: **MISSING-CODE** (not located) | Media discovery tests present (MediaCheckpointDownloadTests.cs, ModelDiscoveryServiceTests.cs) | Live discovery run; orchestration |
| 1662-1686 | Android companion: pairing (QR), Media, Jobs, PC, Goals, Tools, Live Voice, revoke, reconnect | Emulator run partial | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Android/.../ui/pairing/PairingScreen.kt (QR and camera dependencies in build.gradle.kts); LocalVoiceEngine.kt; EndpointRouterTest.kt, PinnedCertificateTrustManagerTest.kt | Physical phone: QR camera, other tabs, live voice, revoke, reconnect |
| 1662-1686 | Browser access web app: Models, Runtime, Settings tabs; sign-out and session revocation; reverse proxy | Partial | **NEEDS-REAL-EVIDENCE** | tests/PaRuX.Server.Tests/BrowserOwnerAndLanHardeningTests.cs | Tab coverage and revocation run; real reverse proxy |
| 1662-1686 | Packaged-app lifecycle: signed MSI install, upgrade and uninstall on a clean VM or PC | Partial (clean VM not possible on host) | **NEEDS-REAL-EVIDENCE** | installer/ and scripts/build-msi.ps1 (per BIC-07) | Clean Windows VM or PC |
| 1662-1686 | Media on a clean install: talking character, Character Studio LoRA training, desktop voice conversation | Stated as not implemented in the plan | **NEEDS-REAL-EVIDENCE** (plan statement is stale: code exists) | src/PaRuX.Server/AvatarEngineService.cs, AvatarProviderService.cs; CharacterStudioCore.cs; VoiceConversationControllerTests.cs; AvatarEngineTests.cs | Real runs on a clean install |
| 1662-1686 | Background removal (BiRefNet-lite via CutoutService, managed venv) | Engine proven; UI not driven | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/CutoutService.cs, CutoutScript.cs, CutoutModel.cs; Cutout tests (14 files) | Drive the real App UI path |
| 1662-1686 | Qwen-Image and Qwen-Image-Edit family support | Downloadable; not run on RTX 5080 | **NEEDS-REAL-EVIDENCE** | Qwen registry entries and graph templates (per plan) | Real generation run |
| 1688-1690 | Managed-runtime auto-update (llama.cpp CUDA move, staged install) | Unit and fakes only | **NEEDS-REAL-EVIDENCE** | ManagedRuntimeUpdaterTests.cs, RuntimeUpdateRegressionGuardTests.cs, ComfyRuntimeUpdaterTests.cs | Real download, GPU and live launch |
| 1713-1718 | Text-to-media swap latency and launch-level performance | PARTIAL | **NEEDS-REAL-EVIDENCE** | Prewarm code present (17 files reference Prewarm) | Repeated measured runs |
| 1719-1735 | Competitive UX priorities 1 to 7 (clean install, honest discovery, interactive AUTO routing, inline media, polish, benchmarks) | Pending | **NEEDS-REAL-EVIDENCE** | Items 3 and 4 have tests (ModelDiscoveryPolicyTests.cs, ModelRoutingCapabilityModesCoverageTests.cs) | Real clean install; live media runs; benchmarks |
| 1736-1748 | Consolidation table: clean install and runtime acquisition, first-run onboarding, local routing, gallery, image and video recovery | PARTIAL | **NEEDS-REAL-EVIDENCE** | Installer and runtime code present | Clean PC run |
| 1736-1754 | "Windows and Android build, full Server and FlaUI tests, release gates" BLOCKED-EXTERNAL | BLOCKED-EXTERNAL | **SUPERSEDED** | Plan lines 1773-1778: release gate PASS (3,865 tests), full Windows solution build, Android build | None for this row |
| 1751 | Tracked-tree and history gitleaks scan | BLOCKED-EXTERNAL | **SUPERSEDED** | Plan line 1781: gitleaks v8.30.1 scan over 1,224 commits, 0 leaks | None |
| 1754-1782 | Publication gate NO-GO: trusted release signature, clean-PC MSI install, physical Android phone test, elevated network capture | NO-GO | **NEEDS-REAL-EVIDENCE** | scripts/verify-release-assets.ps1 (referenced in plan line 1701) | Those four external evidence items |

## E. Competitive gap and coding-agent evidence, lines 1784-2000

| plan line | item | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 1784-1794 | Same-machine competitor benchmark matrix before any "best in class" claim | Required | **NEEDS-REAL-EVIDENCE** | docs/COMPETITOR_BENCHMARK_2026-11-28.md, docs/validation/COMPETITOR_BENCH_2026-11-25.md | Long-context, concurrency, coding-quality and UX matrices (plan 1869-1896 states these are unrun) |
| 1795-1837 | 2026-09-21 real run: coding agent on an external .NET target FAILS | Failed | **NEEDS-REAL-EVIDENCE** | Fixes in plan lines 1905-1930 (ContextIsPerRequest, RuntimePerRequestContextTests.cs, HotPoolDefaultModelTests.cs, LoadDoesNotReassignRoleTests.cs). Those fixes are verified in source and in live tests | A new external-target run with a real diff and green build and test. Plan says the row stays MISSING until then |
| 1830 | Chat header truncation at reduced width | Defect found | **NEEDS-REAL-EVIDENCE** | ResponsiveLayoutCoverageTests.cs | Real WinUI layout run |
| 1869-1896 | Competitor matrix: Throughput tie; PaRuX correctness win; long-context and coding-quality matrices unrun | Partial | **NEEDS-REAL-EVIDENCE** | docs/COMPETITOR_MEASURED_2026-11-21.md (related) | Unrun matrices |
| 1973-2000 | Virtual Context durable task memory for the coding agent (CodingTaskMemoryClient, prompt budget) | Implemented | **NEEDS-REAL-EVIDENCE** (code and tests DONE-CODE) | src/PaRuX.App/Services/CodingTaskMemoryClient.cs, CodingAgentPromptBudgetPolicy.cs; tests/PaRuX.Server.Tests/CodingTaskMemoryTests.cs | Live external-target run; the patch-tool rejection blocker from line 1974 is not verified as fixed |

## F. Historical and BIC evidence, lines 2001-2460

| plan line | item | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 2001-2215 | 2026-09-08 to 2026-09-15 entries: v1.7.0 release, 2026-09-15 validation, fair backend race, training lab measurements, clean-install UI pass, coding agent step failure | Historical | **SUPERSEDED** | Superseded by the 2026-10 to 2026-11 release gates and entries above | None |
| 2217-2228 | Language policy: English default, optional Italian | PARTIAL | **NEEDS-REAL-EVIDENCE** | Commit fedd0633 "English-first/Italian gaps closed, XAML coverage guard" | Screen-reader and IT locale run |
| 2229-2247 | 2026-09-10 competitive-gap backlog and 2026-09-22 zero-jargon product direction | Active | **SUPERSEDED** (by the BIC table and the UAI track at 1529 onward) | Plan lines 1529-1564 | None |
| 2248-2264 | Orchestrator model suggestions by role | Process guidance | **SUPERSEDED** (process guidance) | Plan line 2254-2261 | None |
| 2265-2292 | Chat-first agentic product contract | PARTIAL | **NEEDS-REAL-EVIDENCE** | Covered by UAI-01 to UAI-07 rows | See UAI rows |
| 2293-2311 | BIC-03 representative independent evaluation; valid winner rules | PARTIAL | **NEEDS-REAL-EVIDENCE** | benchmarks/coding-agent/parux-eval-v1.json, corpus-v2; pairwise verdict tests | Full-run results against competitors |
| 2293-2311 | BIC-04 unified GPU and backend inventory and shared-memory budgets | PARTIAL | **NEEDS-REAL-EVIDENCE** | GpuInventoryServiceTests.cs; HeavyGpuVramThresholdMib constant in LocalAiProcessManager.cs; GpuHeavyVramThresholdTests.cs | AMD and Intel evidence. Plan finding at 2458 (GpuDetected derived from a 12,000 MiB threshold) not verified as fixed |
| 2293-2311 | BIC-05 Ollama request and response compatibility | PARTIAL | **DONE-CODE** | src/PaRuX.Server/OllamaCompatibilityEndpoints.cs, OllamaStreamTranslator.cs; tests OllamaCompatibilityIntegrationTests.cs, OllamaCompatibilitySemanticTests.cs, OllamaShowCapabilityTests.cs | Optional real Ollama client run |
| 2293-2311 | BIC-06 WinUI workspace reachability at narrow, compact and wide layouts | PARTIAL | **NEEDS-REAL-EVIDENCE** | NavigationLayoutReachabilityTests.cs, ResponsiveLayoutCoverageTests.cs | Real WinUI layouts |
| 2293-2311 | BIC-07 release artifacts and signed update delivery | PARTIAL | **NEEDS-REAL-EVIDENCE** | Signed MSI and update envelope verified (plan line 1701); scripts/verify-release-assets.ps1 | Clean PC MSI install |
| 2293-2311 | BIC-08 ONNX capabilities, cancellation, warm recovery; AMD XDNA NPU provider | PARTIAL / residual | **NEEDS-REAL-EVIDENCE** | OnnxLoadRetryPolicyTests.cs, WindowsMlRealOnnxEvidenceTests.cs | AMD XDNA NPU hardware |
| 2293-2311 | BIC-09 efficient coding orchestration; AppContainer sandbox | PARTIAL | **NEEDS-REAL-EVIDENCE** | src/PaRuX.App/Services/WindowsCodingSandbox.cs, src/PaRuX.Server/ChatCode/AppContainerChatCodeLauncher.cs; tests WindowsCodingSandboxIntegrationTests.cs, WindowsCodingSandboxAclTests.cs, WindowsCodingSandboxJobLimitsTests.cs, ChatCodeSandboxTests.cs | Windows AppContainer integration run |
| 2293-2311 | BIC-10 incremental semantic indexing, 50k multi-language benchmark | PARTIAL | **NEEDS-REAL-EVIDENCE** | SemanticIndexV2BoundedIncrementalTests.cs, SemanticIndexV2IncrementalParityTests.cs, SemanticIndexV2MultiLanguage50kBenchmark.cs, SemanticIndexV2RealCorpusAcceptanceTests.cs | Benchmark run |
| 2293-2311 | BIC-11 tokenizer-bound cache identity and final prompt budget | PARTIAL | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/Knowledge/UnigramTokenizer.cs; HotPoolDefaultModelTests.cs | Tokenizer-identity run on real models |
| 2293-2311 | BIC-13 media, training and voice depth; speech cancellation; isolated CPython toolchain; AMD path | PARTIAL | **NEEDS-REAL-EVIDENCE** | SpeechProcessAdmission.cs; SpeechWarmupCoordinatorTests.cs; ContinuousSpeechCancellationIntegrationTests.cs | Real microphone; AMD hardware |
| 2293-2311 | BIC-15 SQLite pool isolation, exclusive IPv4 and IPv6 listener binding, elevated loopback packet cap | PARTIAL | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/ManagedListenerOwnership.cs (AfInet6 and Tcp6RowOwnerPid, plan line 1770); ManagedListenerOwnership referenced in 17 files | Elevated packet-cap run; dual-stack machine |
| 2293-2311, 2335-2349 | BIC-16 autonomous model discovery, validation, promotion, rollback, Simple mode | PARTIAL | **NEEDS-REAL-EVIDENCE** | src/PaRuX.Server/CandidateEvaluationJobService (referenced in 13 files), ModelDiscoveryPolicy.cs, ModelDiscoveryCatalogStore.cs; tests ModelEvolutionPipelineE2ETests.cs, ModelDiscoveryPolicyTests.cs, ModelDiscoveryServiceTests.cs | Live Hugging Face and GPU evaluation; promotion and rollback run |
| 2313-2334 | Release classification table (Mandatory gate vs Residual) | Summary | **NEEDS-REAL-EVIDENCE** (grouped with the BIC rows above) | Plan lines 2317-2333 | Same as the BIC rows |
| 2350-2397 | Model Discovery and Evolution loop: acceptance criteria | Required | **NEEDS-REAL-EVIDENCE** | ModelDiscoveryServiceTests.cs, ModelEvolutionPipelineE2ETests.cs | Live evidence against the acceptance list |
| 2398-2411 | Progress items: "Why this model?" dialog; SPDX allow-list consent; pinned HF commit SHA; 30-case held-out General profile; durable intent store; targeted acquisition | PARTIAL | **DONE-CODE** for the dialog (ChatModelRouteExplanationTests.cs), SPDX consent (ModelLicenseConsentPolicyTests.cs) and pinned SHA (ModelDiscoveryIdentity.cs). **NEEDS-REAL-EVIDENCE** for the held-out 30-case win | ModelDiscoveryProviderSelectorTests.cs; ModelDiscoveryCatalogStore.cs | Held-out run on real models |
| 2412-2431 | BIC-01 and BIC-02 | DONE | Out of scope (DONE in plan) | | |
| 2432-2449 | BIC-03 pairwise verdicts; response-latency measurement; corpus v2 with 36 tasks | PARTIAL | **NEEDS-REAL-EVIDENCE** | benchmarks/coding-agent/corpus-v2; scripts for competitor runs | Equal-hardware evaluation run |
| 2450-2460 | BIC-04 one hardware inventory; VRAM free fact; UMA budget | PARTIAL | **NEEDS-REAL-EVIDENCE** | GpuInventoryServiceTests.cs; RuntimeManagerStatus VramFreeMib (per plan) | AMD, Intel and eGPU hardware |

## Grouped summary of duplicate mentions

- Gaming UI and Console items (GOS-02/03/04, GOS-06 UI, GOS-11 UI, Hydra UI, Playnite Console, "Console Home"): all SUPERSEDED by plan line 70 and the removal map, steps 3 to 8.
- Input safety and HidHide recovery items (1309, 1324-1334, 1328, 1330, 1320): repeated across GOS-05 entries. Single DONE-CODE families with physical-only evidence, plus the dedup gap.
- Torrent and download items (1355-1398, 1362-1426): one family with the same tests. The MISSING parts are torrent v2, multi-file folder publish and the others listed.
- UAI-07 Computer Use items (1436-1520): one family of policy and test source with native E2E scripts that have not run.
- UAI-08 to UAI-12 and the integration table (1552-1586): all MISSING-CODE, one connector family.
- BIC rows and release classification (2293-2334): repeated in the release table.

## Notes and limits

- Counts and the MISSING-CODE list below are for the rows above. Grouped rows count once.
- The plan's line 1287 ("does not complete owned game-process suspend or resume") conflicts with the Nyrna row at 1319 ("win32native suspend provider, default"). Both are recorded. The suspend code exists (SuspendProviders.cs), so the 1287 claim is treated as the older gap, and the row is NEEDS-REAL-EVIDENCE.
- The 2026-09-21 coding run and all Windows build or FlaUI items were not re-run. No status in this file is a pass claim.


---

## Part 3

# PARUX_EXECUTION_PLAN.md audit 3: lines 2461-3690

Read-only audit. No source, test or plan files were edited, and no dotnet test or build was run. Classification uses current working-tree source, test file presence (by name), and newer plan sections (lines 1-2460) that supersede older entries. Test "DONE-CODE" means the implementation and a named test file exist. It does not mean the test was executed in this audit.

Superseding sources used:
- Canonical BIC table, plan lines 2312-2333 (2026-10-06 mandatory gate/residual classification).
- BIC-16 S3-S8 notes, plan lines 2335-2348.
- Release v4.9.0 published and Authenticode-signed, plan line 11 (2026-11-29).
- Owner direction 2026-11-22 (native Gaming Home, Steam, RA, Discover, Wishlist, Console/TV presenter removed; Standard Portable discontinued 2026-11-25).

Status key: DONE-CODE / NEEDS-REAL-EVIDENCE / MISSING-CODE / SUPERSEDED.

| plan line | item | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 2461-2464 | BIC-04 accelerator profile, UMA single shared-pool cap, CPU-only fallback | PARTIAL | DONE-CODE | src/PaRuX.Server/ContextMemoryBudget.cs; src/PaRuX.Server/DxgiGpuMemorySampler.cs; tests ContextMemoryBudgetTests.cs, ContextMemoryBudgetCharacterizationTests.cs | none in code |
| 2466-2470 | BIC-04 dynamic RAM and NVIDIA free-VRAM admission (exact adapter match, final live gate) | PARTIAL | DONE-CODE | src/PaRuX.Server/NvidiaSmiProbe.cs (`FreeMemoryArguments`); ContextMemoryBudget.cs; tests FreeVramTuningTests.cs, ContextMemoryBudgetTests.cs | none in code |
| 2468-2470 | BIC-04 live free-VRAM for AMD/Intel discrete adapters | PARTIAL | NEEDS-REAL-EVIDENCE | DxgiGpuMemorySampler.cs (DXGI budget/usage per process, PDH system dedicated usage for vendor 0x1002/0x8086) | Real discrete AMD or Intel adapter; reference PC has only a 780M iGPU and RTX 5080. Per-process GPU attribution is still open (plan 2470). |
| 2466, 2954-2959 | BIC-04 / BIC-16 Model Hub refresh generation race | PARTIAL | DONE-CODE | Generation/cancellation guards in Model Hub view code (plan 2466, 2956); Category=Regression FlaUI 24/24 (plan 2957) | none in code |
| 2466, 2958 | Deterministic delayed-provider race injection for Model Hub refresh | PARTIAL | MISSING-CODE | No test for delayed-provider injection in tests/PaRuX.UITests or tests/PaRuX.Server.Tests located. Plan 2958 states none was added. | Add deterministic delayed-provider race test for the Model Hub refresh path. |
| 2472 | BIC-04 CPU-only robustness: nvidia-smi 1.5 s deadline, CPU-only direct args, benchmark-gpu -CpuOnly guard | PARTIAL | DONE-CODE | scripts/benchmark-gpu.ps1 (`-CpuOnly` refusal, lines 33-35, 55); plan 2472 test counts | Physical CPU-only host run (see NEEDS row) |
| 2470, 2464, 2466 | BIC-04 physical pressure/model-swap/Gaming integration, live hardware acceptance | PARTIAL | NEEDS-REAL-EVIDENCE | Code paths exist (plan 2470 limits) | Live memory-pressure, model swap, Gaming transition and physical AMD/NVIDIA/CPU-only runs. |
| 2476, 2480, 2482, 2484, 2490 | BIC-05 Ollama mapping, error matrix, typed NDJSON error frames, timeout diagnostics, show capabilities, field rejection | PARTIAL | DONE-CODE | tests/PaRuX.Server.Tests/CompatErrorMatrixTests.cs; OllamaCompatibilityIntegrationTests.cs; OllamaCompatibilitySemanticTests.cs; src/PaRuX.Server/OllamaCompatibilityEndpoints.cs; LocalApiServerService.cs (elapsed timing) | none in code |
| 2478, 2488, 2492 | BIC-05 real Ollama client acceptance on the integrated final binary (incl. vision, cancellation) | PARTIAL | NEEDS-REAL-EVIDENCE | Official SDK 0.6.3 runs on binaries a7ec0b6 (16/16) and 4f35240 (8/8), recorded in plan 2478, 2492 | Repeat official-client run on the integrated final source, including vision and cancellation. |
| 2478 | BIC-05 AUTO buffered request 90 s timeout root cause | PARTIAL | NEEDS-REAL-EVIDENCE | Typed elapsed-time logging exists (LocalApiServerService.cs, plan 2480) | Reproduce with the new logging; cause remains unproven (plan 2478). |
| 2478 | BIC-05 managed vision projector pairing for downloaded vision models | PARTIAL | DONE-CODE | src/PaRuX.Server/OllamaCompatibilityEndpoints.cs (`HasPairedVisionProjector`, ~lines 196-222) | none in code |
| 2496, 2498, 2504-2508 | BIC-06 workspace reachability (560x560, compact, wide, rail), SHBrowseForFolder fallback, history bound 50, restart | PARTIAL | DONE-CODE | tests/PaRuX.UITests/Tests/NavigationLayoutReachabilityTests.cs; src/PaRuX.App/Services/CodeHandoffService.cs (SHBrowseForFolder); SmokeTests (plan 2496) | none in code |
| 2498, 2508 | BIC-06 OS DPI 100/125/150 sweep, MSI-installed run, physical PC | PARTIAL | NEEDS-REAL-EVIDENCE | Canonical BIC-06 residual (plan 2312-2333) | Owner changes DPI scaling and runs the sweep; MSI-installed FlaUI run. |
| 2512, 2516, 2520 | BIC-07 commit-linked metadata, MSI/APK/SBOM verification, verify-release-assets | PARTIAL | DONE-CODE | scripts/verify-release-assets.ps1; tools/test-release-asset-verifier.ps1; tests/PaRuX.Server.Tests/ReleaseSigningAndSplitContractTests.cs | none in code |
| 2516 | BIC-07 distinguish HTTP 404 / inaccessible from verified "no update" | PARTIAL | DONE-CODE | src/PaRuX.App/Services/AppUpdateClient.cs lines 319-323 (`unknown-not-found-or-inaccessible`) | Dedicated test of that state not located in this audit. |
| 2512, 2514 | BIC-07 Authenticode signing (BLOCKED-EXTERNAL) and v1.8.0 provenance finding | PARTIAL | SUPERSEDED | Plan line 11: v4.9.0 released 2026-11-29 with Authenticode-signed MSI (Valid) and a signed update envelope | none for this row |
| 2512, 2518 | BIC-07 elevated MSI lifecycle (1.9.4 to 1.9.6 upgrade, downgrade refusal, uninstall/reinstall), real GitHub feed discovery | PARTIAL | NEEDS-REAL-EVIDENCE | tests/PaRuX.Server.Tests/SignedAppUpdateChannelTests.cs covers the envelope; no elevated install evidence | Elevated install, upgrade, downgrade refusal, uninstall/reinstall on an owner PC; live feed discovery. |
| 2524, 2526, 2528-2532 | BIC-08 ONNX cancellation, warm recovery, crash restart, thinking-control rejection, CPU/DirectML routing | PARTIAL | DONE-CODE | tests/PaRuX.Server.Tests/WindowsMlCancellationDrainTests.cs; WindowsMlEngineWorkerIntegrationTests.cs; WindowsMlRealOnnxEvidenceTests.cs; src/PaRuX.Server/LocalInferenceEngineCoordinator.cs | none in code |
| 2524, 2530, 2532 | BIC-08 measured warm TTFT, concurrency, CPU fallback, provider assignment, TensorRT-RTX run on real ONNX models | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2524 (CPU Qwen3-0.6B, DirectML Phi-3 measurements); plan 2532 (TensorRT-RTX `NotPresent`, no ONNX models installed) | Install ONNX models and run warm, concurrency and provider-assignment measurements on eligible hardware. |
| 2524 | BIC-08 pinned 780M adapter selection for DirectML | PARTIAL | MISSING-CODE | Pinned 780M fails closed (plan 2524); code needs a newer ONNX Runtime GenAI with device selection | Implement once the dependency supports device selection (upstream-blocked). |
| 2524, 2532 | BIC-08 NPU execution (AMD XDNA via Windows ML) | PARTIAL | NEEDS-REAL-EVIDENCE | Canonical table: BLOCKED-EXTERNAL (unsupported hardware profile) | Physical NPU hardware plus a provider that can run the workload. |
| 2546-2547 | BIC-09 four low security findings closed (benchmark disable-only, typed exit code, desktop execution lease, Completed-parent cascade) | PARTIAL | DONE-CODE | src/PaRuX.App/Services/CodingAgentService.cs (`CommandExitCode`); src/PaRuX.App/Services/AgentCodingWorkerService.cs (`_desktopExecutionLease`); TaskStore cascade in src/PaRuX.Server/Orchestration | none in code |
| 2545 | BIC-09 real Core-owned coding task UI confirm and apply (S4) | PARTIAL | NEEDS-REAL-EVIDENCE | real-s4.trx PASS 1m09s, plan 2545 (2026-10-05) | Repeat on the integrated final main (plan 2546 says not yet done). |
| 2549, 2565-2566 | BIC-09 bounded batch_read (2-6 read-only reads, parallel <= 4) | PARTIAL | DONE-CODE | src/PaRuX.Server/Orchestration/AgentMcpToolAuthority.cs line 39 (`batch_read`) | none in code |
| 2549, 2567-2569 | BIC-09 safe parent continuation while delegated children run | PARTIAL | DONE-CODE | src/PaRuX.Server/Orchestration/AgentParentContinuationPolicy.cs; AgentWorkerService.cs; CodingChildScheduler.cs; tests/PaRuX.Server.Tests/AgentParentContinuationPolicyTests.cs | Live delegated task measurement (see speed row) |
| 2549, 2571-2572 | BIC-09 per-step latency instrumentation and aggregation | PARTIAL | DONE-CODE | benchmarks/coding-agent/analyze-task-latency.py | none in code |
| 2549, 2571-2572 | BIC-09 in-product before/after speed on representative tasks (BIC-03 subset), no correctness loss | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2549: no speed claim; plan 2581 (BIC-09 acceptance) | Measured in-product comparison on the BIC-03 corpus. |
| 2567, 2960-2964 | BIC-09 review findings tied to file/line/hunk, relocation, stale and ambiguous states | PARTIAL | DONE-CODE | integrations/vscode/test/review-findings-lifecycle.test.js; review-findings.test.js; hunk-edge-cases.test.js; hunk-reconciliation.test.js (plan: npm 35/35) | none in code |
| 2551-2563, 2964, 2572 | BIC-09 native VS Code navigation, moved/deleted/overlapping/partial accept, restart and error recovery, real Git stage/revert effect | PARTIAL | NEEDS-REAL-EVIDENCE | Above tests are API-mock only (plan 2964) | Extension-host run in real VS Code, and a real Git index stage/revert check. |
| 2575, 2583 | BIC-10 incremental add/update/remove with transactional sync and full-rebuild parity | PARTIAL | DONE-CODE | src/PaRuX.Server/ContextGraph/SemanticIndexV2Service.cs; ContextGraphStore.cs; tests/PaRuX.Server.Tests/SemanticIndexV2BoundedIncrementalTests.cs | none in code |
| 2585 | BIC-10 ambiguous shared-name referrers loading every file | PARTIAL | DONE-CODE | ContextGraphStore.cs line 575 (ambiguous names skipped before and after the change) | Dedicated regression test not located in this audit. |
| 2575, 2581, 2583 | BIC-10 real-repository corpus, memory and retrieval precision at 1k/10k/50k | PARTIAL | NEEDS-REAL-EVIDENCE | Synthetic matrix .ai/artifacts/bic10-semantic-scale-20260926.jsonl (plan 2583) | Run on real repositories; measure memory and precision. |
| 2575, 2577, 2579 | BIC-10 AST/LSP-equivalent symbol extraction | PARTIAL | MISSING-CODE | Plan 2575: "lexical retrieval only (no AST/LSP)" | Implement AST-based extraction for top languages, or document heuristic extraction as a permanent limit. |
| 2587-2594 | BIC-11 window re-plan, typed 413 for oversize prompts, count_tokens exact/estimated with 413 | PARTIAL | DONE-CODE | src/PaRuX.Server/ChatProxyFailureResponse.cs; tests NearWindowReplanTests.cs, ProtocolInputTokenCountTests.cs, ChatProxyOversizeStatusTests.cs | none in code |
| 2595-2599 | BIC-11 tokenizer-bound cache identity (alias plus backend generation) | PARTIAL | DONE-CODE | RuntimeTokenCounter; tests ManagedTokenizerIdentityTests.cs, LiveTokenizerBudgetTests.cs, RuntimeTokenCountBasisTests.cs | none in code |
| 2589, 2593, 2603 | BIC-11 integrated-binary repeat, live two-model swap and restart with near-window prompts | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2603: evidence on binary 4f35240 (tokenizer-after-restart-result.json) | Repeat on the integrated final Core binary. |
| 2601, 2603 | BIC-11 exact counts for MCP provider payloads and non-llama runtimes (templates, summaries) | PARTIAL | MISSING-CODE | Plan 2601: MCP provider loop still estimates its rendered payload; canonical table: non-llama counting estimation is a documented residual | Exact non-llama and MCP-payload counting, or a documented limit. |
| 2605-2617 | BIC-12 native workbook formulas, editing, charts, Excel validation | PARTIAL, then DONE | DONE-CODE | Plan 2617 (DONE 2026-10-03); canonical table DONE. Test names per plan: WorkbookNativeV2Tests, WorkbookPatchStylePreserverTests. Not re-grepped in this audit. | none. Earlier 2607-2613 partial entries are superseded by 2617. |
| 2621, 2641-2642 | BIC-13 streaming PCM to WAV, cancellation, Create workspace TTS streaming | PARTIAL | DONE-CODE | src/PaRuX.Server/ContinuousSpeechV2Endpoints.cs; SpeechStreamingProtocol.cs; ContinuousTtsWorker.cs; tests ContinuousSpeechCancellationIntegrationTests.cs; src/PaRuX.App/Services/SpeechPcmWavStreamWriter.cs; SpeechClient.cs | none in code |
| 2636, 2642 | BIC-13 settings voice preview still buffered (MediaPlayer) | PARTIAL | MISSING-CODE | Plan 2642: preview path stays buffered by design | Incremental preview path, or document the limit. |
| 2641-2642 | BIC-13 App-side barge-in and interruptible voice turn-taking | PARTIAL | MISSING-CODE | "interrupt" matches only in src/PaRuX.Server/ContinuousTtsWorker.cs and coding-agent code; no voice turn-taking UX found in src/PaRuX.App | Implement UI turn-taking and barge-in, or mark unsupported. |
| 2621, 2642 | BIC-13 Kokoro live playback, time-to-first-audio, STT quality, interruption and follow-up recovery | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2621, 2642: synthetic fixtures only | Live Kokoro run measuring first audio, STT and interruption on the voice runtime. |
| 2623, 2625-2631, 2640 | BIC-13 training held-out evaluation for SFT, DPO, CPT, GRPO, Vision SFT, TTS SFT | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2629 (TTS 60/60 with reload and evaluation); plan 2631 (Vision 60/60; 36/36 synthetic format); plan 2625 (DPO, CPT, GRPO weaker outcomes) | Quality and regression results per advertised method on supported hardware. Human media quality is not performed (owner decision). |
| 2627, 2636 | BIC-13 reproducible training dependency locks (previously unpinned installs) | PARTIAL | DONE-CODE | src/PaRuX.Server/TrainingRuntimeLock.cs (`--require-hashes --no-deps`); TrainingRuntimeCatalog.cs | none in code |
| 2627, 2640 | BIC-13 Radeon 780M LLM/Vision training and non-CUDA training paths | PARTIAL | NEEDS-REAL-EVIDENCE | src/PaRuX.Server/ExLlamaV3BuildCatalog.cs requires NVIDIA CUDA; canonical table: 780M training BLOCKED-EXTERNAL | Supported non-CUDA hardware evidence, or owner acceptance that 780M is unsupported. |
| 2636 | BIC-13 warm, resident media worker with admission, unload, Gaming and STOP handling (production path) | PARTIAL | MISSING-CODE | src/PaRuX.Server/ManagedDiffusersResidentSession.cs is used only by ManagedDiffusersWarmBenchmarkService.cs. src/PaRuX.Server/ManagedDiffusersImageEngine.cs line 311 still calls process.Start per generation. | Wire the resident worker into the production media path with unload, Gaming and STOP handling. |
| 2634, 2640 | BIC-13 cold/warm media timings (1024x1024, 9 steps), ComfyUI comparison, human quality | PARTIAL | NEEDS-REAL-EVIDENCE | Harness tests 14/14 CPU (plan 2634); live serialized run pending | Serialized live cold2/warm3 run; human visual review (not performed by owner decision). |
| 2927-2932 | BIC-13 media RAM admission after runtime replacement | PARTIAL | DONE-CODE | Plan 2929-2930: focused media/resource tests 12/12; independent review PASS | none in code |
| 2644-2658 | BIC-14 browser and Android paired-client coverage, responsive WebClient, auth/CSRF, Keystore tests | PARTIAL, then DONE | DONE-CODE | Plan 2658 (DONE 2026-10-03, committed Core 3,908/3,908); src/PaRuX.Server/WebClient; tests WebAccessTests.cs, WebClientEndpointTests.cs, RemoteAccessServiceTests.cs | Physical-phone QA optional under release policy |
| 2662, 2664, 2668 | BIC-15 elevated loopback egress capture with same-run positive control, ETW attribution, real PaRuX generation | PARTIAL | NEEDS-REAL-EVIDENCE | scripts/sample-process-egress.ps1; docs/STRICT_LOCAL_EGRESS_EVIDENCE.md; plan 2664 verdict INCONCLUSIVE; canonical table: pre-release gate | Owner-authorized elevated pktmon/netsh capture with positive control, agent workload, independent analysis. Also packet-level egress proof and firewall audit (plan 2679). |
| 2666 | BIC-15 S1 connected-peer attestation of runtime-bound loopback connections | PARTIAL | DONE-CODE | src/PaRuX.Server/ConnectedPeerAttestation.cs; LocalAiProcessManager.cs; LlamaServerPerformanceProbe.cs | none in code |
| 2666 | BIC-15 live tests for retrieval attestation and relaunch after Core restart | PARTIAL | MISSING-CODE | Plan 2666: "Not yet covered by live tests" | Add live tests for retrieval attestation and relaunch after restart. |
| 2668 | BIC-15 restore gate, pre-restore snapshots, rollback, pruning, incomplete-snapshot 409 | PARTIAL | DONE-CODE | src/PaRuX.Server/BackupService.cs (`allowIncompleteRollbackSnapshot`); ExecutionProfileBackupService.cs; ProductV2Endpoints.cs; tests BackupResilienceTests.cs, BackupImportHttpTests.cs, BackupServiceTests.cs | none in code |
| 2668 | BIC-15 FlaUI test for restore and clear-snapshot dialogs | PARTIAL | MISSING-CODE | Plan 2668 lists it as open; no snapshot/restore dialog FlaUI test found in tests/PaRuX.UITests | Add the FlaUI test. |
| 2668, 2670 | BIC-15 cleanup of other optional files on rollback; single-transaction cross-store restore | PARTIAL | MISSING-CODE | Plan 2668: validate-then-swap with snapshot rollback, not a single transaction | Implement, or record as an accepted residual limit. |
| 2670, 2966-2970 | BIC-15 SQLite pool isolation (per-destination release, targeted regression) | PARTIAL | DONE-CODE | src/PaRuX.Server/SqlitePoolIsolation.cs; tests SqlitePoolIsolationTests.cs | none in code |
| 2680 | BIC-15 schema guard against recreated missing store databases (post-merge regression) | PARTIAL | DONE-CODE | SqliteSchemaGuard.ThrowIfInitializedDatabaseIsMissing used by AdapterStore.cs, ArtifactStore.cs, AutoLabStore.cs, AutomationStore.cs and others; tests SnapshotRemovedDatabaseTests.cs | Limit: a file recreated by a normal operation is still a valid empty store (plan 2680). |
| 2670, 2676 | BIC-15 IPv4/IPv6 listener ownership and exclusive binding | PARTIAL | DONE-CODE | src/PaRuX.Server/ManagedListenerOwnership.cs (AfInet6 / Tcp6RowOwnerPid); tests ManagedListenerOwnershipTests.cs | none in code |
| 2678, 2976 | BIC-15 foreign listener on shared port under live traffic, including arrival and removal | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2678: listener-race-result.json on one binary; plan 2976: live churn not covered | Repeat on the final binary, with arrival and removal during live streaming. |
| 2668, 2976 | BIC-15 backup and restore during concurrent chat, agent and sync activity | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2970: not proven | Concurrency test or live run. |
| 2670, 2679, 2682 | BIC-15 CloudFallback hard-disabled before inference egress; single-use remote grants; revocation cancels admitted work | PARTIAL | DONE-CODE | src/PaRuX.Server/CloudFallbackService.cs (`OpenStreamAsync` throws, lines 235-241); tests CloudFallbackTests.cs, ExplicitApiTaskRunnerTests.cs, InFlightRequestRegistryTests.cs | none in code |
| 2679, 2962 | BIC-15 packet-level egress proof, firewall audit, physical network disconnection | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2679 open | Packet capture and physical network test (merged with the elevated capture row above). |
| 2682 | BIC-15 cost attribution and media-job provenance; remote routing branch test-only | PARTIAL | MISSING-CODE | Plan 2682 lists both as open | Implement cost attribution and media-job provenance; decide the status of the remote routing branch. |
| 2972-2976 | BIC-15 strict-local chat route integration (Windows-only) | PARTIAL | DONE-CODE | tests/PaRuX.Server.Tests/StrictLocalInferenceIntegrationTests.cs | Other inference surfaces (plan 2976) |
| 2754-2803 | BIC-16 licence consent, revision-pinned downloads, storage provenance, discovery registry, source-path identity | PARTIAL | DONE-CODE | src/PaRuX.App/Services/ModelLicenseConsentPolicy.cs; tests ModelLicenseConsentPolicyTests.cs, CandidateActivationLicenseGateTests.cs; src/PaRuX.Server/AiStorageBudget.cs; tests ModelDiscoveryServiceTests.cs | Legal verification is out of scope (plan 2803) |
| 2805-2835 | BIC-16 Candidate evidence ledger, quality and performance producers, evaluation job API and persistence | PARTIAL | DONE-CODE | tests CandidateEvidenceServiceTests.cs, CandidateEvaluationJobServiceTests.cs, CandidateAcquisitionEvaluationIntegrationTests.cs | none in code |
| 2837-2844 | BIC-16 scoped capability/profile routing preferences (Automatic/Prefer/Force) | PARTIAL | DONE-CODE | tests CapabilityRoutingPreferenceTests.cs (11 and 14 per plan 2921, 2981) | none in code |
| 2846-2866, 2948-2952 | BIC-16 Candidate Model Hub UI (evaluation, acquisition, repair, notices, ignore) | PARTIAL | DONE-CODE | tests CandidateScopeTests.cs and Model Hub UI tests in tests/PaRuX.UITests/Tests (Candidate group 9/9 per plan 2876, 11/11 per plan 2945) | none in code |
| 2872-2878, 2916-2925 | BIC-16 explainable provisional fit and storage evidence | PARTIAL | DONE-CODE | Plan 2874-2877 (FlaUI 9/9); src/PaRuX.Server/AiStorageBudget.cs | none in code |
| 2889-2925 | BIC-16 fail-closed utility-policy schema, reliability estimator, cohort accountant, comparison primitive, active-reference resolver | PARTIAL | DONE-CODE | src/PaRuX.Server/CandidateUtilityComparisonEvaluator; CandidateUtilityPolicyStore.cs; tests CandidateUtilityComparisonEvaluatorTests.cs, CandidateUtilityEndpointsTests.cs | none in code |
| 2934-2946, 2989-2995, 3003-3010 | BIC-16 policy persistence, comparison endpoint, criteria editor, licence-at-start gate, Model Hub comparison UI | PARTIAL | DONE-CODE | CandidateUtilityEndpointsTests.cs; tests CandidateActivationLicenseGateTests.cs; Candidate Model Hub FlaUI group | Production calibration and live comparison (see NEEDS row) |
| 2996-3002 | BIC-16 revision-scoped discovery notices, defer/evaluate/ignore triage | PARTIAL | DONE-CODE | src/PaRuX.Server/ModelDiscoveryGroupedNotice.cs; tests ModelDiscoveryGroupedNoticeTests.cs; Model Hub FlaUI 5/5 (plan 2999) | none in code |
| 2345-2346 (cited by 2906, 2939, 2946 context) and 2866-2870 | BIC-16 promotion consent, promotion/rollback coordinator, restart reconcile | PARTIAL | DONE-CODE | src/PaRuX.Server/CandidateRecommendationService.cs; CandidateRecommendationStore.cs; CandidateRecommendationEndpoints.cs; tests CandidateRecommendationServiceTests.cs, CandidateRecommendationStoreTests.cs | Live promote and rollback with a real Candidate (see NEEDS row) |
| 2348, 2870 | BIC-16 Gaming cancellation of running evaluation jobs | PARTIAL | DONE-CODE | src/PaRuX.Server/CandidateEvaluationJobService.cs (`CancelForGaming`); tests CandidateEvaluationJobServiceTests.cs | none in code |
| 2978-2988 | BIC-16 manual-lock routing latency and Candidate TTFT and completion workload | PARTIAL | DONE-CODE | tests CapabilityRoutingPreferenceTests.cs (14/14), ParuxOverheadBenchmarkTests (plan 2983) | Exact-parity competitor run (see NEEDS row) |
| 2765-2770, 2872-2878 (first-run and storage) | BIC-16 first-run Simple acquisition | PARTIAL | DONE-CODE | src/PaRuX.App/Services/OnboardingAutoSetup.cs; OnboardingAutoSetupPresenter.cs; src/PaRuX.App/Views/OnboardingView.AutoSetup.cs | Live first-run acquisition on a clean PC (see NEEDS row) |
| 2859-2877, 2895, 2905, 2906, 2911-2914 | BIC-16 real GPU Candidate evaluation with exact revision-bound file and managed provenance | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2859, 2895, 2905: no exact Candidate installed; only synthetic and smoke evidence | Download a pinned Candidate under licence review, run quality and performance producers on RTX 5080, and record results. |
| 2936-2939, 2946, 2994 | BIC-16 production policy calibration and real configured comparison | PARTIAL | NEEDS-REAL-EVIDENCE | Plan 2936: production policy unconfigured; plan 2994: no calibrated evidence accepted | Owner-defined thresholds plus a real Candidate-vs-incumbent comparison. |
| 2906, 2916-2920 | BIC-16 external or user-managed incumbent identity; multi-candidate comparison | PARTIAL | MISSING-CODE | Plan 2920: "External/user-managed incumbent identity ... remain open" | Trusted incumbent identity for non-managed models, and multi-candidate comparison. |
| 2918, 2922, 2906 | BIC-16 profile-specific quality suites for coding, reasoning and tool use (only chat instruction-following smoke exists in this range) | PARTIAL | MISSING-CODE | Plan 2918, 2922: "No coding profile or model-quality claim has been added"; plan 2906: only chat smoke suite | Define and implement capability-specific suites, or keep recommendations chat-only. |
| 2895-2896, 2946 | BIC-16 power (battery or thermal) policy for Candidate work | PARTIAL | MISSING-CODE | Plan 2896 lists "gaming/idle/power policy" as open; no AI power policy found. Power-plan code in src/PaRuX.App/MainWindow.ConsolePower.cs is for the Console launcher only. | Define an AI power policy, or record it as out of scope. |
| 2696 (BIC-17 design), 2896 | BIC-16 idle unload of resident models | PARTIAL | SUPERSEDED | Plan 2696 (BIC-17 design choice): models stay resident; no idle unload | none (design decision) |
| 2684-2697 | BIC-17 Universal Local AI Gateway and one-click client integrations | DONE | DONE-CODE | src/PaRuX.Server/Gateway/GatewaySettings.cs (port 11435); tests ClientIntegrationTests.cs | Only the 16k coding-context limit, which is a model/VRAM profile decision (plan 2697) |
| 2699-2709 | Comparison references and evidence rules (exact-parity competitor matrices, cold/warm, repeats, tolerances) | n/a | NEEDS-REAL-EVIDENCE | Requirements text; plan 2707-2708 INCONCLUSIVE results | Run the exact-parity matrix with the defined tolerances. |
| 2713-2743 | 2026-09-30 whole-app verification and BIC-14/BIC-17 live evidence | historical | SUPERSEDED | Superseded by the 2026-10-03 BIC-14 completion and the BIC-17 DONE status (plan 2312-2333) | none |
| 3011-3017 | 2026-09-23 v1.9.4 candidate hardening and active-status gate | candidate | SUPERSEDED | Superseded by later released versions v4.8.0 and v4.9.0 (plan lines 11 and 2026-11-28 entries) | none |
| 3019-3066 | 2026-09-15 same-machine performance pass ("competitive, not universally best-in-class") | historical | NEEDS-REAL-EVIDENCE | Plan 3046-3066: PaRuX mixed vs LM Studio and Ollama; BEST_IN_CLASS INCONCLUSIVE; RuntimeBackendRaceService.cs present | Repeated exact-parity competitor matrix (cold/warm, quality floor, p95) before any best-in-class claim. |
| 3068-3109 | 2026-09-15 real local-AI artifact acceptance (cold-start, concurrency, cancellation, 27B warm API) | historical | NEEDS-REAL-EVIDENCE | Plan 3096-3109: live API evidence on the reference PC; UI/UX INCONCLUSIVE | Fresh WinUI UI and UX pass, and a competitor matrix with identical model, context and warm/cold state. |
| 3111-3145 | Conversation branch Previous/Next/Versions navigator never rendered (WinUI lifecycle) | fixed | DONE-CODE | src/PaRuX.App/Views/ChatView.NativeCodingBootstrap.cs lines 11-20 (initializers run from ChatView.OnLoaded); ChatView.ConversationBranches.cs; tests ChatViewBranchNavigatorLifecycleTests.cs | none in code |
| 3147-3176 | Real-UI sweep: Automations create/delete, STOP mid-stream, conversation delete | verified live | NEEDS-REAL-EVIDENCE | Manual UIA pass recorded in plan 3149-3176; no automated regression located for these exact flows | Automate the flows in FlaUI, or re-run on the current build. |
| 3178-3196 | Coding Agent `/code` handoff through folder picker, worktree, checkpoint and verification | partial | NEEDS-REAL-EVIDENCE | src/PaRuX.App/Services/CodeHandoffService.cs; plan 3192-3196: click-through stopped at the native folder picker (permission declined). Routing nit: a coding request AUTO-routed to Computer Use (plan 3184-3186, no test). | Interactive run with owner-granted picker access; decide on the AUTO classification nit. |
| 3200-3233 | Quick Chat bubble does not dock bottom-right (BubbleWindow restore order and clamp) | fixed | DONE-CODE | src/PaRuX.App/Windows/BubbleWindow.xaml.cs lines 233-241 (SetCollapsedGeometry before RestorePosition); tests BubbleWindowRestorePositionOrderTests.cs, BubblePlacementPolicyTests.cs | none in code |
| 3242-3257 | Runtime Manager advisor says no GPU when AMD iGPU is active | fixed | DONE-CODE | src/PaRuX.App/Views/RuntimeManagerView.cs lines 345-364 (GpuAdapters / GpuLargestDedicatedVideoMemoryBytes) | none in code |
| 3259-3272 | NVIDIA-only GpuDetected/VramTotalMib drives context budget (deeper finding) | open finding | SUPERSEDED | src/PaRuX.Server/ContextMemoryBudget.cs has no GpuDetected or VramTotalMib reference; budget uses RuntimeHardwareProfile and DXGI inputs (lines 89-172). Tests ContextMemoryBudgetTests.cs. | Confirm no remaining NVIDIA-only call site outside the budget (not verified here) |
| 3274-3290 | HotModelPoolCatalogTests shared models directory flake | fixed | DONE-CODE | Test seam described in plan 3286-3288 (ModelDownloadService.UseModelsDirectoryForTests); not re-located by grep | none in code |
| 3294-3345 | Virtual Context: digest folded into leading system message (Jinja error); oversized single message paged | fixed | DONE-CODE | src/PaRuX.Intelligence/ConversationWindowPlanner.cs lines 396-400; tests ConversationWindowPlannerTests.cs (`An_oversized_message_stays_inside_the_window...`) | none in code |
| 3347-3391 | Port 1234 shared with foreign process could receive prompts (sole-ownership check) | fixed | DONE-CODE | src/PaRuX.Server/LocalAiProcessManager.cs (`IsManagedTextRuntimeOwned`, lines 731, 804); ManagedListenerOwnership.cs; tests ManagedListenerOwnershipTests.cs | none in code |
| 3393-3420 | Prompt throughput misreported 6.6x lower (fixed workload sizing) | fixed | DONE-CODE | src/PaRuX.Server/LlamaServerPerformanceProbe.cs (PromptTokensPerSecond). The ~2,000-token sizing constant was not located by grep. | none in code |
| 3422-3445 | Training advisor that argues against unnecessary fine-tuning | done | DONE-CODE | src/PaRuX.Server/TrainingAdvisorService.cs; tests TrainingAdvisorTests.cs | none in code |
| 3451-3486 | Browser door (passphrase, PBKDF2, CSRF, lockout) and Ollama/OpenAI provider door | done | DONE-CODE | src/PaRuX.Server/WebAccessService.cs; ApiKeyService.cs; ProviderSurface.cs; tests WebAccessTests.cs, WebClientEndpointTests.cs, ApiKeyTests.cs, OllamaCompatibilitySemanticTests.cs | none in code |
| 3488-3540 | Context planner token estimation (measured ratios, tokenizer-counted pre-tokenization) | fixed | DONE-CODE | src/PaRuX.Intelligence/ConversationWindowPlanner.cs; RuntimeTokenCounter; tests ConversationWindowPlannerTests.cs. The earlier 3.0 chars/token note (plan 3341) is SUPERSEDED by the measured table at 3488. | none in code |
| 3541-3566 | Web search cited a DuckDuckGo ad click tracker | fixed | DONE-CODE | src/PaRuX.Server/WebSearchService.cs lines 442-477 (search-engine host rejected); tests WebSearchParsingTests.cs, WebSearchParityTests.cs. Dedicated ad-tracker test not located by name. | none in code |
| 3595-3605 | Network category probe: firewall advice matches real Windows network category | fixed | DONE-CODE | src/PaRuX.Server/NetworkCategoryProbe.cs; RemoteAccessService.cs; tests NetworkCategoryProbeTests.cs | none in code |
| 3568-3587 | Android pairing end-to-end on a phone or emulator (inbound connection blocked by firewall consent declined) | open | NEEDS-REAL-EVIDENCE | Plan 3580-3585: pairing not verified | Owner-consented firewall or network-category change, then pairing and generation on device or emulator. |
| 3607-3664 | Chat answered nothing: per-slot context floor (`--ctx-size` split across slots), compaction explanation, oversized single message | fixed | DONE-CODE | src/PaRuX.Server/RuntimeLaunchOptimizer.cs lines 393-410 (`MinimumUsablePerSlotContext` x slots); tests RuntimeContextFloorTests.cs, ConversationWindowPlannerTests.cs | none in code |
| 3666-3690 | Settings page sweep, Agents orchestrator run, corrupt history repair | verified live | NEEDS-REAL-EVIDENCE | Manual pass (plan 3668-3690); no per-page automated coverage verified | Automate per-page checks or re-run on the current build. |

## Counts

Counts are taken from the table rows above (one row per item; duplicate mentions are grouped into the row that carries the evidence).

- Table rows: 106
- DONE-CODE: 57
- NEEDS-REAL-EVIDENCE: 30
- MISSING-CODE: 14
- SUPERSEDED: 5

## MISSING-CODE rows (full list)

1. Plan 2466, 2958 (BIC-04): deterministic delayed-provider race injection for the Model Hub refresh path. No test located.
2. Plan 2524 (BIC-08): pinned 780M adapter selection for DirectML. Fails closed; blocked on an upstream ONNX Runtime GenAI version that supports device selection.
3. Plan 2575, 2577, 2579 (BIC-10): AST or LSP-equivalent symbol extraction. Only heuristic and lexical retrieval exist.
4. Plan 2601, 2603 (BIC-11): exact token counts for MCP provider payloads and non-llama runtimes (templates, summaries).
5. Plan 2636 (BIC-13): warm, resident production media worker. The resident session exists only for the warm benchmark. The production path still starts a process per generation (ManagedDiffusersImageEngine.cs line 311).
6. Plan 2636, 2642 (BIC-13): settings voice preview still uses the buffered path.
7. Plan 2641-2642 (BIC-13): App-side barge-in and voice turn-taking UX.
8. Plan 2666 (BIC-15): live tests for retrieval attestation and relaunch after Core restart.
9. Plan 2668 (BIC-15): FlaUI test for the restore and clear-snapshot dialogs.
10. Plan 2668, 2670 (BIC-15): cleanup of optional files on rollback, and single-transaction cross-store restore (currently validate-then-swap).
11. Plan 2682 (BIC-15): cost attribution and media-job provenance; the remote routing branch is test-only (plan wording).
12. Plan 2906, 2916-2920 (BIC-16): trusted identity for external or user-managed incumbents, and multi-candidate comparison.
13. Plan 2918, 2922, 2906 (BIC-16): coding, reasoning and tool-use quality suites and profile-specific recommendations. Only chat instruction-following smoke (and the General Chat suite referenced at plan 2404) exist.
14. Plan 2895-2896 (BIC-16): power (battery or thermal) policy for Candidate work.

## NEEDS-REAL-EVIDENCE grouped by evidence needed

Owner-run DPI, display and MSI:
- BIC-06 OS DPI 100/125/150 sweep, MSI-installed run, physical PC (plan 2498, 2508).
- BIC-07 elevated MSI install, upgrade 1.9.4 to 1.9.6, downgrade refusal, uninstall/reinstall, live GitHub feed (plan 2512, 2518).

Real hardware (GPU, CPU-only, AMD/Intel discrete, NPU):
- BIC-04 discrete AMD/Intel live free-VRAM (plan 2468-2470); live memory-pressure, model-swap and Gaming integration; physical CPU-only and NVIDIA launches (plan 2464-2472).
- BIC-08 real ONNX model runs (warm TTFT, concurrency, TensorRT-RTX); NPU execution (BLOCKED-EXTERNAL, plan 2524-2532).
- BIC-13 training on supported non-CUDA hardware; 780M training (BLOCKED-EXTERNAL, plan 2627, 2640).
- BIC-16 real GPU Candidate evaluation with an exact revision-bound file and managed provenance (plan 2859-2905); live promote and rollback.

Real model and runtime runs (integrated final binary):
- BIC-05 official Ollama-client repeat on the integrated final source, including vision and cancellation (plan 2478, 2488, 2492); AUTO timeout root cause with the new logging (plan 2478).
- BIC-11 repeat on the integrated final binary with near-window prompts, live swap and restart (plan 2589-2603).
- BIC-09 S4 real UI confirm and apply on the final main (plan 2545-2546); in-product before/after speed on the BIC-03 subset (plan 2549-2572); native VS Code extension-host run and real Git stage/revert (plan 2551-2572, 2964).
- BIC-10 real repository corpus with memory and retrieval precision at 1k/10k/50k files (plan 2575-2583).

Voice and media quality (human or live runs):
- BIC-13 live Kokoro playback, time to first audio, STT and interruption (plan 2621, 2642); cold/warm media timings and ComfyUI comparison, with human review not performed by owner decision (plan 2634, 2640); training quality per advertised method (plan 2623-2631).

Security and network evidence:
- BIC-15 elevated loopback egress capture with same-run positive control, ETW attribution and real PaRuX generation (plan 2662-2668); packet-level egress proof and firewall audit (plan 2679); foreign-listener race on the final binary including live churn (plan 2678, 2976); backup and restore under concurrent traffic (plan 2668, 2970).

Competitive and performance claims (exact-parity matrix):
- Plan 2699-2709 (comparison requirements); plan 3019-3066 (2026-09-15 pass, BEST_IN_CLASS INCONCLUSIVE); plan 3068-3109 (fresh WinUI UI/UX pass and competitor matrix); plan 2984-2988 and 2998-3002 (exact-parity response-speed run).

Manual live passes that need re-run or automation:
- Plan 3147-3176 (Automations, STOP, conversation delete); plan 3178-3196 (coding handoff click-through with owner-granted picker); plan 3666-3690 (Settings sweep); plan 3568-3587 (Android pairing with an owner-consented firewall or network-category change).

## SUPERSEDED rows

- Plan 2512, 2514: Authenticode BLOCKED-EXTERNAL and v1.8.0 provenance finding. Superseded by v4.9.0 (plan line 11, 2026-11-29: Authenticode-signed MSI and signed update envelope).
- Plan 2696, 2896: idle model unload. Superseded by the BIC-17 design (models stay resident; no idle unload).
- Plan 2713-2743: 2026-09-30 whole-app verification. Superseded by later BIC-14 and BIC-17 closure and the v4.x releases.
- Plan 3011-3017: 2026-09-23 v1.9.4 candidate status. Superseded by later released versions.
- Plan 3259-3272: NVIDIA-only GPU flags in the context budget. Superseded: ContextMemoryBudget now uses the hardware profile and DXGI inputs.

## Notes and limits

- Owner-direction removals (2026-11-22) did not affect any row in this range. No row here depends on the removed native Gaming Home, Steam, RetroAchievements, Discover, Wishlist, Smart Collections, or native Console/TV presenter. Gaming hard-off and the Playnite Console power-plan code are the only Gaming-related items referenced.
- Where I classified DONE-CODE from plan text without locating the test file (for example BIC-12 workbook, BIC-16 chat routing slice, HotModelPoolCatalogTests seam, prompt-throughput sizing), the row says so. These are the least-verified DONE-CODE rows.
- No test was run. "Test present" means the file or class name exists in the repository.


---

## Part 4

# PARUX_EXECUTION_PLAN.md audit, lines 3691-4904 (oldest history)

Audit date: 2026-11-30. Read-only: no file edited, no build or dotnet test run.
Method: read the full range; for each non-clearly-DONE item grepped current `src/` and `tests/` for the named symbols, files and test classes. Items marked "not re-grepped" were taken from the plan text and not independently re-checked here.

Status vocabulary: DONE-CODE (code and automated tests exist), NEEDS-REAL-EVIDENCE (code/tests exist, acceptance needs hardware, device, clean PC, real model weights or owner action), MISSING-CODE (required code or tests absent or open defect), SUPERSEDED (removed or replaced by a later decision; 2026-11-22 owner direction unless stated).

Cross-cutting notes:
- Owner direction 2026-11-22 (plan line 70-72): native Gaming Home/library UI, Steam/RetroAchievements, Wishlist, Smart Collections, native Console/TV presenter, Game Extensions, Discover are removed from the product UI. Server remnants still exist (for example `src/PaRuX.Server/Orchestration/Gaming/ExternalLibraryPricePolicies.cs`) and were not deleted, as the owner asked.
- Standard Portable discontinued in 4.5.1 (plan line 4893 is therefore SUPERSEDED).
- Release line: 3.1.0 (plan 4857) is superseded by the 4.x line (plan line 1-3690, 4.9.0 is HEAD).

## A. Items from 2026-09-07 to 2026-09-09 (lines 3691-4421)

| plan line | item (short) | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 3705-3741 | GPU detection: DXGI fallback when nvidia-smi absent; GpuUsageMeasured | verified live | DONE-CODE | `src/PaRuX.App/Services/ResourceMonitorService.cs`, `ResourceSnapshot.cs` (GpuUsageMeasured) | none |
| 3743-3779 | Web search: POST + browser UA, lite.duckduckgo fallback, empty-result notice | verified live | DONE-CODE | `src/PaRuX.Server/WebSearchService.cs` (lite endpoint line 259), `ContextEngineService.cs` (empty-result notice), `tests/PaRuX.Server.Tests/WebSearchParsingTests.cs` (6 facts) | none |
| 3781-3792 | Web-search toggle "Unavailable - Core did not answer" (retry 3x) | verified live (Core path); unreachable branch not live-verified | DONE-CODE | `src/PaRuX.App/Views/SettingsView.xaml.cs` (line 2280 text); no dedicated UI test found | optional: live exercise of unreachable branch |
| 3811-3843 | Desktop project creation route POST /api/v1/projects/desktop | verified live | DONE-CODE | `src/PaRuX.Server/Program.cs`, `src/PaRuX.App/Services/ProjectManagerClient.cs`; `tests/PaRuX.Server.Tests/DesktopProjectEndpointTests.cs` | none |
| 3845-3874 | Training: honest hardware-limit path; AutoLab verified; role fields to pickers | accepted limit / verified | DONE-CODE (AutoLab, pickers) | `tests/PaRuX.Server.Tests/AutoLabTests.cs`, `AdvancedTrainingMethodsTests.cs` | none for code |
| 3857-3859, 4206-4211, 4218-4222 | Local fine-tune on this PC (CUDA/Unsloth) not acceptable on iGPU; training success not claimed | accepted limit | NEEDS-REAL-EVIDENCE | `src/PaRuX.Server/TrainingLabService.cs` (stderr tail present); `LifecycleLabCoverageTests.cs` | run SFT/DPO end-to-end on a CUDA GPU; record success |
| 4208-4211 | No CPU or DirectML fallback in training script for any of six methods | accepted limit (2026-09-09) | MISSING-CODE (product decision) | training script (no fallback) | owner decision: add fallback or keep limit |
| 3876-3888 | Release-gate flake: SQLite ClearAllPools across parallel tests; collections serialized | open, tracked | MISSING-CODE | Five `[CollectionDefinition(... DisableParallelization = true)]` classes exist; production still calls ClearAllPools (row 1) | see row 1 |
| 3883-3885, 3925-3937 | ClearAllPools in production clears every store's pool (BackupService.cs:677 concern) | open, "tracked separately" | MISSING-CODE | Backup and store paths now use `src/PaRuX.Server/SqlitePoolIsolation.cs` (ClearPool per connection, lines 20, 35) and `ReleaseBackupDestination`. Still calling ClearAllPools() at 6 sites: `ArtifactWorkspace/ArtifactStore.cs:403`, `CapabilityProfiler/CapabilityProfilerStore.cs:266`, `ContextGraph/ContextGraphStore.cs:1322`, `Knowledge/KnowledgeBenchmark.cs:163`, `Knowledge/KnowledgeIndex.cs:135,777`. Tests still call it in 33 files | convert the 6 production sites to ClearPool(connection); then re-run serial gate |
| 3946-3980 | Lifecycle Lab dataset picker: supported formats only, size unknown label | verified live | DONE-CODE | `src/PaRuX.App/Views/LifecycleLabView.cs`; `tests/PaRuX.UITests/Tests/LifecycleLabCoverageTests.cs` | none |
| 3975-3980 | Lifecycle Lab free-text inputs (Eval role, AutoLab roles, promotion target) to pickers | open UX candidate | MISSING-CODE | `LifecycleLabView.cs` still has free-text TextBox controls (not itemised in this audit) | convert role/target fields to pickers over ModelRoleCatalog |
| 3890-3923 | Eval run: poll run to completion, render per-case verdicts, survive Refresh | verified live | DONE-CODE | `LifecycleLabView.cs`; `LifecycleLabCoverageTests.cs` | none |
| 3984-4019 | Column ComboBoxes stuck blank: disabled until populated | verified live | DONE-CODE | `LifecycleLabView.cs` | none |
| 4021-4029, 4043-4047 | Tools & Automations: permission save for built-in skills (SetPermissions path) | verified live | DONE-CODE | `src/PaRuX.Server/SkillRegistryService.cs` (SetPermissions), `Program.cs` (/permissions route), `tests/PaRuX.Server.Tests/SkillPermissionPolicyTests.cs` | none |
| 4054-4064 | MCP server presets picker (filesystem, git, sqlite, fetch, memory, sequential-thinking) | verified live | MISSING-CODE (tests) | `src/PaRuX.App/Services/McpServerPresetCatalog.cs` exists; no test in `tests/` references it | add unit tests for catalog and form fill |
| 4072-4107 | Observability/Updates/Workflows/Model Intelligence sweep; Ollama race INCONCLUSIVE | mixed | NEEDS-REAL-EVIDENCE | Ollama race recorded as INCONCLUSIVE (reasoning-only stream); no fair content-token race exists | fair same-model race with content tokens |
| 4109-4152 | Model Hub downloads: real sizes (blobs=true), dialog width 1040, immediate busy state, Remove for cancelled/failed | verified live | DONE-CODE | `src/PaRuX.Server/ModelDownloadService.cs`, `Program.cs` (DELETE downloads route); `src/PaRuX.App/Views/ModelHubView.cs` (MaxWidth 1040 line 5033; SetBusy line 4738); `tests/PaRuX.Server.Tests/ModelDownloadServiceTests.cs` (Remove_deletes..., Remove_refuses..., Remove_gives_up..., Remove_returns_false..., GetDetailsAsync_requests_blobs_true...) | none |
| 4158-4163 | Quick Chat bubble covers Model Hub Resume/Remove buttons while scrolled | noticed, not fixed | MISSING-CODE | `tests/PaRuX.Server.Tests/BubblePlacementPolicyTests.cs` covers generic placement only; no page-aware docking | page-aware bubble placement |
| 4173-4187 | Bubble dock below composer, 20px inset | verified live | DONE-CODE | `BubblePlacementPolicyTests.cs`, `BubbleWindowRestorePositionOrderTests.cs` | none |
| 4189-4216 | Bubble/composer collision; training tail buffer; HotModelPoolCatalogTests root scoping | fixed, verified | DONE-CODE | `src/PaRuX.Server/TrainingLabService.cs`; `tests/PaRuX.Server.Tests/HotModelPoolCatalogTests.cs` (UseRootForTests in `src/PaRuX.Server/LocalAiPaths.cs`) | none |
| 4224-4233 | Advanced NavigationView footer items hidden under Recent chats; fix reverted | found, not fixed | MISSING-CODE | `src/PaRuX.App/MainWindow.Workspaces.cs` (`ApplyNavigationMode`) | layout fix without compact-pane regression; UIA test |
| 4237-4262 | Gate: PowerShell parse, Release compile errors, nvidia-smi per-turn probe cache, Gaming-hard-off silent 200 | fixed | DONE-CODE | `src/PaRuX.Server/GpuPerformanceTelemetryService.cs` (cached path); regression tests per plan | none |
| 4264-4271 | LocalAiPaths.StateDir test seam | fixed | DONE-CODE | `src/PaRuX.Server/LocalAiPaths.cs` (UseStateDirForTests) | none |
| 4298-4300, 4545 | WinML provider discovery and NPU execution | open | NEEDS-REAL-EVIDENCE | WinML worker present; provider reported NotPresent (plan 4545); no vendor NPU runtime | install NPU runtime; run NPU generation with cancel/reload |
| 4300-4308, 4353-4358, 4537-4539 | ComfyUI/Diffusers: video, audio, 3D, training execution; 1024x1024 image gate passed | partial | NEEDS-REAL-EVIDENCE | `src/PaRuX.Server/ComfyWorkflowRunner.cs`; live evidence `.ai/artifacts/comfyui-live-20260927/` (image only) | live video, audio, 3D, training on hardware; LLM admission and pressure recovery |
| 4303-4304, 4353-4356 | Android pairing beyond install; emulator smoke; physical phone | open | NEEDS-REAL-EVIDENCE | No adb device (plan 4533, 4757) | emulator or physical phone run; paired-client flow |
| 4299-4300, 4359-4363, 4750-4753 | Engine Race: cross-build and cross-format | partly closed | NEEDS-REAL-EVIDENCE | Real b10545/b10549 CUDA race ran (plan 4753); `tests/PaRuX.Server.Tests/EngineRaceEvidenceStoreTests.cs` | cross-format (EXL3/ONNX) race with exact same-quality winners |
| 4364-4366, 4598-4599 | Fuller competitor matrix (VRAM residency, concurrency, cancel, long context, 27B) | open | NEEDS-REAL-EVIDENCE | Same-PC race returned Comparable=no (plan 4598) | controlled same-weights matrix with p50/p95 |
| 4367-4370 | Android emulator optional smoke | open | NEEDS-REAL-EVIDENCE | as above | run emulator smoke |
| 4375-4393 | MSI install/uninstall passed; upgrade and downgrade open | partial | NEEDS-REAL-EVIDENCE | `scripts/test-msi.ps1` (elevated) | upgrade-from-previous and downgrade-guard run with prior MSI |
| 4395-4420 | Non-elevated sandbox tests, benchmark isolation | environment | NEEDS-REAL-EVIDENCE | `WindowsCodingSandboxIntegrationTests` needs elevated run | elevated run |
| 4447-4468 | Competitive reference rule and non-blocking scope | policy | NEEDS-REAL-EVIDENCE | not a deliverable; each perf claim needs its own evidence | measured evidence per claim |
| 4470-4489 | Physical Windows PC acceptance matrix (WinUI, GPU, Engine Race, competitor benchmarks, Android) | required | NEEDS-REAL-EVIDENCE | plan itself marks PHYSICAL_PC_ACCEPTANCE_REQUIRED | run matrix on the target PC |

## B. Items from 2026-09-19 to 2026-09-30 (lines 4491-4904 region, first part)

| plan line | item (short) | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 4491-4496 | WorkloadOrchestrator state machine, /api/v1/gaming routes, suspend providers | DONE (2026-09-19) | DONE-CODE | `src/PaRuX.Server/Orchestration/Gaming/WorkloadOrchestrator.cs`, `Providers/SuspendProviders.cs`, `QuickResumeService.cs`; `tests/PaRuX.Server.Tests/WorkloadOrchestratorTests.cs` | physical game handoff proof (NEEDS-REAL-EVIDENCE, see row L6) |
| 4498-4503 | BIC-06/13/16: Qwen-Image candidate labelling, ComfyUI 0.37.0, 7z forward-only extractor | PARTIAL | NEEDS-REAL-EVIDENCE | `tests/PaRuX.Server.Tests/ModelDiscoveryServiceTests.cs`, `ModelDiscoveryCohortTests.cs`; ComfyUI live gate (plan 4537) | GPU quality/fit evidence for Qwen image variants; explicit license acceptance; multi-DPI (BIC-06) |
| 4505-4508 | BIC-09 SafeArchiveExtractor: choose 7z path by signature, not suffix | fixed | DONE-CODE | `src/PaRuX.Server/` SafeArchiveExtractor; `tests/PaRuX.Server.Tests/SafeArchiveExtractorTests.cs` | none |
| 4505-4510, 4553-4558, 4609-4612 | BIC-09 apply: CodeWorktreeApplyService and MultiRepositoryApplyService (dirty targets allowed, git apply --check, reverse check) | PARTIAL | DONE-CODE | `tests/PaRuX.Server.Tests/CodeWorktreeApplyServiceTests.cs`, `MultiRepositoryApplyServiceTests.cs`; FlaUI apply tests (plan 4580) | none for code |
| 4610-4612, 4628-4631 | BIC-09 open defects: sandbox NuGet artifact applied; apply button stays enabled after apply; stale progress status | open (plan 4631) | MISSING-CODE | not located in this audit; listed as open in plan | fix the three defects; FlaUI regression |
| 4631, 4681, 4705 | BIC-09 measured successful-task latency; repeat-task success rate; native editor acceptance | open | NEEDS-REAL-EVIDENCE | pilot tasks 124-179 s vs target 2-3 min (plan 4686) | measure latency distribution and success rate |
| 4602-4608 | AppContainer ACL timeout; fail-fast on sandbox setup; bounded icacls | fixed | DONE-CODE | `src/PaRuX.App/Services/WindowsCodingSandbox.cs`; `tests/PaRuX.Server.Tests/AgentWorktreeGitTrustTests.cs` | elevated live rerun |
| 4664-4677 | P0 sandbox containment: AgentWorktreeGitTrust, read-only git grants, fsmonitor off | fixed | DONE-CODE | `tests/PaRuX.Server.Tests/AgentWorktreeGitTrustTests.cs`, `AgentWorktreeGitTrustCharacterizationTests.cs` | none |
| 4633-4662 | Measured coding-model selection (Wilson lower bound, hardware gate, min 3 attempts) | new | DONE-CODE | `src/PaRuX.Server/CodingModelSelector.cs`, `src/PaRuX.Contracts/CodingModelSelectionContracts.cs`; `tests/PaRuX.Server.Tests/CodingModelSelectorTests.cs`, `CodingModelSelectionServiceTests.cs` | benchmark breadth (row 26) |
| 4657-4658 | 27B roughly 16 GB RAM footprint not in fit accounting | open | MISSING-CODE | not located in this audit; plan lists as open | include system-RAM footprint in fit estimate |
| 4660, 4669-4670 | run_command edits detected; 8192 coding context | fixed | DONE-CODE | per plan (fingerprint and n_ctx estimator; not re-grepped) | none |
| 4680 | Stale AppContainer ACEs on repositories not used again | open | MISSING-CODE | plan line 4680 | cleanup of stale ACEs |
| 4680-4681 | n_ctx probe on first task after unload | open | MISSING-CODE | plan line 4680 | fix probe timing |
| 4686-4711 | Parity suite: 25/30 held-out, median 118.6 s; Claude Code timing 24 s vs PaRuX 62 s | partial | NEEDS-REAL-EVIDENCE | plan 4690-4711; suite runs via coding agent | full suite on final binaries; measured parity corpus |
| 4702-4707 | Next actionable: reuse indexes across worktrees of same commit (about 25 s per task) | open | MISSING-CODE | context graph now repo-scoped (plan 4709); cross-worktree index reuse not located | implement reuse |
| 4706 | Stop logging pre-swap "context too small" line | open | MISSING-CODE | not located in this audit | remove misleading log line |
| 4711-4713 | Quality gaps: path-ambiguous goals; verifier selection on multi-verifier fixtures; about 13 s first-request model swap | open | MISSING-CODE | plan lines 4711-4713 | implement fixes |
| 4714-4717 | Residency: consecutive coding tasks keep 27B resident; role-specific residency decision | decision | DONE-CODE | plan decision 2026-09-30 | none |
| 4719-4725 | Lifecycle Eval to SFT live; Model Routing live | live verified | DONE-CODE | `LifecycleLabCoverageTests.cs`; plan 4719-4725 (live evidence `.ai/artifacts/functional-20260930/`) | none |
| 4727-4733 | Remaining surfaces: Gaming Mode provider detection (Nyrna/Sunshine) fixed; Updates Check honest 404; Computer Use Notepad | mixed | DONE-CODE (Nyrna, Computer Use); NEEDS-REAL-EVIDENCE (Updates) | Computer Use per plan 4749 | Updates: public release feed and upgrade/rollback run |
| 4739-4743 | HR Endless Sampler evaluated and not offered; Wan 2.2 speed not competitive-benchmarked | assessment | NEEDS-REAL-EVIDENCE | plan 4739-4743 (artifact `hr-endless-performance-assessment.md`) | matched competitor benchmark before any best-in-class claim |
| 4745-4753 | Managed runtime install catalog (CUDA dependency archives, stable discovery) and race | fixed | DONE-CODE | plan 4751-4753 ("Targeted catalog/install/integrity tests 50/50") | none |
| 4755-4765 | Wan default UI video continuity (anchored clips, cuts removed) | fixed | DONE-CODE | `tests/PaRuX.Server.Tests/ComfyProgressTests.cs` (15/15 per plan) | perceptual quality on controlled benchmark (NEEDS-REAL-EVIDENCE, row 32) |
| 4767-4773 | Create: Instruction edit (type=edit) vs image variation; FlaUI mode test | fixed | DONE-CODE | `src/PaRuX.App/Views/CreateWorkspaceView.cs`; `tests/PaRuX.UITests/Tests/CreateWorkspaceModesCoverageTests.cs` | none |
| 4775-4784 | Final gates: NO-GO closeout; Server 3849/3849; root App build blocked by protected SettingsView.xaml | verdict | NEEDS-REAL-EVIDENCE | plan 4779; root App build failure reported | resolve protected SettingsView.xaml named-control build failure; clean-PC MSI; signing; physical phone; network capture |
| 4783 | Remaining evidence: authorized release signing identity; signed envelope | external | NEEDS-REAL-EVIDENCE | plan 4757 (four self-issued certs only) | owner signing identity and signed envelope |
| 4783 | Remaining software: editor, retrieval, tokenizer, window, workbook completeness; concurrent recovery and listener safeguards; full BIC-16 promotion/rollback lifecycle | open | MISSING-CODE | plan 4783 (not individually located) | implement and test |
| 4783 | Remaining evidence: cross-vendor memory/ONNX; paired-client permissions/STOP; broader media/training/voice quality; fair competitor/task corpus | open | NEEDS-REAL-EVIDENCE | plan 4783 | run on hardware |

## C. Release 3.0.0 to 3.1.0 (lines 4785-4860)

| plan line | item (short) | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 4786-4789 | Release 3.0.0 controllers + TV routing + XOutput | open | SUPERSEDED | native Console/TV presenter removed (2026-11-22); XOutput absent (plan 4731); driverless shim replaces (row 87) | none |
| 4789 | Release 3.0.0 microphone voice | open | NEEDS-REAL-EVIDENCE | `src/PaRuX.App/Services/MicrophoneChooser.cs`, `VoiceConversationController.cs`; `tests/PaRuX.Server.Tests/MicrophoneChooserTests.cs`, `ChatVoiceTests.cs` | live voice on hardware |
| 4789 | Release 3.0.0 Android pairing end to end; upgrade from older MSI; Lifecycle Lab training | open | NEEDS-REAL-EVIDENCE | see rows 3, 9, 13 | physical phone; upgrade; GPU training |
| 4789 | Release 3.0.0 SteamGridDB live key | open | SUPERSEDED | no SteamGridDB code under `src/` or `tools/`; Steam removed 2026-11-22 | none |
| 4789 | Release 3.0.0 full FlaUI rerun | open | DONE-CODE | later FlaUI runs: 375 passed (plan 4901) | none |
| 4791-4795 | Release 3.0.0 Android APK; first-run side pane fix; Model Hub Start board | verified | DONE-CODE | `src/PaRuX.App/Services/ModelHubStartPresenter.cs`; `tests/PaRuX.Server.Tests/ModelHubStartPresenterTests.cs` | none |
| 4794-4797 | Start board on a fresh PC (engine-missing tiles) | unit tests only | NEEDS-REAL-EVIDENCE | plan 4797 | clean-PC run |
| 4797 | Hub Text/Media tabs still carry developer wording in Advanced | open | MISSING-CODE | not located in this audit | localize/simplify wording |
| 4796 | Games library hero and side filter rail | added | SUPERSEDED | native library UI removed 2026-11-22 | none |
| 4799-4800 | LKS audited baseline and mandate | audit | DONE-CODE (LKS-0) | plan 4801-4811 | none |
| 4815 | LKS-1 generic formats (Markdown, HTML, JSON, YAML, CSV, eml, archives, code, etc.) | Implemented, auto-tested | DONE-CODE | `src/PaRuX.Server/Knowledge/GenericExtractorSupport.cs` (GenericExtractors), `StructuredDocumentExtractor.cs`; `tests/PaRuX.Server.Tests/GenericExtractorTests.cs`, `StructuredDocumentExtractorTests.cs`; PdfPig 0.1.16 in `PaRuX.Server.csproj` | none |
| 4815 | LKS-1 format gaps: legacy .doc/.ppt, .msg body, rar, OOXML/PDF inside archives, 7z fixture | gaps | MISSING-CODE | plan 4815 ("no 7z fixture test") | add formats and 7z fixture test |
| 4816 | LKS-2 search engine: FTS5 dual index, identifier-aware router, RRF | Implemented, verified Corporate Lite | DONE-CODE | `src/PaRuX.Server/Knowledge/KnowledgeIndex.cs` (kn_fts unicode61 tokenchars, kn_tri trigram, fallback when FTS5 missing); `tests/PaRuX.Server.Tests/KnowledgeIndexTests.cs`, `RagRetrievalQualityTests.cs`, `LexicalRetrievalQualityBenchmarkTests.cs` | RRF (k=60) not located by grep; confirm before claiming |
| 4817 | LKS-3 incremental indexing (job, cancel, resume, rename by hash, guards) | Implemented, verified | DONE-CODE | `src/PaRuX.Server/Knowledge/KnowledgeJobService.AutoRecovery.cs`, `KnowledgeIndex.cs`, `KnowledgeFolderWatcher.cs`; `tests/PaRuX.Server.Tests/KnowledgeSkillsTests.cs`, `KnowledgeLksTests.cs` | none |
| 4818 | LKS-4 citations and document assistant; open-at-position for real viewers | citations verified; open-at-position not verified | MISSING-CODE (open-at-position) | `src/PaRuX.Server/Knowledge/DocumentChat.cs`, `DocumentSkills.cs`; `tests/PaRuX.UITests/Tests/DocumentSearchUiTests.cs` | open original at position (PDF page, Office file) |
| 4818 | LKS-4 model-answer quality over retrieved passages (4B candidate) | being re-measured | NEEDS-REAL-EVIDENCE | plan 4818 | measured answer-quality run |
| 4819 | LKS-5 automotive parsers: DBC, ARXML, ODX, CDD, optional A2L | Implemented, synthetic only | DONE-CODE | `src/PaRuX.Server/Knowledge/DbcExtractor.cs`, `ArxmlExtractor.cs`, `OdxExtractor.cs`, `CddExtractor.cs`, `A2lExtractor.cs`; `tests/PaRuX.Server.Tests/AutomotiveExtractorTests.cs`. Deviation: DbcParserLib (planned, MIT) is not in `PaRuX.Server.csproj` | none for code |
| 4819 | LKS-5 real-world DBC/ARXML/ODX/CDD files | not exercised | NEEDS-REAL-EVIDENCE | plan 4819 (none may be committed) | run on owner's real files, locally |
| 4820 | LKS-6 optional OCR: IOcrEngine, default Windows OCR, RapidOcrNet optional | Implemented; Windows OCR verified | DONE-CODE | `src/PaRuX.Server/Knowledge/Ocr.cs` (IOcrEngine, WindowsOcrEngine, UnavailableOcrEngine, ImageOcrExtractor) | scanned-document acceptance on owner corpus (NEEDS-REAL-EVIDENCE, same row) |
| 4820 | LKS-6 RapidOcrNet optional engine | planned optional | MISSING-CODE | RapidOcrNet not in any csproj | add only if owner wants it (optional) |
| 4821 | LKS-7 low-resource (16 GB, no dGPU) profile; reference-PC benchmark | Implemented; reference run needs hardware | NEEDS-REAL-EVIDENCE | memory guards in `KnowledgeJobService.AutoRecovery.cs`; profile code not fully located in this audit | run on Ryzen 5 PRO 230 / Radeon 760M / 16 GB reference PC |
| 4822 | LKS-8 strict offline mode; pinned model downloads; sensitive-path denylist; rag.db protection | partial | DONE-CODE (offline, pinned, denylist) | `src/PaRuX.Server/Knowledge/KnowledgeSettings.cs` (StrictOffline, OfflineBlockedException), `EmbeddingService.cs`, `Knowledge/MultilingualE5EmbeddingProvider.cs` (pinned), `Knowledge/KnowledgeSecurity.cs`, `Orchestration/AgentSensitivePaths.cs` | rag.db ACL/DPAPI protection not confirmed by this audit |
| 4822 | LKS-8 zero outbound traffic proof (BIC-15 packet capture) | open | NEEDS-REAL-EVIDENCE | `tests/PaRuX.Server.Tests/Bic15BoundaryTests.cs`; no packet capture (plan 4550) | packet capture or firewall audit on a Windows PC |
| 4823 | LKS-9 UI: RAG Settings card, chat footer sources, Simple/Advanced disclosure | Implemented, FlaUI verified | DONE-CODE | `src/PaRuX.App/Views/SettingsView.Knowledge.cs`; `tests/PaRuX.UITests/Tests/DocumentSearchUiTests.cs`, `DocumentSkillsAndRagWipeUiTests.cs` | none |
| 4824 | LKS-10 tests/docs: CPU-only/GPU tests, FlaUI regression of other workspaces, CHANGELOG and technical docs | PARTIAL | MISSING-CODE | `KnowledgeSkillsTests.cs` exists; the other items are not located | add CPU-only/GPU tests, docs, FlaUI coverage |
| 4826-4828 | Section L: competitive additions authored, not compiled (2026-11-05) | WIP | NEEDS-REAL-EVIDENCE | later full gates (plan 4883-4901: Server 14,243 passed, FlaUI 375 passed) cover parts | per-item acceptance below |
| 4830 | L1 local tuning runtime, evaluation, measured hardware admission | MISSING | NEEDS-REAL-EVIDENCE | partial code: `src/PaRuX.App/Views/ModelTuningStatusControl.cs`, `src/PaRuX.Server/TuningSuggestions.cs`, `tests/PaRuX.Server.Tests/ModelTuningPresenterTests.cs` | confirm measured admission; not verified in this audit |
| 4831-4832 | L2 Codex-class coding: selective per-hunk apply transaction | PARTIAL | DONE-CODE | `src/PaRuX.App/Services/CodingSelectiveHunkApplyService.cs`, `src/PaRuX.App/Views/ChatView.SelectiveHunkReview.cs`; `tests/PaRuX.Server.Tests/CodingSelectiveHunkApplyServiceTests.cs`, `CodingHunkReviewPlannerTests.cs`, `CodingHunkReviewDiffReaderGitTests.cs` | none for code |
| 4831-4832 | L2 Windows compile/xUnit/FlaUI, concurrent process attacks, power-loss behavior | open | NEEDS-REAL-EVIDENCE | plan 4832 | Windows test run and adversarial tests |
| 4833 | L3 two-model quick compare (owner-only Core POST/GET, Advanced Chat Compare) | PARTIAL | DONE-CODE | `src/PaRuX.Server/QuickChatComparisonPresenter.cs`; `tests/PaRuX.Server.Tests/QuickChatComparisonPolicyTests.cs` | none for code |
| 4833 | L3 real two-model inference and GPU contention/cancel check | open | NEEDS-REAL-EVIDENCE | plan 4833 | live two-model run |
| 4834 | L4 external game library import (metadata-only, 1000 cap) | PARTIAL | SUPERSEDED | native library UI removed 2026-11-22 (plan 70-72) | none |
| 4835 | L5 legal wishlist and price-watch (Steam quote, watch preference) | PARTIAL | SUPERSEDED | Wishlist removed 2026-11-22; only server remnant `src/PaRuX.Server/Orchestration/Gaming/ExternalLibraryPricePolicies.cs` | none (owner direction) |
| 4836 | L5 manual batch price check | PARTIAL | SUPERSEDED | as L5 | none |
| 4837 | L6 game suspension: focus/battery/temperature triggers, OS event and sensor wiring | PARTIAL | MISSING-CODE | `src/PaRuX.Server/Orchestration/Gaming/Providers/SuspendProviders.cs`; `WorkloadOrchestratorTests.cs`; plan says OS event and sensor wiring still missing. AI/game handoff is kept by owner direction | wire focus/battery/temperature signals; physical game test (NEEDS-REAL-EVIDENCE) |
| 4838 | L7 controller remap and consent-gated undo: runtime wiring | PARTIAL | MISSING-CODE | `src/PaRuX.Server/Orchestration/Gaming/GameControllerProfileStore.cs` (per-game profile exists); runtime remap/undo wiring not located | runtime remap and undo wiring; physical pads (NEEDS-REAL-EVIDENCE) |
| 4839-4845 | L8 local AI game assistant (prepare endpoint, selected guide sources, draft-only handoff) | PARTIAL | SUPERSEDED (UI); endpoint remains | `src/PaRuX.Server/Orchestration/Gaming/GamingEndpoints.cs` (assistant/prepare, line 165), `LocalGameChatPolicy.cs`; Gaming Home UI removed 2026-11-22 | real inference evidence if the endpoint is kept (NEEDS-REAL-EVIDENCE) |
| 4846 | L9 compliance: SBOM/licence, literal EN/IT audit, public-safety check | PARTIAL | NEEDS-REAL-EVIDENCE | `tools/check-public-safety.ps1`, `tools/test-gaming-downloads-mods.ps1` exist; no executed scan in plan | run scans and accessibility audit on Windows |
| 4840-4846 | 2026-11-05 branch reconciliation, native harness, L8 continuation: authored, not run | WIP | NEEDS-REAL-EVIDENCE | later gates supersede parts (plan 4883-4901) | per-item Windows run |
| 4847-4848 | Next execution order (Windows integration, FlaUI, 3.1.0 release) | plan | SUPERSEDED | release line moved to 4.x (HEAD 4.9.0) | none |
| 4850-4856 | LI: setup profiles (modular Both/AI/Gaming), role profiles, document skills, secure delete, FlaUI verified | verified | DONE-CODE | `src/PaRuX.App/Services/SetupProfilePolicy.cs` (ParseChoice); `tests/PaRuX.Server.Tests/SetupProfilePolicyTests.cs`; `tests/PaRuX.UITests/Tests/SetupProfileRuntimeUiTests.cs`, `RoleProfilePanelUiTests.cs`, `DocumentSkillsAndRagWipeUiTests.cs` | none |
| 4854 | Setup profile: Core MediaStop on a really loaded model not verified | open | NEEDS-REAL-EVIDENCE | plan 4852 | live MediaStop with loaded model |
| 4852 | Setup profile planner failure text English only | open | MISSING-CODE | plan 4852 | localize planner failure text |
| 4854 | Role profile recommendation quality on real models not verified; `--explain` with a model | open | NEEDS-REAL-EVIDENCE | plan 4853-4854 | real-model run |
| 4857-4859 | HANDOFF 2026-11-05 and 3.1.0 release runbook (not cut) | plan | SUPERSEDED | release line moved to 4.x | none |

## D. Controllers, chat, UX and Gaming sections (lines 4861-4884)

| plan line | item (short) | old status | current status | evidence (paths / tests) | what remains |
|---|---|---|---|---|---|
| 4861 | Controllers 2026-11-14: emulated scenarios, Escape exits Console, enumeration on OneXPlayer | emulated verified; physical BLOCKED-HW | NEEDS-REAL-EVIDENCE | `tests/PaRuX.Server.Tests/ControllerEmulatedScenarioTests.cs`; FlaUI Escape test (plan 4861) | physical presses A/B/X/Y, triggers, D-pad, sticks, hot-plug on 8BitDo |
| 4861 | Controllers: no controller-type-specific glyphs or labels | open | MISSING-CODE | plan 4861 | controller-specific glyphs |
| 4861 | Console/TV presenter parts | removed | SUPERSEDED | owner direction 2026-11-22 | none |
| 4863 | Chat generation settings (temperature, top P, length, seed), off by default | verified | DONE-CODE | `tests/PaRuX.UITests/Tests/ChatGenerationSettingsUiTests.cs`; 3 xUnit cases | quality/speed measurement (not required for DONE) |
| 4865 | Screen audit: Create "Provenance not recorded" on fresh install | open | NEEDS-REAL-EVIDENCE | `tests/PaRuX.Server.Tests/MediaProvenanceFormatterTests.cs`; App `MediaProvenanceFormatter.cs` | screenshot check on fresh install |
| 4865 | Screen audit: Chat footer truncates "Choose code folder" | open | NEEDS-REAL-EVIDENCE | plan 4865 | layout check at 1280x800 |
| 4865 | Screen audit: Gaming library density; Add and import header | open | SUPERSEDED | native Gaming library UI removed 2026-11-22 | none |
| 4867 | Edit and resend own message | verified (no model, no attachments) | DONE-CODE | `tests/PaRuX.UITests/Tests/ChatEditUserMessageUiTests.cs` | real-model and attachment run (NEEDS-REAL-EVIDENCE) |
| 4869 | Controller live view (sticks, buttons, axes, hat) | NOT RUN with physical controller | DONE-CODE | 4 xUnit cases on pure model; FlaUI refusal path | physical controller run (NEEDS-REAL-EVIDENCE) |
| 4871-4873 | Simplicity passes; flaky Console and chat tests under desktop contention | open | DONE-CODE | full FlaUI Regression 375 passed (plan 4901) | none |
| 4875 | Backend batch: plugins, audit log (hash-chained), outbound webhooks (HMAC, DNS-checked) | backend only | DONE-CODE | `src/PaRuX.Server/ProductV2Endpoints.cs` (/api/v2/plugins, /api/v2/audit, /api/v2/webhooks); `src/PaRuX.Server/WebhookService.cs`, `AuditLogService` ; `tests/PaRuX.Server.Tests/WebhookServiceTests.cs`, `AuditLogServiceTests.cs` | none |
| 4877 | Per-game controller profiles: store, routes, launch-time application | backend only; launch not applied | MISSING-CODE | `GameControllerProfileStore` (`tests/PaRuX.Server.Tests/GameControllerProfileStoreTests.cs`); routes `GamingEndpoints.cs` 532-548 | launch-time application of per-game profile; game-detail UI is SUPERSEDED |
| 4879 | Steam achievements (read-only) | backend only | SUPERSEDED | Steam removed 2026-11-22; no achievement route found under `src/` | none |
| 4881 | Smart collections | UI not done | SUPERSEDED | removed 2026-11-22 | none |
| 4881 | Sampling presets; owner records UI (plugins, activity log, webhooks) | verified | DONE-CODE | `tests/PaRuX.UITests/Tests/SettingsOwnerRecordsUiTests.cs`; sampling presets via chat `preset_id` | page-by-page screen review (minor) |
| 4883 | Real-app tests: physical buttons, real game launch, real Steam call | NOT RUN | NEEDS-REAL-EVIDENCE | plan 4883 | physical operator run (Steam part SUPERSEDED) |
| 4885 | Switch library (Eden, base games vs updates/DLC) | verified scan; launch not run | DONE-CODE | `src/PaRuX.Server/Orchestration/Gaming/Emulators/SwitchTitleFiles.cs`, `EmulatorDiscovery.cs`; `tests/PaRuX.Server.Tests/SwitchTitleFilesTests.cs` | launch a Switch game via Eden (NEEDS-REAL-EVIDENCE) |
| 4885 | Switch game launch through Eden from library | NOT RUN | NEEDS-REAL-EVIDENCE | plan 4885 | live launch |
| 4887 | Driverless Xbox pad: user-mode xinput shim, shared memory, folder installer | PARTIAL | DONE-CODE | `native/xinput-shim/parux_xinput.c`, `scripts/build-xinput-shim.ps1`; `src/PaRuX.Server/Orchestration/Gaming/Providers/VirtualPad/SharedMemoryXInput.cs`, `src/PaRuX.Server/Orchestration/Gaming/XInputShimInstaller.cs`; routes `GamingEndpoints.cs` 511-527; `tests/PaRuX.Server.Tests/XInputShimTests.cs`, `XInputShimInstallerTests.cs` | none for code |
| 4887 | Driverless pad: games reading DirectInput or raw HID still see the physical pad (HidHide not replaced) | limit | MISSING-CODE | plan 4887 | decide on replacement for HidHide hiding |
| 4887 | Driverless pad: x86 shim not run in 32-bit game; DLLs unsigned; no real game run | limits | NEEDS-REAL-EVIDENCE | plan 4887 | 32-bit game test; signing in packaging; real game run |
| 4889 | Vibration forwarding from shim to physical pad | implemented | DONE-CODE | `SharedMemoryXInput.cs` (ReadRumble), `src/PaRuX.App/Services/XInputShimBridge.cs` | physical vibration felt; whether the 8BitDo has a motor (NEEDS-REAL-EVIDENCE) |
| 4891 | Corporate Lite 4.3.0 acceptance: PASS on 319 synthetic files | verified | NEEDS-REAL-EVIDENCE | `tests/corporate/measure-corporate-lite.ps1` (strict gate run) | clean second PC, 8 GB RAM, firewall-blocked network (plan 4893 NOT RUN) |
| 4891 | Per-device access roles (Read only for paired devices and browser sessions) | PARTIAL | DONE-CODE | `src/PaRuX.Server/PrincipalRoleStore.cs` (read-only check line 77); `tests/PaRuX.Server.Tests/PrincipalRoleStoreTests.cs` | none for code |
| 4891 | Per-route role table beyond read-only; per-user accounts; SSO | NOT DONE | MISSING-CODE | plan 4891 | implement if required |
| 4891 | Roles exercised with a real paired phone | NOT RUN | NEEDS-REAL-EVIDENCE | plan 4891 | paired phone run |
| 4893 | Standard Portable 4.3.0 acceptance (12/12) | verified | SUPERSEDED | Standard Portable discontinued in 4.5.1 | none |
| 4895 | Downloads real-app tests: pause/resume with Range, checksum, restart recovery | verified (simulated) | DONE-CODE | `tests/PaRuX.UITests/Tests/RealDownloadsUiTests.cs`; `src/PaRuX.Server/Orchestration/Gaming/Downloads/GameDownloadManager.cs`; `ModelDownloadService.cs` | torrent peer, 8 GiB archive limit, disk-full (NEEDS-REAL-EVIDENCE) |
| 4897 | Real game launched through PaRuX (Ghost of Tsushima) | verified once | SUPERSEDED | native library UI removed 2026-11-22; server path `ManualGameSessionService.cs` remains | FPS and exit path not measured (no longer in scope) |
| 4899 | External OpenAI-compatible server: chat should use it (owner decision pending) | decision pending | NEEDS-REAL-EVIDENCE | `src/PaRuX.Server/ExternalTextProviderService.cs`; `tests/PaRuX.UITests/Tests/ExternalProviderChatUiTests.cs` | owner decision (owner action) |
| 4901 | Save backup mirroring to owner folder (additive, SHA-256 checked) | verified (ordinary folders) | DONE-CODE | `src/PaRuX.Server/Orchestration/Gaming/GameSaveBackupSync.cs`, `GameSaveBackupEndpoints.cs`; `tests/PaRuX.Server.Tests/GameSaveBackupSyncTests.cs`; `tests/PaRuX.UITests/Tests/SaveBackupSyncUiTests.cs` | real cloud client, NAS or USB drive (NEEDS-REAL-EVIDENCE) |
| 4901 | Per-game controller settings in game detail panel | verified | SUPERSEDED | game-detail panel is part of removed native library UI | none |
| 4902 | 2026-11-29 ComfyUI auto-stop with nonblocking exclusive maintenance lease | implemented, unverified live | DONE-CODE | `src/PaRuX.Server/RuntimeInstallService.cs`, `GenerationActivityTracker.cs` | real runtime integration (NEEDS-REAL-EVIDENCE) |
| 4902 | GGUF diffusion, Wan 2.2 14B, FLUX.1 split and audio Hub need runnable integrations | open | MISSING-CODE | config present: `src/PaRuX.Server/Assets/config/wan-video-14b-api.json`, `ComfyGgufNodeService.cs`, `ComfyWorkflowRunner.cs`; runnable path not verified | make each path runnable; ComfyUI workflow/model tests |
| 4902 | Hugging Face metadata refresh, live search (347 candidates) | verified | DONE-CODE | `src/PaRuX.Server/HuggingFaceModelDiscoveryProvider.cs`; `ModelDiscoveryServiceTests.cs` | none |
| 4902 | WiX EULA acceptance and MSI build, install, upgrade and shortcut matrix | open | NEEDS-REAL-EVIDENCE | `installer/PaRuX.Setup/License.rtf`, `PaRuX.Setup.wixproj` (LicenseRtf); EULA consent not run | operator run of MSI matrix |
| 4902 | First-token benchmark; full server suite rerun (interrupted by machine freeze) | open | NEEDS-REAL-EVIDENCE | plan 4902-4904 | bounded full suite run; benchmark |
| 4904 | Controller profiles and sign-in device gates: source and tests only; physical controller and TV startup acceptance | open | NEEDS-REAL-EVIDENCE | plan 4904 | physical controller run |
| 4904 | Audio navigation UI | open | MISSING-CODE | not located in this audit | implement and test audio Hub navigation |

## E. Gaming-section items retained by the owner direction (lines 4861-4897)

Covered in section D (rows for controllers, per-game profiles, Switch, shim, Downloads).

---

## Counts (rows above, counted by script over the status column)

- DONE-CODE: 54
- NEEDS-REAL-EVIDENCE: 46
- MISSING-CODE: 29
- SUPERSEDED: 16

Total: 145 rows. Some rows group several related items (for example 4447-4468 competitive policy and 4840-4846 WIP), so the row count is below the raw number of plan bullets.

## Verification limits

- Grep and Glob confirmed file and symbol existence. Test pass status was not re-run (as instructed).
- Items marked "not located in this audit" could not be confirmed by grep. Treat them as open per the plan text.
- The plan's own DONE claims for live-verified items were not re-executed.
