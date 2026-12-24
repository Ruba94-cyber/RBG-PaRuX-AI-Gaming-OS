## Unreleased development

Nothing user-visible yet after 5.1.0.

## 5.1.0 (release, 2026-12-24)

Supersedes `5.0.0` (signed MSI, signed update manifest, signed Android APK, Windows SBOM). Built from `17eb280f`.
Summary, results and the checks that are NOT RUN: `docs/RELEASE_NOTES_5.1.0.md`.

- Chat highlights code blocks and renders common LaTeX formulas.
- An older window can no longer overwrite or bring back a saved chat. Work it could not save goes to a visible recovered copy.
- First run, chat starters, "answer from my documents" and image creation take fewer steps and use plainer words.
- New provider routes for other apps: rerank, transcription, speech and image generation (an owner grant per key, off by default), plus guarded Ollama model delete and pull status.
- The Italian interface now covers Create, Model Hub, Projects, routing and Settings texts that still appeared in English.
- The Light theme is readable everywhere when Windows itself is dark, dialogs included. Pages keep one left edge from tab to tab.
- Search in documents finds a word that ends a sentence. Printable meshes are simplified faster with identical output.
- Create says that image setup is missing instead of asking to wait for a check that has already ended.
- An engine install is reported as completed only after its state is saved, and saving retries while the file is being read.
- The throttled test runner works in Release builds.

## 5.0.0 (release, 2026-12-08)

Supersedes `4.10.0` (signed MSI, signed update manifest, signed Android APK, Windows SBOM). Built from `24aaa1fe`.
Summary and the owner-only checks that are NOT RUN: `docs/RELEASE_NOTES_5.0.0.md`. The entries below are the detailed
changes since 4.10.0.


- Direct HTTP Resume checks that the saved partial contains the bytes PaRuX actually received before appending. If that cannot be proved, the file is kept and the transfer is not published.
- Retrying an interrupted image-to-video chain requires its original retained image. PaRuX no longer substitutes another reference image or silently restarts as text-to-video.
- Supported small root ZIP archives keep exact legacy PowerPoint member names, including bounded Western Latin accents, in visible-slide citations. Selective refresh keeps earlier safe results available until replacement is proved.
- A missing named Corporate starter GGUF is reported as missing; it does not cause PaRuX to substitute an unrelated imported model.
- Playnite prerequisite inventory distinguishes a complete same-folder observation from Desktop and Fullscreen files found in separate locations. This is not a launch or controller test.
- Optional model, corpus and native tests now explicitly record skips when their prerequisites are unavailable. An interrupted audit is not a coverage result.

- Download workers release their queue slot after a transfer component returns an unexpected state or format error. A published package stays intact even if its separate installation does not finish.
- Incremental code indexing leaves a file's prior index intact when stopped before that file commits or when its content changes after scanning. Retry is explicit; this is not whole-repository rollback.
- Structured Knowledge uses bounded current visibility proof for supported legacy PowerPoint. Affected older extraction results are withheld until normal reindexing; originals are not modified.
- A chat turn using MCP no longer carries its in-flight context to a different provider route if settings change mid-turn. Start a new turn to use the new route.
- Development validation shows measured Linux results separately from candidate, hardware and native package requirements.

- Downloads can review portable install records after a restart without changing files, re-installing anything, or treating a missing library entry as permission to delete.
- Android Settings separates an invalid pairing from connection failure and can retry without removing the device.
- Classic RAG shows searchable source counts separately from physically retained content.
- PowerPoint extraction keeps words together across formatting changes, preserves authored line breaks, and continues to omit hidden and unlisted content.
- The strict Corporate offline package check now has a one-command disposable-Windows runner with pinned artifact identity and fresh required stage evidence.
- Android keeps job drafts across PC changes, treats a cancellation request separately from its final result, and opens Gallery outputs according to their actual image/video format. Chat and Gallery label PC-only results instead of offering broken downloads.
- Corporate document indexing pauses between initial hash reads and resumes large PDFs at the first unstaged page. The prior searchable revision stays available if replacement is stopped.
- Gaming handoff refuses while an owned evaluation or media scope has not confirmed local cleanup. The initial media recovery probe now cooperates with Gaming cancellation without claiming the remote prompt stopped. Native VRAM, FPS and game launch results are separate.
- Watched folders wait for the most recent change before reindexing. A callback from a replaced watcher cannot consume new work, and Gaming deferral preserves pending updates.
- A closed download queue no longer claims a paused download was resumed. Both manual and Gaming-triggered resume retain the last pause state and reason once the worker manager closes.
- ZIP removal refuses when an exact installed dependent requires the mod or the bounded receipt scan cannot establish that removal is safe. The owner-only Review ZIP dialog shows verified backup and reverse-dependency evidence separately, without making file changes.
- Model Hub Start no longer assigns roles as a side effect of browsing. Setup lets owners explicitly choose a local Chat model without downloading or verifying it.
- First setup suggests only suitable standard Chat starters and keeps explicit selections separate from automatic choices that follow current hardware advice.
- Refuse incomplete workbook previews before any output; preserve the original workbook and allow a new valid proposal.
- Add separate owner approval before the internal Microsoft acquisition boundary; no live connector or provider route has been enabled.
- Preserve valid terminal download history when a legacy record is unreadable and retain the QR-approved Android pairing identity.
- Resolve private Corporate storage before opening Core state; refuse stale bootstrap evidence in clean-profile diagnostics.
- Restore Playnite launcher focus across visits and verify exact connected-display selection without using the primary as a fallback.
- Keep AI stopped when Gaming shutdown is unconfirmed. Separate native Return-to-AI evidence and retain unknown VRAM readings instead of inventing a delta.
- Bound Chat's durable context read and reject stale semantic ranking or repository publications after concurrent updates.
- Preserve typed local speech timeout through playback teardown without exposing raw worker errors; Stop retains priority.
- Refresh Android Chat health/profile on reconnect, reject results from the previous Core, and preserve honest unknown Gaming status.

- Pause ordinary folder indexing and defer a pending vector-repair batch at safe checkpoints during Gaming. A manual hold remains in force; committed data stays available.
- Explain when a staged mod recovery is blocked or the recorded game executable is unavailable, while retaining verified recovery material.
- Use the fixed Android Guava variant through Media3 and keep advisory evidence tied to the exact rebuilt package.

- Preserve typed archive member names across index reload, including distinct members that render the same caption.
- Show a read-only restore preview for a verified backup of the selected imported emulator game. It does not write save files.
- Show controller button labels when Windows reports one for the selected device; keep raw indexes available.
- Recheck the same Corporate text model once after clearing idle retrieval memory when measured fit is too small, without relaxing the memory limit.

- Keep interrupted or failed Android stream tails visible only in that session; do not save, replay, or use them as completed context.
- Bound Local API response sizes and raw Chat SSE framing, without changing provider approval or automatic cloud eligibility.
- Refuse ambiguous or changed Playnite configuration before applying or rolling back the selected Aniki theme.
- Serialize emulator restore checkpoint publication and reject out-of-date evidence without writing to game saves.
- Retain completed portable installations when only the matching library metadata is removed.
- Avoid leaving a recorded but unusable paired device when certificate metadata cannot be read.
- Honor Stop before promoting new managed source files, and stop the selected Model Hub evaluation even if storing its history fails.
- Localize the Android Tools screen in English and Italian and label actions for accessibility.

## 4.10.0 (release, 2026-11-30)

Supersedes `4.9.0` (MSI, Android APK, signed update manifest; Corporate Lite stays at 4.9.0). Details and known limits: `docs/RELEASE_NOTES_4.10.0.md`.

- **Model Hub media search:** bounded live Hugging Face search (25 s, 12 repos, 4 in parallel), honest *incomplete* status, shared 5-minute cache for both lanes, non-runnable formats listed with the reason and not downloadable.
- **ComfyUI-GGUF (opt-in):** consented, pinned and hash-locked install into the PaRuX-managed ComfyUI only; GGUF media stays blocked until the node is verified against a restarted ComfyUI.
- **Calibration, engine install queue, runtime update with a model loaded:** selected model measured or refused with a reason; per-card queue/cancel; persisted auto-unload and guarded reload.
- **Controller:** opt-in desktop mouse; on-screen keyboard, hotkey, run program, close window actions (hotkey/close never during Gaming).
- **Streaming:** chosen TV and refresh/resolution while streaming, explicit consent, restored afterwards.
- **Installer:** shortcut choice remembered across upgrade/repair.
- **Real-run fixes:** Wan 2.2 14B two-expert graph; Qwen-Image 2.1 Turbo hint applied; no chat 503 when another app holds port 1234; Xbox short taps and on-screen keyboard; ComfyUI loopback cannot be overridden by tuning flags.
- **Version:** `Directory.Build.props` 4.10.0; Android `versionName` 4.10.0, `versionCode` 33.

## 4.6.0 (official release, 2026-11-26)

Supersedes `4.5.1` and consolidates every post-4.5.1 fix, performance improvement, native-gaming removal, and AI parity feature into the 4.6.0 official release (MSI, Corporate Lite, Android APK, signed update manifest).

- **Core inference & hot-path performance:** CUDA full-offload launches now disable the host-RAM prompt cache (`--cache-ram 0`) and enable adaptive pooled parallel slots (`--parallel` up to 4 with `--kv-unified` and `--kv-unified-per-slot`), avoiding KV oversubscription. Added hot-path residency/health/module caching (thread-safe immutable records + `Volatile`), `K32GetProcessMemoryInfo` working-set sampling, and opt-in `PARUX_CHAT_PHASE_TRACE=1`. Measured on RTX 5080 (`Qwen3-4B-Q4_K_M`, Core `/api/v1/chat/completions`): TTFT short **76.4 ms** (was 141 ms), 1k **164.4 ms** (was 376 ms), 4k **496.0 ms** (was 861 ms), RAG TTFT **164 ms** (30/30 grounded, hit@5 10/10).
- **WinUI cold start:** lazy-loaded `ChatPage`, `OnboardingPage`, and `OnScreenKeyboardOverlay`, moved non-paint setup to `DispatcherQueuePriority.Low`, cached `AppPaths.EnsureCreated()`, and enabled `PublishReadyToRun` for Release publishes. Cold window start dropped from **1378–1837 ms** (build) to **591–640 ms** (build) and **332–341 ms** (Release publish + ReadyToRun).
- **Idle CPU & runtime reliability:** adaptive polling cuts idle CPU (UI + Core) from 3.84% to ~1.99% of one core; fixed model-switch hang on `/load` when the previous runtime is owned by Core (6/6 switches OK in 1.9–4.6 s); restored streamed `usage` frame on the tool-enabled path.
- **Sign-in startup & MSI uninstall cleanup:** `LogonRegistration` registers the current user's scheduled task `PaRuX at sign-in` (InteractiveToken, LeastPrivilege, Normal priority 4) with HKCU Run fallback, honours the owner's Desktop window choice (`normal` vs `minimized`), raises BelowNormal to Normal on `--logon`, and warns in Settings when Windows did not start PaRuX. Full MSI uninstall (`REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE`, never on major upgrade) runs headless `PaRuX.exe --uninstall-logon-cleanup` (user + elevated) to remove only PaRuX's own task and Run value, and removes empty `Redist` folders.
- **Native Gaming UI removal complete (steps 2–8):** removed legacy native Gaming Home/library UI, native Console/TV presenter, Steam/RetroAchievements, Game Extensions, Discover, Wishlist, Smart Collections, and dead native-library contracts/metadata services (~24,000 lines removed). Collapsed the `AI | Gaming` top bar into the sidebar **`Games`** workspace (`Ctrl+2`). Preserved all kept capabilities: Playnite Fullscreen Console mode, AI↔game handoff/hard-off, downloads/staging, modding/AI Mod Studio/Skin Studio, controller tools (VirtualPad/HidHide/XInput shim), display switching, Sunshine streaming, save backups, and local game guide.
- **AI capabilities & usability:**
  - **Mid-run agent steering & durable file rewind:** observable/cancellable steering queue delivered at coding-agent step boundaries; conversation rewind to message N now reverses durable Git patches applied by `CodeWorktreeApplyService` after N while refusing honestly if the user edited files or moved HEAD, with full undo.
  - **Text-to-3D & pure-C# 3D export:** local two-stage text-to-3D pipeline (text → reference image → 3D GLB) and pure-C#, bounds-checked GLB → **OBJ**, binary **STL**, and 64-byte-aligned **USDZ** exporter (`POST /api/v1/threed/text-to-3d`, `POST /api/v1/threed/export`, EN+IT UI in Create > 3D Studio).
  - **Multi-GPU training:** `TrainingMultiGpuStrategy` (`single`, `device-map-auto`, `data-parallel` DDP via `torchrun`), validated `CUDA_VISIBLE_DEVICES` and per-GPU `max_memory`, planner admission and wizard UI (EN+IT).
  - **Training Lab real-run fixes:** aligned `/api/v1/training/engine/install` with `TrainingRuntimeCatalog.InstallAsync` (`runtime-manifest.json`), added `PYTHONUNBUFFERED=1`, fixed progressive step numbering in `history`, and filtered trainer summary rows with `loss: null`. Verified on real RTX 5080 (Blackwell `sm_120`, `torch 2.10.0+cu128`, `unsloth 2026.9.4`): QLoRA 4-bit SFT and 16-bit DoRA SFT both completed with saved safetensors adapters.
  - **Agent skills & Knowledge connectors:** hardened `sql-read` (`EXPLAIN` / `EXPLAIN QUERY PLAN` read-only support, 5 s timeout), added deterministic `scatter` SVG charts, extended YouTube connector allowlist (`youtube.com` + `www.youtube.com`) and EN+IT error messages.
  - **Usability finishing:** drag-and-drop / paste files onto Chat and Knowledge, first-run consent for background runtime downloads, quick actions (`Ctrl+Shift+F/M/G/A/I`), visible "Stop when Console ends" support-app option.
- **Android verification:** 53/53 Gradle unit tests passed; Debug + R8-minified Release APK built; verified cold launch and Compose `PairingScreen` with 0 crashes on Android 15 emulator (`PaRuX_Test`).
- **Version:** `Directory.Build.props` 4.6.0; Android `versionName` 4.6.0, `versionCode` 29.
- **Known limits:** see `docs/RELEASE_NOTES_4.6.0.md`.

## 4.5.1 (pre-release candidate, 2026-11-25; built and signed locally, not published until the owner decides)

Supersedes the 4.5.0 pre-release (Corporate Lite only, commit 6e904b35): 4.5.1 is the complete 4.5 line (MSI, APK, Corporate Lite, signed update manifest; the Standard Portable is discontinued) and consolidates the changes made after 4.5.0. Everything listed under 4.5.0 below still applies.

- **Standard Portable discontinued; use the MSI; Corporate Lite remains portable.** PaRuX now has two distributions only (MSI and Corporate Lite). `scripts/build-portable.ps1` and `tests/portable/verify-standard-portable.ps1` are removed; the CPU-only application stage that Corporate Lite packages is now the internal `scripts/build-corporate-app-shell.ps1`. The retired `parux.portable` marker is still recognised read-only so an extracted old package keeps its adjacent `PaRuXData`; its in-app update check explains that the channel is closed and points to the MSI. Migration steps (copy `PaRuXData`, nothing deleted automatically): `docs/guides/INSTALL.md`.
- **Console TV selector:** persistent multi-select list of TVs with a stable monitor identity and a history of monitors seen; Console mode is always startable (no blocking dialog); TV names configured in the legacy Console settings are imported.
- **Return to PaRuX:** when Playnite Fullscreen closes, PaRuX comes back to the foreground; Playnite Fullscreen is raised above open windows when handed off.
- **Generic start-up orchestrator:** sign-in start sequence with support apps (optional helper programs started with PaRuX, pinned HTTPS installer asset, no runtime endpoint), a never-pause (no-freeze) list, a start-up timing log and a dry-run mode. Launcher-specific importers were removed; the guide (EN/IT) is under `docs/guides/`.
- **Consent for background downloads:** downloads in the background and online catalog checks are opt-in. The previous implicit default (on) becomes OFF: settings saved by 4.5.0 and earlier have no consent record and read as OFF until the switch is turned on once. Corporate Lite stays always off.
- **Portable / MSI fixes:** meeting notes and saved web pages stay inside `PaRuXData` in Portable and Corporate packages; user skill ids are validated; duplicate model ids are listed once; the MSI now bundles the Visual C++ runtime app-local.
- **Optional MSI features (off by default): controller drivers and Sunshine.** The MSI can carry the official, unmodified, hash-pinned ViGEmBus 1.22.0 (BSD-3-Clause) and HidHide 1.5.230.0 (MIT) installers and the Sunshine 2026.914.233613 portable package (GPL-3.0, source offer included), pins in `packaging/redist-installers.lock.json`. They are separate features, never installed by a silent install unless `PARUX_ADD_DRIVERS=1` / `PARUX_ADD_SUNSHINE=1` / `ADDLOCAL=` says so. Drivers: an elevated helper verifies size, SHA-256 and Authenticode, skips anything already on the PC, runs the vendor installer silently after the setup ends, logs to `%ProgramData%\PaRuX\logs`, and on removal uninstalls only what it recorded. Sunshine: only the ZIP is placed; PaRuX unpacks it per user on request, no service, firewall rule or autostart. Settings > Support apps and the Runtime inventory show state and ownership (PARUX_MANAGED / SYSTEM_DETECTED / USER_MANAGED, restart required). `build-msi.ps1 -NoRedist` builds without them; the MSI grows by about 52 MB of payload. Needs UAC; drivers may need a restart; ViGEmBus is retired upstream; Sunshine opens network ports only while running. NOT RUN: no real install of either feature; the setup page was not displayed. See `docs/guides/INSTALL.md`.
- **Version:** `Directory.Build.props` 4.5.1; Android `versionName` 4.5.1, `versionCode` 28.
- **Known limits (not established):** no physical test with a real pad, Playnite Fullscreen with a running game, or a training GPU; no run on a real corporate PC; the Windows Game Bar block is opt-in and does not stop the Win+G shortcut; self-signed certificate without SmartScreen reputation; the MSI was not installed on a clean PC; Android pairing on a physical phone not tested. See `docs/RELEASE_NOTES_4.5.1.md`.
## 4.5.0 (pre-release, Corporate Lite only; superseded by 4.5.1)

Consolidates everything merged after the 4.4.0 tag (the older "unreleased" and "integration" sections below describe the same work in more detail).

- **Layered portable layout:** Standard Portable and Corporate Lite ZIPs now hold a small `PaRuX.exe` launcher plus `app\`, `PaRuXData\`, `docs\` and `launchers\`; the builders verify the ZIP root. MSI and MSIX are unchanged.
- **Corporate Lite:** CPU engine by default, bundled Vulkan runtime for discrete GPUs (integrated GPUs stay on CPU), dynamic RAM admission with actionable refusals, per-data-root single instance, fail-closed loopback dials, visible start-up failure message, two bundled models. When the default model is refused by the memory plan and no model was requested, PaRuX now starts the smaller bundled model listed in the package manifest (only if the planner admits it), says so in English and Italian (runtime status, diagnostics, chat route event), remembers the choice until free RAM grows significantly, and never replaces a model the user asked for or changes saved settings. Verified by unit tests and a real run on this PC, not yet through a rebuilt package.
- **Console mode:** simple "Start PaRuX in Console mode" (no TV needed, any pad), Playnite Fullscreen handoff with journaled, reversible Aniki theme changes and recovery, configurable pad hold time, opt-in Console power plan with crash-safe restore, opt-in per-user Xbox Game Bar block with consent, journal and crash recovery.
- **Games tools page:** slim, additive Games tools workspace page; per-game launch focus and post-launch actions; game-file writes refused while a Playnite game runs; unverified torrent downloads are marked not installable.
- **AI / Chat (slices A, B, C, D):** self-healing tool calls, managed Python in chat with approval UI, constrained-output guard, agent loop guard, OpenAPI bodies, MCP lifecycle REST, fail-closed MCP admission (committed `tool_calls`, duplicate/oversized arguments refused, SSE memory budget); Canvas sandbox preview, real token usage and `/usage`, prompt variables and document pins, chat appearance themes, group chat; Paperless-ngx connector, Brave + Readability web search with numbered sources, guided re-embed, meeting assistant, system dictation, Agent Flows; training parity (full/DoRA/embedding/GSPO admission, FP8 refusal, export verifier).
- **Knowledge:** readers for Vector CAN traces, Outlook `.msg`, Word 97-2003 `.doc`, PowerPoint 97-2003 `.ppt`; exact short identifiers; file-metadata questions about a named trace.
- **UI fixes:** Italian gaps found by a real-window audit, Orbit selection tint, Settings/Help pinned in the navigation footer, Projects page alignment.
- **Sandbox / security:** AppContainer Job Object caps memory and active processes; MCP tool names are case-sensitive.
- **Corporate retrieval reliability:** the bundled ONNX embedding and reranker engines retry and recover on their own after a transient load failure, and Corporate RAM admission no longer blocks the small alternative model.
- **Knowledge:** passages indexed without a vector are repaired automatically (bounded background job); local file protection for indexed content hardened.
- **Sandbox:** the AppContainer chat-code and coding sandboxes tolerate non-canonical folder ACLs and never restrict system folders.
- **Evaluation:** the runtime-dependency hash cache no longer trusts a file changed in the last 3 seconds (a same-size rewrite inside one timestamp tick could keep a stale hash).
- **Consent for background downloads (4.5.x):** "Keep runtimes up to date (downloads in the background; checks online catalogs)" / "Mantieni i runtime aggiornati (scarica in background e consulta i cataloghi online)" is now OFF by default and recorded with a consent time when switched on; scheduled maintenance makes no online catalog request and no download without it (a manual check still proposes only), and Corporate is always off. Settings written by builds whose implicit default was ON have no consent record and read as OFF until the switch is turned on once. Found when a clean Standard Portable silently fetched a 106 MB runtime and queried model catalogs within a minute of its first start.
- **Portable / MSI fixes (4.5.x):** meeting notes and saved web pages stay inside `PaRuXData` in the Portable and Corporate packages; user skill ids are validated; the model-id error lists each id once; the MSI build bundles the Visual C++ runtime app-local (needs an MSI rebuild).
- **Version:** `Directory.Build.props` 4.5.0; Android `versionName` 4.5.0, `versionCode` 27.
- **Known limits (not established):** no physical test with a real pad, Playnite Fullscreen or a training GPU in this build; no run on a real corporate PC; the Windows Game Bar block is opt-in and does not stop the Win+G shortcut; self-signed certificate without SmartScreen reputation; Android pairing on a physical phone not tested. See `docs/RELEASE_NOTES_4.5.0.md`.
## 4.2.0 (release candidate, 2026-11-15; not published until the owner decides)

- **RBG rebrand:** display names and executable/assembly metadata now read "RBG – PaRuX AI & Gaming OS" (Company "RBG"), including the Contracts and Intelligence assemblies; Android shows "RBG – PaRuX" as its in-app title (the launcher label stays short). Technical identifiers (package ids, namespaces, data folders, ports, API routes) are unchanged, so existing installs, pairings and data keep working.
- **Gaming:** on-screen controller keyboard; per-game launch profiles with a UI to edit them; Games home layout fix.
- **Chat:** composer footer controls wrap inside the window at narrow widths.
- **Documentation:** user guides, README refresh and screenshots.
- **Release engineering:** every first-party PE in the MSI and portable packages is signed; split/join tooling (`tools/split-release-asset.ps1`, `tools/join-release-asset.ps1`) for release assets above the 2 GiB GitHub limit, with SHA-256 verification.
- **Fixes:** the Italian first-run text for the no-runtime path no longer shows English "Setup is incomplete"; the UI test harness waits for pane policy before toggling and exempts only pointer-only ScrollBar parts in the accessibility sweep.
- Verification and limits are listed in `docs/RELEASE_NOTES_4.2.0.md`. The signing certificate is self-signed; SmartScreen reputation is not established.

## Layered portable layout (unreleased)

- **Standard Portable and Corporate Lite ZIPs:** the package folder now holds only `PaRuX.exe` (a small launcher, `src/PaRuX.Launcher`) plus `app\` (the application, Core and runtimes), `PaRuXData\`, `docs\` and `launchers\`. The launcher starts `app\PaRuX.exe` with the same arguments, waits and returns its exit code, and ties it to a kill-on-close Job Object. Markers `parux.portable`/`parux.corporate` live in `app\`; data-root detection climbs up to three levels. The builders verify the finished ZIP and fail on any other root entry. Flat packages already extracted, MSI and MSIX are unchanged.

## Integration branch 2026-11-23 (unreleased; not part of any signed release)

- **Integrated PRs:** #8 (Corporate live-memory routing, CPU-only diagnostics), #9 (per-game launch focus and post-launch actions), #12-#16 (Playnite safe switch and pad commands, reversible JSON/AI gameplay mods, Games tools). Conflicts resolved in `KnowledgeService`, `SmartRouterService`, `ManualGameLibraryView` (post-launch status text ported to `ManualGameLibraryView.Launch.cs`) and tests.
- **Build fixes:** `CS0029` in `ManualGameLibraryView` (a lambda parameter named `_` shadowed the discard); `CS0136` in `GameLaunchProfileValidator` (PR #9). The WMC XAML errors were cascades of the C# failure.
- **Knowledge / documents:** new readers for Vector CAN traces (`.asc`, `.blf`: per-ID evidence with file/line positions, J1939 PGN/source address, DM1 trouble codes), Outlook `.msg` (with attachments and declared code pages), Word 97-2003 `.doc` and PowerPoint 97-2003 `.ppt` (live revision, speaker notes); `.eml` attachments are now indexed; `.asc` is accepted only when its header proves a CAN trace (armored PGP keys stay blocked).
- **Document chat:** short identifiers (`ETC7`, `DM1`, hex IDs with the trailing `x`) are exact terms; a file name in a question scopes the search instead of triggering an identifier lookup; only bare-identifier questions are answered without the model; a question naming an indexed file needs one shared content word; passages are fitted to the context window with a density-aware token estimate; tool definitions are no longer sent in document mode; the answer follows the language of the question; DBC cycle/delay attributes carry `ms`. Opt-in local trace: `PARUX_DOCUMENT_CHAT_TRACE=1`.
- **Build scripts:** `-RuntimeTag` is honoured by `build-corporate-lite.ps1` (reviewed llama.cpp pin); `PARUX_VC_REDIST_X64_DIR` lets a build PC without the Visual Studio C++ workload supply the signed VC++ runtime DLLs; the Corporate smoke test now proves ONNX loading with a real embedding/rerank call (Corporate status checks are observational by design).
- **Known limits:** `.pst/.ost` and MF4/MDF are not read; the bundled 0.6B starter model is weak on multi-part and numeric questions; real-device acceptance beyond the runs recorded in `docs/validation/` is still open.

## Unreleased (post-4.0.1, source only)

- Portable Standard now stages a complete SHA-256-locked llama.cpp Vulkan engine/DLL payload while omitting the heavyweight CUDA/uv/media/model assets and optional standalone CLI. The ZIP is inspected and its native files hashed; optional Windows smoke launches the isolated Core and native binary loader.
- Corporate Lite uses a separate CPU-only portable shell. Fixed portable-data-root isolation from existing host Documents/LocalAI; skip the NVIDIA telemetry probe when a portable has no bundled CUDA payload.
- Fixed a hang where a component version probe launched a non-executable file at a user-located path (Windows blocked on a modal "not a valid application" dialog); only real PE images are launched now. Gaming library: End / Page Down on a 2,000-title library now scroll to and focus the far tile reliably. Hardware status again reports `TextUnloadedForGaming` / `TextReloadOnDemandModelPath`.
- Managed engine installs (batch 3, real-app checked on CPU): Avatar install no longer fails on a PC with Visual Studio (the Visual Studio Installer folder is appended to the uv child PATH only); a missing C++ toolchain is a typed, localized `build_tools_required` state; deep data folders get a short PARUX_MANAGED uv cache (portable roots never write outside themselves) or an early typed `data_path_too_long` refusal; sdist build requirements are hash-pinned through `build-constraints.lock.txt`; engine locks are aligned to the torch closure; uv output is read as UTF-8; the Diffusers engine reports a truthful status and has a Settings card. A second Core no longer dies when the gateway port 11435 is held (real bind probe; the gateway still does not fall back to another port). Quarantined-skill reasons are shown, portable installs report `busy`, framework strings follow the app language, the Create setup banner shows only on the Image tab, and Autopilot pending runs load when Settings > Agents opens. CUDA-only paths (Diffusers generation, ExLlamaV3), Avatar video generation, speech/retrieval/uv/LoRA children during a real game and the 2 h soak remain NOT RUN.
- Windows build/inference/performance/8 GB hardware acceptance remains OPEN. **These changes are not part of the signed v4.0.1 release.**

Security hardening (release-note summary). Core now refuses requests whose Host header is not loopback, this PC's machine name, a LAN IP bound on this PC, or a name listed in `PARUX_ALLOWED_HOSTS` or `allowed-hosts.txt`; reverse-proxy users must add their public name to one of those lists, or the proxied requests get 403. Paired devices expire after 90 days idle and 365 days after pairing, and must be paired again. PaRuX-launched llama-server ports (text, retrieval, performance probe and quality runs) now require a per-launch key that is passed only through the child's environment, and the performance probe connects only to the process it launched.

### Security review remediation, round 2 (unreleased; unit-tested, no real-device run)

- **Managed Python installs are hash-locked (SEC-F02):** Cutout, Speech, Avatar, LoRA conversion, 3D, the Diffusers image engine and PyTorch now install only from shipped `--require-hashes` lock files (`managed-locks/`, regenerate with `tools/managed-locks/generate.ps1`); an unpinned requirement set is refused before any process starts. Avatar checkpoints are fetched from a pinned Hugging Face commit and published only when size and SHA-256 match. Installing these engines now needs the locked versions (older, newer or differently resolved packages are replaced on the next install/repair).
- **Archives and downloads fail closed (SEC-F12/F13):** extraction enforces an entry-count limit and a compression-ratio (zip-bomb) limit on top of the byte quota; the Avatar/Ref2VA source archive uses the same extractor (symlink entries, a second top-level folder or an oversized archive are refused); companion files without a pinned SHA-256 are discarded; the companion registry refuses downloadable pickle (.pt/.pth) files; two reviewed llama.cpp digests are pinned in `runtime-digest-pins.json`.
- **Skills default-deny unknown tools (SEC-F14):** a skill that lists a tool PaRuX does not know (for example `bash`, `powershell`, an MCP tool name) is accepted only when every privileged permission is granted.
- **Paired devices and Autopilot (SEC-F04):** a run started from a paired device or browser session is always supervised (held until the desktop owner approves), and approving a run is desktop-owner only; the Android approve action is now refused.
- **Follow-up fixes after review:** restoring a backup keeps a skill that lists an unknown tool (it is quarantined: disabled, with the reason in its status, until every permission is granted) instead of rejecting the whole backup; Autopilot runs waiting for desktop approval are listed in Settings with Approve and Cancel (no typed run id), can be cancelled by the desktop or by the phone that started them, and expire after 24 hours; the Android Approve button is replaced by an "approve on the PaRuX desktop" message plus Cancel run; a managed Python environment built for another Python minor is recreated before a locked install; the Avatar lock now follows LatentSync's own pins (insightface 0.7.3, one onnxruntime, one OpenCV build); source archives skip (and report) symlink and case-colliding entries and promote with rollback; large game ZIPs are no longer refused by the compression-ratio rule; a project folder named like a credential store (for example `D:\dev\Vault`) is accepted as a workspace outside the user profile.
- **Local data and workspaces (SEC-F08/F15):** a state folder outside the user profile is restricted to the current user; a coding workspace root can no longer be a drive root, the whole profile, a system folder, a credential folder or PaRuX's own data.

### Corporate CPU readiness, profile-aware inner pages and GGUF validation (unreleased; Windows validation required)

- Fixed first-run Corporate falsely requiring CUDA/Vulkan and missing its bundled CPU engine: CPU-only runtime status, inventory, diagnostics, Chat role and readiness now agree; startup ignores stale Gaming-only UI preferences and does not mutate hidden storage settings.
- Fixed verification racing the CPU process start and rejecting a healthy component as a configuration change; real streaming still requires healthy local backend and exact local answer. Added bounded CPU cold-start allowance and clearer localized recovery instructions.
- Hide Gaming-only actions requiring AI Chat or inference. Preserve standalone library/installed-mod tools; improve Corporate Settings category-section relevance without hiding compact replacement panels. Disable legacy Corporate floating bubble.
- Prevent obviously invalid renamed `.gguf` files from being imported/selected/launched in Corporate by checking the first four bytes before expensive work. Existing managed import staging remains atomic.
- Added regression contracts and test cases, not executed in this source-only session. No release published.

### UX, performance and Corporate local-AI reliability (unreleased; Windows tests pending)

- Corporate first-run now verifies included CPU Chat directly instead of displaying unrelated automatic runtime installs, Vulkan components or misleading model-download guidance. Optional import/select GGUF opens the local Model Hub with a return route.
- Reused onboarding transfer rows and progress controls during polling to reduce flicker/focus loss. Prevented switching setup during readiness verification.
- Reduced Corporate Model Hub startup work, duplicate refresh, and invisible background timers; stopped Gaming library queries/retries when navigating away. Improved profile-specific settings search.
- Filtered unsupported projectors from Corporate Chat model choice and removed standard runtime health badge that could incorrectly show a missing engine. Recover a missing saved Chat model via the pinned starter with explicit runtime status while preserving explicit per-request model requests.
- Extended source-level and FlaUI test cases. Windows compilation, real CPU inference and signed release remain pending.

### Setup-specific UX and Corporate Chat-first shell (unreleased; Windows validation pending)

- Workspace navigation, deep links, keyboard focus and shortcuts now follow the chosen AI-only/Gaming-only/Both setup. Gaming-only hides AI Chat, media, model hub, history/search, New Chat and Quick Chat bubble; AI-only hides Gaming/Console without removing saved data.
- Corporate gets a minimal Chat + Document search + Settings + Help sidebar. Model Hub remains one step away from Chat or a compact Settings > Models panel; local GGUF import, model selection and optional IT-approved downloads are retained. Removed nonfunctional Corporate Media/voice/coding tools and fixed the setup-picker illusion.
- Settings category lists, search, compact picker and mixed category contents now hide unrelated features. Corporate gets a simple bundled-CPU model panel and local/privacy explanation, and starts no separate coding/binary/desktop agent workers.
- Added source-contract/xUnit/FlaUI coverage for filtered navigation and Corporate entry points. **No Windows build, UI screenshot validation or native CPU inference was performed in the source session.**

- Improved large GGUF local import safety: stage into a non-model temporary file, verify copied size, publish atomically, and clean up on ordinary failures. Added duplicate/no-partial regression assertions; not run on Windows.

### Corporate Lite flexible models (unreleased; Windows build/inference pending)

- The Corporate portable still pre-bundles a CPU `llama.cpp` engine, one starter GGUF and offline embeddings; the build now checks native executable packaging and SHA-256 in the final ZIP. The starter remains a stable fallback when users add models.
- Corporate Model Hub supports importing local GGUF files or models detected in Ollama/LM Studio and assigning an imported model to Chat without reinstalling the CPU runtime. Imported/downloading models share the existing managed library.
- Added a separate IT-approved model-download launcher for Hugging Face **text GGUFs only** while keeping the ordinary launcher offline; arbitrary web, cloud inference, runtime installers, Gaming and media remain disabled. Narrow model HTTP uses the existing enterprise proxy.
- Improved Corporate AI home and startup data root, removed unavailable media controls and unnecessary media refreshes, added xUnit/FlaUI source regression coverage. Windows native/CPU smoke, tests and signed release still pending.

### UX recovery source changes (unreleased; Windows validation pending)

- Condensed the first-run welcome flow around guided setup and readiness; manual components/models/download controls are progressively disclosed with explicit recovery paths. Mode switching is serialized, and Gaming-only setup no longer claims success after a failed service change.
- Model downloads now have real progress bars and larger controls. Model Hub search supports Enter, a responsive compact layout, and defers Advanced-only queries during Simple use. The Media Hugging Face checkpoint form has a narrow-screen-safe layout.
- Regression contracts and FlaUI coverage updated. No Windows build/visual review/inference benchmark has been executed for this source slice.

### Warm reuse, bounded auto-escalation and Gaming library virtualization (unreleased; unit-tested, no real-runtime or 2,000-title measurement yet)

- PERF-003: a ready local text runtime is reused when its configuration matches, auto-escalation to a larger model is bounded, and the previous text model is remembered across a Gaming hard-off and restored afterwards. `tools/soak-core-idle.ps1` measures idle behaviour for the 2 h soak.
- The Gaming library grid is virtualized (`ItemsRepeater` over `GameTileListModel`) so large libraries stay responsive; `tools/generate-synthetic-game-library.ps1` builds synthetic libraries for measurement.
- Release version: one central product version in `Directory.Build.props`, read by the packaging scripts.

## 4.1.0 (beta)

Summary of `git log v4.0.1..v4.1.0` (about 670 commits; counts approximate, by commit prefix). Evidence and limits: `docs/RELEASE_CANDIDATE_4.1.0.md`, `docs/QA_EVIDENCE.md`, `docs/RELEASE_READINESS.md`.

- **Fixes found by real-app testing on the reference PC:** onboarding no longer refuses "Gaming only" while components are being detected; first run keeps Manual setup collapsed; a user-started Model Hub repository check survives navigation; "Return to AI" is reachable from every Gaming section; re-requesting the already loaded text profile no longer restarts the runtime; the health endpoint reports the product version.
- **Documents:** `#folder-name` mentions in chat scope one message to a document folder; folders and files can be dragged onto Document search (files are copied, originals untouched).

- **Training / datasets (about 95 commits):** SFT/DPO/KTO Data Recipes (CSV/JSONL/Parquet to verified JSONL in PaRuX-owned storage), full-dataset SHA-256 binding for Quick Training approval, explicit final GPU consent, recipe builder in Dataset Hub, blocked in Corporate Lite and Gaming hard-off.
- **Media / gallery / create (about 60):** on-demand image and video previews, bounded thumbnail and video-frame cache with link/junction rejection, gallery recovery states for missing/empty/in-progress outputs, safer delete/reveal/open checks, off-UI-thread scanning.
- **Corporate Lite (about 60):** resumable low-memory large-PDF indexing with page-level progress, opt-in OCR in bounded batches, evidence-grounding safety checks for technical answers, paged and searchable document sources, Chat-first shell.
- **Chat / models / Model Hub:** searchable paged installed-model browser with size and measured-speed ordering, local model comparison, explicit shared context for group chat, recovery-snapshot validation for history, manual GGUF choice kept per repository, role auto-assignment after a model download, English base UI language with optional Italian.
- **Gaming:** library sections, per-game status and score, library health from cached titles, input-device identity checks.
- **Onboarding / runtime:** actionable local model-start recovery guidance (EN/IT); Core falls back to a free loopback port when 51123 is reserved.
- **Security (latest commits):** new coding runs default to ask; paired devices cannot enable Internet or self-grant capabilities; restore preserves this PC's pairing/LAN/Internet settings.
- **Portable / packaging:** Standard portable stages the SHA-256-locked llama.cpp Vulkan runtime; Corporate Lite is a separate CPU-only shell; portable data-root isolation.
- **Android:** versionCode 22; model browsing, job polling lifecycle and create-draft retention improvements.
- **Build / tests / docs:** many new xUnit and FlaUI tests, a build fix for source-only commits, QA evidence and benchmark harness fixes (`docs/QA_EVIDENCE.md`, `docs/RELEASE_READINESS.md`).
- **Runtime / UI strings:** all projects retarget from .NET 8 to .NET 10 (net10.0 / net10.0-windows; .NET 8 reached end of support in November 2026, SEC-F07); the UI strings are uniform English/Italian (`loc:T` XAML hook, `T(en,it)` / `UiText.Pick` in code, audit via `tools/audit-ui-italian.ps1`); test-harness hang fixes (bounded process-probe output wait).
- **Known limits (beta):** the MSI is signed with a self-signed certificate (SmartScreen will warn) and its install/upgrade/uninstall was not tested in this cycle; Portable and Corporate zips are unsigned; no clean-machine, physical Android device, TV/multi-monitor, controller-hardware or in-game FPS testing; security findings SEC-F01/F02/F05 are open (`docs/SECURITY_REVIEW.md`); .NET 8 reaches end of support in November 2026. Not all release gates are met: see `docs/RELEASE_READINESS.md`.

## 4.0.1 (signed with the owner's local certificates)

- Patch over 4.0.0 with three product fixes found by live FlaUI verification of setup profiles, "Use for" roles, document skills and secure delete (see commit 4c6eff2), plus new regression coverage (SetupProfilePolicy, RoleProfilePanel, SetupProfileRuntime, DocumentSkillsAndRagWipe).
- Known limits unchanged from 4.0.0 (docs/RELEASE_CANDIDATE_4.0.0.md): MSI lifecycle not run elevated, no physical Android device, Corporate Lite not measured on 8 GB, physical-hardware paths unverified.

## 4.0.0 (release candidate, unsigned, unpublished)

- Major release: Gaming engine (library, torrents, mods/asset studio, suspend/controller policies), Local Knowledge & Search, Corporate Lite portable, Codex-class selective per-hunk coding review, run-time AI/Gaming/Both transitions.
- Verified on Windows 2026-11-06: Server xUnit (chunked), FlaUI Smoke 35/35 and Regression 283/283 (chunked), Android unit tests + lint, MSI/Portable/Corporate Lite/APK built. See docs/RELEASE_CANDIDATE_4.0.0.md for what is NOT verified.

### 2026-11-05 — Coding agent selective hunk transaction foundation (SOURCE WIP)

- Added `CodingSelectiveHunkApplyService`: a one-file, existing-UTF-8-text-only application path for exact approved hunk decisions. Before any mutation it checks explicit approval, the reviewed diff, source/candidate SHA-256, path containment, encoding and size.
- Reuses the existing journaled shadow transaction rather than a separate patch writer: per-project lease, SHA-256 Git-blob preimage, staged replacement, durable backups, final postimage and rollback that preserves unexpected human edits. No commit/push or automatic agent approval.
- Six synthetic filesystem regression sources plus the focused Windows test selection added. **Not compiled/tested in this remote session**. Coding UI per-hunk integration, task receipt admission, real Windows races and full verification are open; this is not L2 DONE or part of a released 3.1.0 build.

### 2026-11-05 — Manual Steam wishlist multi-price checks (SOURCE WIP)

- Added a separate, explicit **Check watched prices once** action in the Games wishlist: runs up to eight opted-in, valid Steam items sequentially through the existing owner-only, consented single-price API and shared rate limiter. Skipped items are reported, and currency/storefront-country/target comparisons remain indicative, not a verified Steam account region.
- Added cancellation of BOTH single and batch quote calls on wishlist dialog closure, blocked conflicting UI actions during a batch, refreshed batch candidates after a user removes an entry, and bounded-scroll dialog layout for small screens. Opening the wishlist never sends price requests. No periodic monitoring, account login, alerts or buying.
- Added pure policy and FlaUI smoke regression sources. Updated local GOS Windows test selection. **Source only; Windows restore/build/xUnit/FlaUI, live Steam and Gaming-race validation NOT RUN.** No v3.1.0 publication.

### 2026-11-05 — L8 local guide Chat handoff with explicit indexed sources (SOURCE WIP)

- Added desktop-owner guide preparation API: real saved manual-game identity, consent, 1–64 enabled and indexed local folders, no implicit all-folder fallback, Gaming hard-off and AI-ready recheck. Added Games Home IT/EN dialog, existing RAG folder picker, and a non-sending handoff to the existing Chat composer with source-scope selection and collision refusal.
- Recovered selective legacy-branch Computer Use UIA/final-lease security guards and native test process capture, without merging obsolete code or the internal telemetry file. Focused xUnit and FlaUI sources authored. **NOT COMPILED/TESTED on Windows; no real game/GPU/RAG runtime acceptance.**

### 2026-11-05 — Metadata-only library imports from Playnite, Heroic and Lutris (SOURCE WIP)

- Users can preview explicit JSON exports and separately opt to retain provider/title/external ID only, up to 1000 entries. Stored records use safe bounded atomic writes, a cross-process lock and individual owner-approved removal; the original vendor files and launcher commands are never touched or retained.
- Saved titles appear in the unified Games catalogue with a non-launchable metadata-only state, IT/EN labels and provider filters. An additional launch-policy guard blocks these providers even if stale input claims an installed state. New Core HTTP and synthetic store/FlaUI tests are authored but not executed.
- **Windows restore/build/FlaUI, real vendor-export compatibility and hardware acceptance remain unverified.** No v3.1.0 release.

### 2026-11-05 — Bind mod ZIP install/remove to verified game EXE (SOURCE WIP)

- Opt-in ZIP mod install now requires the actual local game executable in addition to the owner confirmation, and conservatively checks its Windows process identity before installing, again before publish, and again before SHA-checked removal. A paused/suspended process is still running and blocks. Invalid/linked/system executables and inaccessible same-name processes fail closed.
- The recovery receipt persists the chosen game EXE. Older receipts without a bound game process are visible but cannot authorize deleting an existing ZIP. Added game EXE picker, installed-mod identity display, relaunch-race and OS process probe synthetic regression sources.
- Does not attest every differently named helper process, online state, game engine, or actual mod loader compatibility. Windows build and live OS/process/FlaUI acceptance are NOT RUN.

### 2026-11-05 — Consent-gated ZIP mod folder deployment (SOURCE WIP)

- Opt-in game-independent ZIP mod delivery now supports only an existing folder selected by the owner and independently documented to accept this exact package layout. New-file-only atomic placement, SHA validation, pre-copy recovery receipt, installation inventory and SHA-checked manual removal with changed-file retention; disabled during Gaming and requires the game to be closed.
- Added owner-only endpoints and IT/EN UI in Gaming Home and after mod asset export, focused synthetic regression/security/FlaUI test sources. No game executable, original asset or pre-existing mod files are overwritten; no loaders/anticheat are altered, no universal live reload claim.
- Windows build, xUnit, FlaUI, crash races and actual compatible game-mod-loader testing **NOT RUN**. The feature remains partial/unshipped.

### 2026-11-05 — Cross-game AI asset mod foundation (MAIN SOURCE WIP)

- Added `GameAssetModService`, game-agnostic DTOs, public capability inventory, desktop-owner endpoints and a first-class IT/EN `AI Game Asset Mods` action in Gaming Home. User selects existing PNG texture and safe asset replacement path, local model produces a colour/material variant while retaining original dimensions and transparency, then preview/explicit approval produces a self-contained ZIP with exactly one replacement texture and a PaRuX manifest. No game files or game sessions are edited; game-specific mod loader support and installation remain external/manual.
- Extracted a shared PNG security guard independent of Minecraft. Added synthetic tests for original-file preservation, source/preview/export and ZIP boundaries, path attacks, Gaming hard-off, signed owner routes and FlaUI accessibility.
- Status: SOURCE WIP only. No Windows compilation, real local AI model run, game interoperability/hot reload, installation/rollback or full regression tests done. Minecraft remains an example adapter; actual architecture is cross-game.

### 2026-11-05 — MonoTorrent pinned-version compatibility (SOURCE WIP)

- Updated embedded transfer setup against upstream MonoTorrent `release-v3.0.2` API: immutable engine settings via `EngineSettingsBuilder`, rate properties named `MaximumDownloadRate/MaximumUploadRate`, builder-based runtime updates and `ReadOnlyMemory<byte>` metadata conversion. This addresses identified source-level compiler mismatches; **Windows build/real peer transfer still NOT RUN**.

### 2026-11-05 — UV-aware local character restyling and torrent restart test coverage (SOURCE WIP)

- Existing Minecraft 64×64 Java skin can now be imported and selectively recoloured by a local image-generated material reference; UV maps for Classic/Slim head, torso, arms, legs and outer layers stay in their known positions. User-selected parts only; nonselected pixels and original files untouched. A new desktop-owner restyle endpoint and IT/EN PNG picker/body-part selector connect preview and consent-gated export.
- PNG IHDR preflight rejects oversized/non-PNG inputs before native decoding; added synthetic UV/alpha, owner-route security, recovered-torrent-no-auto-peer and FlaUI accessibility regression sources. Native restart remains opt-in and DPAPI-encrypted.
- **NOT COMPILED/TESTED on Windows**; no claim of actual Minecraft skin activation, rich mod-loader compatibility, peer transfer success, installer safety or shippable release.

### 2026-11-05 — Local AI Minecraft skin drafts + encrypted native torrent restart (SOURCE WIP)

- **Game Asset Studio, first slice:** new local-media-backed Minecraft Java skin draft flow in Quick Resume UI. A bounded owner-only request generates a 64x64 PNG candidate using the existing local image model, previews real PNG pixels, requires a second consent and exports only a new PaRuX-owned file; official game skin import and UV checks remain manual. Cannot claim live skin switching, 3D model edits, general texture patching or fully valid UV generated by diffusion.
- **Torrent:** native v1 multi-file output is packaged as a validated, manually named ZIP; the UI no longer calls it single-file-only. Native pending jobs now write DPAPI-encrypted Windows-user recovery state, including private magnet trackers, and restart visibly **paused**, without automatic peer reconnection or auto-install. HTTP credentials and optional external client jobs are not persisted in this store.
- Synthetic skin and DPAPI regression tests added. **No .NET compile, NuGet restore, real torrent peer session, GPU image generation, Windows/FlaUI test or Minecraft import tested in this cloud session.** Do not release/sign/tag 3.1.0 from this state.

### 2026-11-05 — Torrent source/staging hardening and temporary game mod exit recovery (SOURCE WIP)

- Read local torrent metadata through one bounded file handle; reject duplicate `info` and critical bencode keys; preflight resumed native-torrent stage trees for links before peer writes. New synthetic regression tests, not run.
- Approved temporary game config mods are eligible for automatic restore after the original process exits; new game instances and changed configs block restore and retain original recovery backups. Slow background recovery checks do not run during Gaming. New synthetic service tests, not run.
- Platform build, dependency/API compatibility, peer swarm integration, game pause/resume and full UI regression remain unverified on Windows. No 3.1.0 release.

# Changelog

### 2026-11-05 — Torrent hardening + AI temporary game mods (source WIP)

- Fixed the embedded MonoTorrent/Core dependency-injection and C# accessibility wiring; its GUID-named staging cleanup now bounds recursive traversal and refuses filesystem links. Added synthetic tests; actual peer downloads and Windows build NOT RUN.
- Added an AI-proposed temporary config workflow for paused, PaRuX-managed OFFLINE portable games: UTF-8 .ini/.cfg/.json/.txt, small bounded files, exact Quick Resume PID/start/executable matching, original SHA-256, 5-minute preview, separate human-approved apply, on-disk rollback receipt and explicit restore.
- The local agent has only a consent-gated game_mod_propose tool, not file-write authority. Quick Resume adds AI Mod, Review AI mods, Restore AI mods. Original config text is only returned to the desktop owner and is not exposed to the model by this tool.
- Source-only xUnit, API auth and FlaUI assertions were added, NOT RUN. Temporary mods do NOT yet auto-revert on game exit and often require game restart; online multiplayer, anti-cheat bypass, binary/process memory modification, arbitrary installer execution and multifile torrent publishing are not implemented.

### 2026-11-05 — GOS-07/GOS-13 verified portable ZIP auto-deployment (SOURCE WIP)

- User can explicitly opt in **before** an HTTPS/magnet/.torrent download to auto-deploy one **portable ZIP** when finished. PaRuX requires an independently obtained SHA-256, the eventual .zip file name, an explicit relative non-installer .exe and a game title; no archive-provided scripts, MSI, setup, downloads, executables or games run automatically. Opt-in is OFF by default.
- After normal queue SHA-256 verification, `PortableGameInstallService` re-verifies the source bytes, holds a Windows share lock, preflights bounded ZIP names/count/size/symlinks and exact .exe presence, then uses existing `SafeArchiveExtractor` into an isolated managed partial folder. It commits by directory rename and registers a manual-game entry; failure/cancellation attempts rollback and preserves the original verified archive.
- Download and post-install states are separate, including Pending/Installing/Installed/Interrupted/Failed. IT/EN UI exposes the consent option, title, executable path, status and confirmation; original jobs and unrelated downloads keep existing semantics. Added synthetic ZIP security/rollback tests and a local HTTP-to-install integration test, plus UI assertions. **No build, xUnit, FlaUI, legitimate publisher-trust verification or Windows install performed in this cloud session**.
- This is **not** unattended arbitrary EXE/MSI installation or piracy-source indexing. Multi-file torrents, 7z/RAR, signed installer adapters, launcher/store installers and rollback after a host crash are still NOT IMPLEMENTED.


### 2026-11-05 — GOS-13 integrated BitTorrent in Gaming downloads (source WIP; not Windows-tested)

- Added a pinned **MonoTorrent 3.0.2** MIT library inside PaRuX Server (not an external app) and an `IGameDownloadTransport` implementation for user-provided BTIH magnets and local v1 **single-file** `.torrent` files. The existing owner-authorized queue, Gaming pause/cancellation, SHA-256 publication boundary and non-overwrite semantics are reused. Optional qBittorrent WebUI remains a per-job override; no new source catalogue.
- Added source validation, torrent hash and size checks, isolated stage, peer shutoff at completion, no UPnP/NAT port forwarding, no LAN discovery or continued seeding, and hook for the existing live bandwidth cap. Unsupported multifile/v2 and suspicious files fail closed. No auto installation, executable launch, seeder discovery feed or DRM bypass.
- Added IT/EN source selector, `.torrent` file picker, explicit P2P IP privacy/rights warning, progress bars and active-download-only UI refresh. Owner-only torrent-engine status API and client, synthetic metadata/xUnit and FlaUI assertions, and updated redistributed MIT licence inventory.
- **NOT COMPILED / NOT RUN** in this remote session. NuGet restore, MonoTorrent API correctness, real peer transfer, pause/resume/cancel & cleanup, Gaming hard-off and all Windows FlaUI/physical gates remain open. Not part of any published release.


### 2026-11-05 — L5 manual Steam price quote (WIP, not compiled/tested on Windows)

- Added owner-only POST for an explicitly confirmed, one-shot Steam storefront price. The client reuses Game Discover's existing consent setting, fixed HTTPS host, cookie-free client, bounded response, timeout and request limiter; incoming country is only a requested storefront value, not an authenticated account region.
- Game Discover runtime is now cached by host lifetime rather than request-scoped service provider, so its network lock and rate limiter persist across requests. Price results are discarded when Gaming starts, Discover is disabled, or the saved wishlist item changes during the call.
- Gaming Home wishlist now shows an IT/EN **Check Steam price once** action and a clearly labeled indicative quote/threshold comparison. No scheduled polling, notifications, purchases or account login. New synthetic provider, owner-security and FlaUI regression tests are authored but **NOT RUN**; no real Steam API or device test was performed. The Store appdetails pricing endpoint is undocumented and may change.


### 2026-11-05 — Gaming L5: local Steam wishlist (WIP, not Windows tested)

- Added an offline, versioned local wishlist store with bounded file size, cross-process write lease, atomic replacement, corruption refusal, duplicate validation and explicit opt-out on new items. Separate owner-only Core GET/POST/PUT/DELETE APIs never fetch prices, run timers or touch game files.
- Added shared IT/EN desktop Gaming Home wishlist dialog to save numeric Steam app IDs, target price/currency/store country, enable or disable a stored watch **preference by explicit user confirmation**, and delete entries. No price notifications or actual monitoring are implemented.
- New synthetic `LocalWishlistStoreTests` and owner-route security cases are **authored-not-run**. The new WinUI screen, Server/App/Contracts builds, Windows release gates and gamepad accessibility remain **NOT VERIFIED**. Do not infer readiness for 3.1.0.


### 2026-11-05 — Source merged on main; Windows validation outstanding

PRs #1–#5 were squash-merged onto `main` on 2026-11-05. New code remains **Authored-not-compiled** in this remote session and all new tests remain **Authored-not-run**; neither integration nor publication of release 3.1.0 is claimed.

- **L2 PR #1:** strict same-file Git parser rejects unsupported/unknown metadata, zero-hunk sections and repeated headers, with SHA-256 in-memory preview; Auto requires OS and all mutation tools confined. No live executor/UI or tests run.
- **L3 PR #2:** owner-only two-model Arena Core POST/GET, typed client/DTO, IT/EN statuses, strict model names and 4,000-character prompt cap; added small Advanced Chat Compare button and side-by-side modal with manual refresh/cancel, plus authored-not-run FlaUI Smoke visibility test. No routing/chatbubble redesign or Windows/hardware verification; media free-VRAM presets remain estimates.
- **L8 PR #3:** selected local game guides must match separately verified indexed-source IDs (empty/unknown scopes rejected), and unknown Gaming telemetry blocks GPU admission; no live Chat/OS integration or tests run.
- **L6/L7 PR #4:** per-game suspend proposals with anti-cheat exclusions and monotonic continuity tracking (focus/battery/thermal; reset on changed process, rule edits or missing samples), controller diagnostic/remap previews and a typed consent-gated, PaRuX-owned undo plan; tests authored-not-run; **Needs physical HW**.
- **L4/L5/L9 PR #5:** bounded export previews with desktop-owner-only/Gaming-blocked Core endpoint, shared DTO, authenticated client and bilingual Gaming Home preview dialog; default-off wishlist and public price parser requiring matching store/product/currency/country/freshness; offline license/IT-EN audit scripts. **All new source/tests authored-not-compiled/not-run**. No actual games imported, public API fetching, persisted monitoring, region proof or notifications.
- **Docs PR #6:** reconcile roadmap, README and handoff to the merged source, preserving Windows build, targeted xUnit, full solo FlaUI regression and physical checks as release gates.


### 2026-11-05 - Gaming home: hero, filter rail, save restore and launch-helper UI, IGDB covers, Quick Resume status

- **Games home:** hero for the last played startable game (Play still goes through the launch consent), filter rail with counts (all, favourites, recently played, installed / not installed, store, genre), keyboard / D-pad / bumper movement between tiles, stable AutomationIds. EA app / Battle.net / Ubisoft / Xbox titles are labelled "unverified" (read-only discovery, not yet checked on a real install: **NEEDS PHYSICAL HW**).
- **Game details:** per-game save backup + **restore** (preview, confirmation, automatic pre-restore copy, SHA-256 re-check, plain-language refusals) and per-game **launch helpers** (off by default, .exe only, confirmed, never during Gaming).
- **Covers:** optional **IGDB** source with the user's own Twitch credentials (DPAPI, never in settings); per-game cover override unchanged. IGDB parsing is tested with synthetic JSON only, **not against the live API**.
- **Quick Resume:** status line on the Games home and the start-up recovery results (resumed / failed) in its panel.
- Tests: new xUnit (home rules, restore/hook wording, IGDB parsing) and FlaUI `GamingHomeCompetitiveUiTests` (isolated data root, synthetic games).

### 2026-11-04 — Virtual controller: guided activation, verified HidHide binding, per-game profiles, hot-plug
