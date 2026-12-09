# PaRuX execution plan

**This is the only plan.** Every other status, gap, readiness or test-plan document in `docs/` is reference material or
history; when it disagrees with this file, this file wins. Truth order: current code, current tests, real runtime
evidence, this plan, historical documents. Rules for working on it: [CLAUDE.md](CLAUDE.md). Latest session state and
evidence per commit: [HANDOFF.md](HANDOFF.md).

Item status words: **DONE** (implemented, tested, and proven on real hardware where hardware matters), **PARTIAL**
(code exists, something listed is missing), **MISSING** (not implemented), **BLOCKED-EXTERNAL** (needs something PaRuX
cannot provide), **NOT RUN** (a check that was never executed). A mock, simulator, skipped test or compile-only change
is never DONE. GitHub Actions remains disabled: validation is local (`tools\validation-runs\verify-main-local.ps1`).

## Current status

**PARTIAL — software gaps listed below; PHYSICAL_PC_ACCEPTANCE_REQUIRED for the owner-only checks**

- **Published:** `v5.0.0` (2026-12-08), tag on `24aaa1fe`: signed MSI, signed update manifest, signed APK, Windows SBOM.
  Every gate passed on that exact commit (numbers in HANDOFF.md); the release notes list every owner-only check as NOT
  RUN. Corporate Lite (3.5 GB ZIP) passed acceptance but is not a GitHub asset (over the 2 GB limit).
- **Reference PC:** Windows 11 Home, RTX 5080 16 GB (USB4 eGPU) + Radeon 780M, 26 GB RAM, Stadia pad, Playnite.
  No Hyper-V/Sandbox, no Android phone or emulator attached.

The work is split into four lists. Each item appears in exactly one of them.

## 1. Implemented and verified on the reference PC

Real evidence through the real app (Windows UI Automation or FlaUI) unless stated. Commits and numbers are in HANDOFF.md.

| Area | What was proven |
|---|---|
| Chat (home workspace) | Local chat on Qwen3.8-27B and Qwen3.5-4B; chat with documents 7/7; exact local arithmetic; verified on the owner's real data |
| First run | Auto-setup picks a chat model that fits the PC (27B on 16 GB), verifies local chat in 3 s; a stale "ready" is withdrawn |
| Model advice | Per-PC quantisation from a repository's real file listing; an installed small helper never displaces a far better download |
| Create: image, edit, background removal, video, music, speech, image-to-3D | Each generated through the live UI on the owner's data (image 92 s, edit 50 s, cutout 17 s, video 5 s 720p in 340 s, music 30 s in 91 s, speech 77 s, GLB in 26 s) |
| Media resource handling | Light offload ranks with full fits; ComfyUI unloads idle models after 10 min; a sleeping text server counts as idle; a media job cancels idle tuning |
| Performance tuning | Automatic tuning runs only when idle, measures without the chat model resident, yields to the user |
| Coding agent | A real coding task through the UI: read, fix, sandboxed verify, apply (2 m 21 s, 27B) |
| Goal-driven automation (3D-print example) | Real scheduled run: sourced ideas, 9 of 10 STL files, nothing published |
| STL from Chat | One real run produced a correct 4-compartment box with preview |
| Controllers | Real HID pad: detect, live view, 20-step guided mapping, Xbox shim; Stadia bindings stored |
| Playnite | Read-only probe of a library copy: detection, Fullscreen, theme, 19 importable games |
| Corporate Lite | Offline chat/RAG, Unicode path, read-only data root, low-memory notice, hard-kill recovery; bound to the exact ZIP SHA-256 and source commit (5.0.0) |
| GPU benchmark | Cold load 6.2 s, warm 0.25 s, 66/66 layers, 51.5 tok/s, Game Mode hard-off |
| Gates (per commit, see HANDOFF) | Server xUnit ~20,000 tests, FlaUI ~335 tests, critical branch coverage ≥ 90 %, AppContainer smoke, audits, SBOM, Android tests/lint/16 KiB |

## 2. Implemented, only real testing is missing (NOT RUN)

The code exists and its automated tests pass; the real check needs the owner, hardware or a machine this PC is not.

| Check | Why it is not run | How to run it |
|---|---|---|
| Gaming FPS with and without PaRuX (< 2 % regression) | Installed games carry third-party crack files; Claude does not launch them | Owner starts a game; capture by PID, then compare receipt-bound pairs with the evaluator. Review p95/p99 and maximum present intervals separately from the exclusive 2% average-FPS gate |
| MSI install, upgrade from 4.10.0, downgrade block, repair, uninstall | Needs UAC consent | Owner runs the signed MSI; `scripts/test-msi.ps1` |
| Android app on a physical phone, pairing, phone-driven automation (PRX-AUTO-005), Internet tunnel | No phone attached | Install the signed APK, pair from Settings |
| Clean PC and managed corporate PC (AppLocker/EDR, 8 GB profile) | No such machine | Corporate Lite ZIP on that PC, `tests/corporate/measure-corporate-lite.ps1` |
| TV, HDR/VRR switching, display modes on a TV | No TV attached | Console mode on the TV |
| Playnite chosen-TV startup and hot-plug | Native Windows watcher, Playnite placement and controller behavior NOT RUN | Use the passive `tools/validation-runs/watch-playnite-tv-connection.ps1 -ConfiguredForTest` on native Windows after setup, with PaRuX open, Playnite closed and the selected TV detached; attach it when armed. Separately verify chosen-TV startup, no focus/switch during an active session, and unchanged controller access and return |
| Native WinUI DPI matrix (BIC-06) | Owned-window DPI and bounds gate exists; native DPI remains NOT RUN | At each OS display scale (100/125/150 %), set `PARUX_BIC06_EXPECTED_DPI_SCALE` to that value and run `NavigationLayoutReachabilityTests` in the isolated native UI harness; an emulated or mismatched window is not acceptance |
| Stadia pad Guide hold / tap | Physical press | Hold Guide: Playnite Fullscreen; tap: pause/resume |
| eGPU hot-unplug, sleep/resume | Physical action | Unplug/resume during a chat and a media job |
| Network observation with no sensitive payload capture | Native owner-operated capture NOT RUN; the generator does not capture | Run `tools/validation-runs/prepare-packet-capture.ps1` for preflight; use a same-component positive control and document unobserved paths (BIC-15) |
| NPU / Windows ML provider | No supported NPU | — (BLOCKED-EXTERNAL on this PC) |
| Same-hardware competitor comparison for each performance claim | Competitors not installed side by side; wrapper capability accounting tested with synthetic services only | Run `scripts/benchmark-local-ai-competitors.ps1` on approved real providers; use the current numeric loopback Core URL for the PaRuX credential, preserve diagnostic/unsupported/inconclusive distinctions and record parity evidence |
| Ollama clients on the current PaRuX build (BIC-05) | Upstream Python 0.6.5 and JavaScript 0.6.4 SDKs passed catalog, process list, model selection, 400/404 and provider-scope checks against isolated Linux Core; real inference and Windows remain NOT RUN | Python: `tools/validation-runs/verify-ollama-python-client.py` with its exact wheel. JavaScript: in `tools/validation-runs/ollama-js-client`, use Node 22+ and `npm ci --ignore-scripts --no-audit --no-fund`, then `node verify.mjs --host <Core loopback URL>`. Give the probes a short-lived provider-only key in `PARUX_OLLAMA_ACCEPTANCE_BEARER` and revoke it after the run. Append `--live-chat` only for an authorized local model; JavaScript exercises complete streaming and active client cancellation. |
| Listening checks | Human ears | Speech pronunciation; music peak reached 0.0 dB (possible clipping) |
| Sleeping llama-server path live | The 27B profile exits after 10 idle minutes instead of sleeping | Edit after a 4B-only chat has slept |
| Dataset Hub, local document recipe | Native WinUI file picker, review and save NOT RUN | Select a synthetic PDF and DOCX locally, close a preview without writing, save reviewed rows to the managed area, verify its digest and continued-pretraining selection, and confirm no training job starts. Repeat with a truncated file and a change after preview |
| Built-in image-to-3D result envelope | Native Windows exporter, viewport and refusal path NOT RUN | Generate a local textured GLB on an approved runtime and open the exact bounded result in the viewport. In an isolated test run, verify refusal of an incomplete or oversized result and cleanup without publishing a preview |
| Normal Chat, single character reference | Native WinUI/ComfyUI reference rendering NOT RUN | Attach one synthetic reference and pin it with the plain-language command; verify refusal without an attachment or when an existing reference would be replaced. Request two distinct scenes, reopen/retry in this chat, clear or fork and verify no reuse |
| Normal Chat, single character clip | Native local image-to-video generation and identity continuity NOT RUN | After pinning a synthetic character, render a fresh scene, animate that exact scene, retry after a failed job and verify fork isolation |
| Normal Chat, ordered character storyboard | Native WinUI/RTX render and clip provenance NOT RUN | Start the first board, add two scenes and reorder them from normal Chat, verify the existing media is kept, revise one prompt in normal Chat and regenerate only that scene, then reopen the same chat and verify clip order and fork isolation |
| Normal Chat, undo the last scene removal | Native WinUI, reopening and attached media preview NOT RUN | Remove a revised scene and undo before another scene edit; check exact slot, revision and attached media after reopen. Repeat following a new edit or in a fork and verify refusal |
| Normal Chat, bounded sequential story render | Native WinUI/RTX, Stop and Gaming handoff NOT RUN for this command | Render missing scenes in order, verify preserved clips on repeat, and interrupt one run before rerendering only missing work |
| Normal Chat, local story montage | Native Windows file picker, FFmpeg output, playback and cancellation NOT RUN | Provision the exact verified Windows x64 wheel in Chat, render and animate two numbered scenes with ordinary messages, check their clips, then reorder and export a silent MP4 from normal Chat. Verify an unpinned fork does not start generic media work, and check Stop and corrupt-clip refusal |
| Normal Chat, narrated story montage | Native Windows encoder, visible App command, ordered audio and playback NOT RUN | Attach a local WAV to an existing scene, leave another scene without audio, run `/character story assemble-narrated` and inspect/play the result. Check scene order, silence, overlong narration refusal and Stop; separately verify the silent export still works |
| Printable STL topology and explicit revisions | Native WinUI and real material tolerances NOT RUN | Generate the cable clip and phone stand from Chat and inspect parts/dimensions/base. Follow up on the immediately preceding STL with a height change to a precise millimetre value or an explicitly centered bore; verify a positionless request asks rather than guessing |
| Interactive Chat preview controls (STL, image crop, MP4) | Native pointer, touch, keyboard, WIC and MediaPlayer/encoder NOT RUN | Provision a fresh local fixture with `tools/validation-runs/provision-real-ui-env.ps1`; opt-in real UI harness launches each run with a separate data/state root. From the same Chat, rotate and pan the STL, use the keyboard pan controls, and pick a hole center in the shifted top view; open a self-contained GLB and pan without changing its orientation; separately scale it to 150%, review the changed bounds, toggle original/proposed at fixed zoom and pan, change a setting to revoke the preview, then recheck and save a new copy; crop an exact image patch, using the keyboard to refine the dragged pixel values without retaining an invalid previous selection; on an installed local inpaint model, edit only a second selected rectangle and review before save; repeat with an oval and a concave freehand outline near a corner, and verify pixels outside the exact mask are unchanged; seek, mark and adjust the in/out seconds with the keyboard (including a decimal comma), then save a separate MP4 clip. Repeat with an explicitly picked local MP4, verify its source is never attached or sent, and verify switching chats disables saving. Confirm invalid marks cannot replay or save the previous selection, and confirm unchanged originals, cancellation and ownership boundaries |
| Verified Model Hub and onboarding plans (BIC-16) | Native WinUI, live publisher weights and runtime identity NOT RUN | Review a pinned multi-file plan, verify mixed existing/downloaded files together, test Stop before and after queue admission, and confirm the no-download path only for the exact installed set |
| Candidate download publisher pin (BIC-16) | Live approved download and native Model Hub NOT RUN | Confirm an official candidate exposes exact publisher SHA-256 and length before transfer, refuses contradictory metadata, and does not reuse differently verified old bytes |
| Paired Android GGUF review (BIC-16) | Desktop owner grant and Android review are implemented; paired hardware and real publisher weights NOT RUN | On a previously paired LAN Operator, grant one transfer from Desktop, review exact source/size/hash/licence on Android, confirm once, then check revocation, expired offer and uncertain receipt with no duplicate transfer |
| Model Hub Trending (BIC-16) | Hugging Face live listing checked off the reference PC; native UI NOT RUN | Refresh with Internet allowed on the reference PC, select Trending, check standard-lane filtering and layout |
| Model Hub on-demand verified speed (BIC-16) | Actual WinUI control and reference-PC measurement NOT RUN | Check an installed eligible file with existing evidence, verify both dates, then refresh/switch tabs and observe invalidation |
| Model Hub measured shortlist (BIC-16) | Native WinUI and physical comparable cohort NOT RUN | Select an installed eligible challenger, verify historical shortlist versus the attested incumbent and a visible NoWinner when proof is absent, stale or tied |
| Model Hub exact paired speed (BIC-16) | Native compare card and reference-PC measurements NOT RUN | Compare an exact candidate and incumbent with eligible evidence, verify both measurement dates and verification time, then repeat with changed or missing evidence and confirm no speed order |
| Model Hub exact local Use (BIC-16) | Real WinUI selection and stale inventory NOT RUN | Compare multiple local variants from one repository; verify Use never substitutes a file |
| Media assistant idle release | The shared ComfyUI idle timer releases the dedicated 4B assistant independently of cache errors and ignores late lease callbacks so a previous job cannot re-arm it after a newer lease notification, preserves partial evidence, and stops before assistant cleanup if Gaming starts or the timer is cancelled; background cache eviction sends a request only to the attested PaRuX-managed media process. Native peer attestation and VRAM measurement NOT RUN | Run the passive `tools/validation-runs/watch-media-assistant-idle.ps1 -BootstrapPath <local-Core-bootstrap> -ConfiguredForTest` on native Windows with NVIDIA. After ARMED, run one local image job with no other GPU work and keep PaRuX idle. Separately confirm normal Chat reloads on demand |
| Local image calibration (BIC-16) | Job-specific output ownership is covered by managed tests; real CUDA calibration is NOT RUN | On an approved Windows GPU, configure the local ComfyUI copy, model root and exact workflow for `ComfyRealCalibrationRun` and run only that filter. Confirm cold-to-first-output and warm receipt paths differ by job; attempt no automatic runtime replacement. Missing pilot configuration is reported as NOT RUN |
| Create guided image/edit/video discovery | Explicit refresh and exact consent are implemented; public Hub listing and bounded NVFP4 header smoke passed off the reference PC, native WinUI and RTX 5080 media output NOT RUN | Refresh the public catalogue, inspect date and fit, approve the exact offer and generate one image and one video; check that a changed offer requires fresh confirmation |
| Guided standard media assistant | Exact standard selection and publisher hash/size admission are implemented; live install and resident model verification NOT RUN | Use a clean workspace and an existing legacy workspace, verify the standard model path/digest, confirm the old uncensored variant is not reused, then run a media job |
| Guided checkpoint/music SHA-256 placement | Byte verification and conflict preservation are covered locally; actual ComfyUI install and generation NOT RUN | Run setup with a verified current checkpoint in a clean local workspace; verify media output and staging disk headroom |
| Goal automation private draft revision and recent evidence | Native owner UI and live sources NOT RUN | Revise only the private goal against the same approved public scope, verify the revision starts disabled and unshared, then draft from eligible dated sources and confirm no-model NoEvidence for pages stale at draft start or without a date |
| Goal automation Stop / Gaming pause / interrupted-run recovery (PRX-AUTO-003) live | Not yet driven through the UI | Stop a scheduled run, start a game during one |

## 3. Partially implemented (code exists, something is missing)

| Item | What is missing |
|---|---|
| Goal-driven automation (PRX-AUTO-001…004) | Private draft goals can be revised with reconfirmed scope, and new scheduled drafts use declared publications within the 30 days ending when each draft starts, not when a page was fetched. Typographic copies of a passage do not get separate selectable citations; the original quote and meaningful signs are preserved. Contradictory or malformed local-model envelopes do not produce evidence; the generic editor revises step cards and earlier-step dependencies without JSON, with adjacent moves that preserve the same dependency targets and refuse an invalid order before changing the draft; optional local social drafts include hook, text, call-to-action, citations and uncertainty without publishing. Only explicit printing/STL goals can start printable design, and a supported text-only instruction prevents it. Desktop and sharing-authorized Android identify missing printable files without suppressing the text draft, even when nothing was produced. For printable ideas, only complete STL/preview pairs are attached; name collisions preserve existing files, and an explicit Stop during design or known pre-publication rejection discards only the new pairs from that attempt. A local design deadline keeps earlier complete pairs; ambiguous save I/O leaves files intact rather than risking a saved draft. A confirmed replacement may retire only pairs referenced by the previous receipt, not other files in the workspace. Scheduled local evidence selection, synthesis and printable design rank the installed pool under Standard, Reasoning and Coding respectively, with the same high-quality profile and no forced file or external provider. Draft receipts show the requested and resolved extraction/synthesis roles and the successful design route for each complete STL/preview pair on Desktop and sharing-authorized Android. A deterministic template is labeled as using no model, and phone receipts never include STL paths. Existing drafts without trace remain valid. The Android Goal Mode screen cancels its own pending work and clears results when the paired PC changes. It rechecks the persisted credential before sending the second mutation or accepting a response; a current access-denial response clears the private results instead of retaining them. Native editor, physical Android and live per-step selection with exact model-file evidence remain open |
| STL from Chat | Final topology and deterministic height/vertical-bore revisions are enforced from the selected STL or unambiguous immediate same-chat result. A precise requested height is checked against the realized binary STL dimensions, keeps XY and the flat base, and refuses compression below the original geometry. An explicit edit refuses ambiguous or interrupted STL messages; revisions of outputs with a saved file receipt recheck the original local SHA-256 before sending only the recipe to Core. Explicit XY offsets are measured from the STL bounding box center, and an immediate clarification keeps the exact prior STL in that chat. Explicit dimensioned cable-clip and tilted phone-stand templates route from normal Chat into topology-checked local geometry without overriding free-form requests. Real model choice for unrestricted clip and stand prompts, broader free-position edits and native UI evidence remain open |
| Model choice | Interactive Smart Router ranking still reads legacy per-path benchmark averages, separately from the verified Model Hub comparison. Bind runtime ranking to exact current evidence without a foreground full-model hash. The explicit measured shortlist can review up to two exact challengers against the same incumbent. Trending binds each measured challenger to the exact observed publisher repository, revision, path, SHA-256 and size; any mismatch yields NoWinner. A future benchmark timestamp or a clock rollback during verification also yields NoWinner without speed rows. New performance runs reject inconsistent timing tuples instead of letting the later frame overwrite the measurement. A single-model measured-speed read chooses the latest matching attempt in its final locked observation, and never falls back past a committed failure. An accepted matching evaluation terminal update clears only that candidate’s displayed speed and cancels its pending read; the owner can explicitly recheck. Validate on real measurements; no estimated result is presented as measured; Settings and Model Hub text recommendations use dated discovery-backed fit estimates instead of fixed online GGUF cards; guided download review refuses missing or ambiguous quantization-and-size matches. Onboarding offers a metadata-only refresh and local-first setup admits dated publisher-pinned Standard GGUFs, never offline seed downloads; discovery and the verified download plan accept the current Hugging Face LFS SHA-256 field and refuse contradictory metadata. Automatic setup requires an unambiguous fit-and-quality-floor quantization and size rather than a silent substitute. Equal-fit public candidates are ordered by publisher trending membership, actual last modification and download count, separate from measured speed/quality. New maintenance proposals require rows from the exact successful refresh; Trending, recency and downloads only break ties after fit and never stand in for local tests. Cached rows remain available for review. Retained candidates keep their own publisher observation time at the licence review and transfer gates; refreshing another repository cannot renew that evidence. Native Settings, Model Hub, first-use workflow and runtime proof remain open |
| Recurring character in normal Chat | Verify local identity continuity across scenes; support multiple explicitly selected references or optional Character Studio conditioning only within the originating chat |
| Interactive media previews in normal Chat | Retain same-chat ownership and original files. STL: editable generated models open a bounded offline viewport with drag rotation, keyboard sliders, zoom, bounded pointer/keyboard pan, top view and existing revision actions. New generated STLs with a matching byte receipt let the user pick a hole center in top view and review the resulting coordinates before applying the existing validated edit. An explicit local GLB picker in Chat supports rotation, zoom and pan of bounded self-contained geometry only, without attaching or sending it; Settings also uses the local geometry viewer instead of downloading a WebView component; simple self-contained GLBs can preview explicit model orientation and proportional resizing from 25% to 400%, compare the previous and proposed bounds and switch visually between both at the same camera and scale. Editing the settings discards the old preview and revokes save until rechecked. Save a separate same-chat copy after verifying world vertices and topology while preserving binary assets; textured material preview and general mesh editing remain open; images: drag a local PNG/JPEG rectangle in the Chat viewer, refine or select it by exact pixel coordinates from the keyboard, and save the exact pixel region as a separate same-chat crop; invalid values immediately disable both crop and local edit; a confirmed rectangular, oval or bounded freehand outline uses the installed local inpaint route and keeps decoded pixels outside the selected shape from the original, then asks before saving a separate copy; native pointer/inpaint acceptance remains open; video: generated local MP4 previews can be scrubbed and marked in/out, and their visible start/end values can be adjusted to milliseconds with either a decimal point or comma. Invalid edits revoke the previous selection rather than silently exporting it. Play the selected interval without modifying the source. Explicitly save a bounded reviewed interval as a separate locally encoded MP4, with source unchanged and rendered duration checked before adding the copy. An explicit local-file picker routes ordinary MP4s through the same viewer and bounded copy export without attaching or sending the source. Native picker/encode/seek and scene edits remain open. Verify direct review, explicit save, cancellation and ownership in native Windows with mouse, touch and keyboard. No implicit upload |
| Same-chat character stories | Ordered editable scenes, explicit image/video generation and durable exact clip provenance are implemented. The exact normal-Chat undo command restores the last removed scene before another scene edit, keeping its prior position and revision-specific media without copying files. Exact English/Italian messages can pin the first attached reference and show, render numbered images or clips, check, or export the same storyboard without a slash command. Explicit scene requests in an unpinned chat are refused locally instead of falling back to an unrelated image or video job. An exact English/Italian normal-Chat command starts the first board without replacing an active one; explicit replacement also waits for any scene job. Normal Chat can append or revise a scene from a title, still prompt and motion prompt, or move or remove a numbered scene on that board without deleting media. A title-only edit keeps the scene revision; a changed prompt needs a new render. These writes are bound to its scope and refuse to run while a scene job is active. Explicit sequential rendering fills up to three missing scenes per request and preserves verified clips; silent local assembly requires the verified offline encoder. Explicit local WAV attaches to the exact scene revision. Narrated export is separate from unchanged silent export, with a bounded PCM timeline aligned to the verified clip frame count and one final audio encode. Generated narration, durable whole-story orchestration and native evidence remain open |
| Media catalogue | Create image/edit/video uses eligible discovered offers, and the catalogue reads rows and refresh dates as one snapshot; guided first-run setup does not count an installed non-Standard or oversized checkpoint as ready; the companion inventory, readiness receipt and download start are bound to its planned checkpoint, without silently switching an existing active model; the legacy main-checkpoint placement uses its own staging file and will restore a managed source on a naming collision or preserve it for explicit recovery without reporting a different file as installed; new offers, guided image/edit/video downloads and notices require a row observed in that batch with an immutable revision and a publisher SHA-256, while retained or offline rows remain visible without download actions; the merged catalogue suppresses conflicting discovered names and source paths instead of implicitly picking one; exact standalone publisher search remains available; and verifies installed pinned companions through an explicit local-only action; live media selection does not use basename-only history or launch-tuning results to order models; ComfyUI launch calibration now measures cold latency through the first output and rejects incomplete, wrong-seed or invalid measurements before comparison; legacy startup-blind results are not reused for launch. Calibration submits the inspected loader-relative checkpoint name (including subfolders), rejects ambiguous local basename choices, and requires one matching runtime option instead of accepting an unrelated same-basename path. Calibration prepares its output directories before touching resident GPU workloads, refuses a missing configured GPU lease, and releases a lease on cancellation or setup failure. Calibration also retains a local change witness of its selected graph and checkpoint/companion file locations, sizes and write times; observed drift abandons the race rather than comparing or storing mismatched results. A served ComfyUI runtime update compares only two fresh measurements with matching hardware, target observation, graph and launch arguments. Missing or unsuitable results defer the update instead of enabling a new build on smoke alone. An explicitly checked, one-run desktop option records full SHA-256 and length for the selected checkpoint and companions with shared-read handles and a graph digest; it does not run on automatic tuning or prove that the native loader opened those bytes. The live calibration status keeps the terminal outcome visible after releasing the run gate, and a duplicate manual start neither cancels nor overwrites the active run. An exact cross-model timing producer and reader remain open; public discovery signals remain distinct from runtime speed or quality; a completed image/edit/inpaint/variation job reports a validated primary loader basename at final submission, after graph and companion rewrites, without treating it as a file digest or benchmark identity; Create does not substitute the artifact filename when that loader cannot be attributed; bounded header inspection rejects ranges that do not match both requested positions and the published file size; the repository tree must stay within the pinned revision and finish within the page limit, and contradictory file hashes are refused; publisher requests require an exact repository revision and a validated relative file path; Music and background removal add fresh review of the exact supported ACE-Step 1.5 AIO and CPU BiRefNet-lite ONNX publisher files. Background-removal setup blocks replacement of an existing unverified ONNX entry, and even a verified transfer cannot overwrite a file that appears during the download. Music setup and generation refuse a present but wrong-sized or non-local checkpoint without removing it; size-only inventory is not a SHA-256 claim. Music output is bound to the current job’s FLAC save node and run-specific filename; local admission rejects unowned or linked results and bounded reading checks the FLAC header. Voice and depth child startup disable implicit Hub credentials and telemetry, and dependency probes use the local cache only. The depth worker resolves the pinned existing local Hub snapshot only; neither its probe nor inference downloads model assets, even with Internet on. The status probe reports layout presence, not identity. Inference uses only exact config, processor and safetensors bytes copied and checked into a private disposable job directory before loading; an unrecognized cache link is refused. Only the managed Venv is admitted and the launcher preserves explicit argument boundaries. Text-to-3D performs a read-only identity check before starting reference-image generation; inference checks again when staging the private inputs. Explicit 3D Python/runtime setup is separate and each acquisition or process start belongs to the original Internet-enabled period. Image-to-3D distinguishes a worker deadline from Gaming and a cancelled caller, and attempts to remove its per-run temporary folder even when input staging is interrupted. The source is bounded before staging, dimensions are checked again before the worker decodes pixels, and the worker script stays in the same private per-run folder. A built-in image-to-3D result must fit the shared 16 MiB preview limit and have an exact GLB 2.0 envelope with an embedded binary buffer and no external buffer or image references before it can enter the app. The depth-to-mesh grid checks raster shape and finite samples, then uses vectorized CPU operations that preserve every vertex, UV and triangle byte in synthetic comparisons. Create describes the image route as an open textured depth relief, not a closed printable solid; Settings distinguishes the dependency import probe and CUDA visibility from verified model readiness. This is geometry-build evidence, not inference, export, native viewport or printability proof. Explicit speech package setup belongs to the original Internet-enabled period; a revoked setup cannot restart when Internet is switched on again. Resident and one-shot STT use only the exact existing Parakeet compatibility revision in cache; no model download is implicit and missing files refuse before inference. Layout detection is not integrity proof. The speech launcher passes explicit arguments, and STT chooses CPU when CUDA is not present; native accuracy and speed are unverified. Resident, one-shot and streaming TTS use offline Hub mode, and English refuses a missing managed phonemizer instead of letting the library download it. Both synthesis routes admit named presets, not paths; the legacy bounded preset blend remains usable. Missing local speech assets have a stable streaming error. Owned speech scripts are atomically published and unchanged source is not rewritten. Actual captures, native process/file sharing, and synthesis are still open. Pinned component downloads own their staging file, refuse a newly occupied destination, and do not publish on late cancellation; existing managed replacement is explicit. The avatar worker checks both pinned local checkpoint sizes and digests before loading and keeps the read handles during inference. Native file-sharing, extra avatar dependencies, verified voice/depth acquisition plans (evaluate the [native NeMo-Speech.cpp Windows runtime](https://github.com/NVIDIA/NeMo-Speech.cpp/releases) and [publisher's standalone Parakeet GGUF](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3) before enabling a new path), assistant/legacy paths and native media proof remain open |
| Video | Start-image jobs require a compatible selected graph before queue/GPU admission. Create bounds local image intake by the same Core byte limit, and discovery refuses unpaired Wan A14B offers. Completed managed runs report only the final submitted checkpoint filenames when all clips agree, including both Wan A14B experts; recovery without submitted-loader evidence remains unattributed. Native I2V, Wan 2.2 14B beyond 640x352x17, and S2V remain unverified; the resident Diffusers image benchmark guards worker exit and GPU admission. A verified supported Diffusers video pipeline and production wiring are still missing (BIC-13) |
| Tokens and code intelligence | Plain-text vLLM render counts are optional on loopback and shown in Chat route details when available; completed external streams can also show the provider-reported input/output usage without estimating, and opted-in vLLM asks for a usage frame; a clean EOF needs a valid text finish reason to confirm that accounting; local MiniLM embedding usage now counts the exact IDs passed to inference (with special tokens and the applied cap), and Ollama embed omits unknown durations; exact tool/MCP and other non-llama chat counts remain open (BIC-11); C# Roslyn member projection is expanded and both verified incremental write paths are checked against the scan fingerprints. The desktop Roslyn inventory propagates cancellation and prunes redirected directory entries and linked C# sources, with a second ordinary-path check before reading. Native NTFS checks and multi-language AST/LSP remain open (BIC-10) |
| Model promotion | The text quality runner rejects duplicate JSON fields, unusable UTF-8/Unicode, inconsistent reported model, role or choice index, and tool calls in a text-only answer. A malformed final runtime response is a failed run, not completed, while an ordinary wrong answer remains scored. Validate on the pinned native runtimes; historical rows are not re-certified. Coding/reasoning/tool-use quality suite remains open (BIC-16, BIC-03) |
| Corporate access and audit | Authenticated desktop role changes record a pseudonymous transition after a durable save. An explicit owner integrity review returns the bounded rows from the same observation, and ordinary refresh remains unverified. The authenticated HTTP audit records pairing administration, device revocation, local connector grants/revocation and skill permission outcomes. It does not record pairing codes, device identifiers, request data, or response text, and does not change authorizations. Multi-user administration and end-to-end Corporate audit/retention proof remain open |
| Computer Use receipts (UAI-07) | Local historical executor run summaries can carry a signed redacted receipt. Native Windows key/worker acceptance, current-attempt replay binding, direct Chat and per-action receipts remain open |
| App connectors (UAI-08…UAI-12, UAI-16, UAI-19) | Keep explicitly selected local files read-only by default and usable without sign-in. Optional delegated cloud access is off by default and separated per local profile. Owner-only local discovery/preview exists and local EML/MBOX preview selects inline message text without attachments. Microsoft inbox and Google selected-folder flows now compose internal per-profile consent, bounded read and disconnect. Microsoft callback validation is internal only; neither provider can link live accounts yet. |
| Playnite per-game controller profile | A cancelled forwarding request cannot clear an already armed pad; an interrupted start drains any provisional isolation monitor before returning. Already-armed forwarding can adopt one uniquely matched saved native game when its window is confirmed in the exact PaRuX-started Playnite process tree and automatic AI yield owns that session. An authenticated receipt reuses the manual mapping lifecycle, restoring on disappearance of the exact process generation, not on lost telemetry. No driver starts, store-mediated launch inference or profile-file changes. Native Playnite, actual pad and restoration acceptance are NOT RUN |
| Controller glyphs | Live controller diagnostics show readable names with face and directional marks only when a label was reported or measured; unknown controls keep raw indexes. Mapping and Playnite behavior are unchanged. Verify WinUI rendering and accessibility with Xbox-style, PlayStation and unknown raw devices on Windows |
| Support apps | XOutput/pad bridge stop with Console only when `stopWithConsole` is set per app |
| Xbox Game Bar | Only the opt-in HKCU block exists; Win+G itself is not blocked |
| Competitive backlog | The PARTIAL rows of the table below |

## 4. Not implemented (MISSING)

1. Security: signed per-action and direct Chat Computer Use receipts (UAI-07; historical run attestation tracked in section 3); OS-level egress confinement of the browser
   (UAI-06); complete Corporate user administration and remaining audit coverage (role transitions tracked in section 3).
2. Public account linking for optional Microsoft 365 and Google connectors: an ordinary user connects their own
   accounts from PaRuX through the system browser and provider consent, with exact least-privilege scopes, a
   verifiable account identity, independent profile state, and a working disconnect/revocation path. The
   publisher must provision supported native app registrations and complete required provider verification;
   users should not need their own app registrations. No personal configuration, client secrets, or
   pre-linked accounts ship. Corporate Strict stays offline; external writes and cross-app actions require
   separate explicit authorization. Live provider and multi-profile native validation remain NOT RUN.
3. Gaming: per-game controller routing outside the proven Playnite/manual cases in section 3 (including unowned or store-mediated Playnite launches), native glyph coverage outside the diagnostic view, runtime remap, transactional HDR/VRR.
   Native library, store, emulator and torrent items are SUPERSEDED by the 2026-11-22 direction (Playnite optional).
4. Platforms: Linux/macOS; a physical 2+ GPU training host.
5. Abliteration of models: legal review first, no implementation before it.

## Active competitive-gap backlog — 2026-09-10

One row per item; recheck a row against the current commit before working on it. DONE needs implementation, focused and
regression tests, production integration, failure/recovery and real evidence.

| ID | Priority | Status | Deliverable | What is left |
|---|---|---|---|---|
| BIC-16 | P0 | PARTIAL | Autonomous model discovery, validation, promotion, beginner-safe Simple mode | Image calibration rates only the PNG from the exact submitted job's SaveImage node; older output-unbound timing records stay historical rather than driving launch flags. Repeat the run on native Windows and confirm per-job output ownership and cold/warm timing. Automatic text routing drops confirmed hardware-budget refusals before narrowing or ranking, even when there is only one entry. Unknown fit still passes the live loader gate; Corporate AUTO still requires confirmed fit. Verify Smart and Low-VRAM routing on the reference PC with a mixed local pool. Verified-speed and measured-shortlist endpoints share strict selector decoding and reject unusable strings before consulting model evidence. Verify Trending and exact local Use in the reference-PC app; validate the exact measured-speed and paired comparison controls, including that a newly failed matching evaluation clears the affected single-model hint without changing other cards, and repeat the ComfyUI cold-to-first-output calibration on the reference PC with and without the one-run input file receipt, without reusing the legacy measurement contract. When testing the receipt, run `tools/validation-runs/check-comfy-input-receipt.ps1` against the local calibration state using its start timestamp and the explicitly selected checkpoint and companion paths. This only checks current file bytes, not native loader or hardware behavior; validate the explicit measured shortlist with one and two challengers, including the fresh Standard Trending filter and a visible NoWinner when the cohort expires, its publisher file no longer matches the measured bytes or the measurement timestamps are inconsistent; validate the verified Desktop Compare, Settings search and capability-card single-GGUF routes, the discovery-backed Settings and Model Hub hints, offline state and quantization review, validate manual Hugging Face media intake and fresh same-workflow recommendations with immutable publisher LFS SHA-256, verify same-name media collision handling, including ambiguous merged offers and the separate exact-source review, and retained/offline offers and guided setup without permitting a transfer from an older observation, exact Settings transfer receipts and matching-copy activation in the native UI, migrate other legacy Desktop ingress and validate the desktop exact-device allow/revoke controls and the Android exact-file review over the owner-opt-in paired LAN offer (legacy paired GGUF transfers refused), and verify exact runtime use; validate fresh-only maintenance notices and retained-candidate licence dates on the reference PC, then validate fresh-cohort promotion or visible NoWinner and a failed quality run on a malformed final runtime answer, including a contradictory reported model alias or duplicate answer fields without invalidating ordinary scoring. Separate Reasoning and Coding diagnostics each check eight bounded cases on the exact local model. They never execute returned code, measure speed, grant eligibility or promote. The separate four-case tool-selection diagnostic offers one inert fixture function and checks exact tool calls, arguments and restraint without dispatching tools. The real HTTP route is covered by loopback owner, browser denial and paired policy fixtures for the diagnostic profile IDs. Verify the WinUI choices and real isolated runs; live tool execution and full coding-agent validation remain open. AUTO authority stays off |
| BIC-01 | P1 | DONE | Correct active ledger state beyond 1,000 events | — |
| BIC-02 | P1 | DONE | Immutable benchmark start and complete edit-scope audit | — |
| BIC-03 | P1 | PARTIAL | Representative independent evaluation and valid winner rules | Complete the live, independent multi-provider matrix; the diagnostic wrapper preserves per-capability outcomes, rejects invalid embedding vectors, binds the auto-read PaRuX credential to the announced local Core endpoint and does not follow redirects or use a proxy. The speed decision still needs real matched provider evidence |
| BIC-04 | P1 | PARTIAL | Unified GPU/backend inventory and shared-memory budgets | Run the opt-in AMD/Intel dedicated VRAM probe on eligible native Windows hardware; repeated source readings and load comparison remain NOT RUN |
| BIC-05 | P1 | PARTIAL | Ollama request/response compatibility | The compatibility catalog omits unknown file metadata, lifetime and measured VRAM instead of fabricating them; `show` refuses missing and contradictory selectors. Python and JavaScript SDKs verify metadata, invalid selectors, and provider scope against Core. On Windows, verify actual local generation and that active SDK cancellation also releases server-side work |
| BIC-06 | P1 | PARTIAL | Every workspace reachable under real WinUI layouts | Run the owned-window native screen-scale probes at 100/125/150 %; do not infer Windows scaling from resize alone |
| BIC-07 | P1 | PARTIAL | Commit-linked release artifacts and signed update delivery | Self-signed Authenticode certificate; a publicly trusted certificate is BLOCKED-EXTERNAL |
| BIC-08 | P1 | PARTIAL | Honest ONNX capabilities, cancellation, warm recovery | NPU execution provider (BLOCKED-EXTERNAL on this PC) |
| BIC-09 | P2 | PARTIAL | Efficient coding orchestration and native editor review | Validate the in-editor exact accepted diff with real reviewed changes and the native apply/recovery flow; unsupported or oversized complete previews refuse application; selective review refuses mixed line endings rather than normalizing untouched lines |
| BIC-10 | P2 | PARTIAL | Incremental semantic indexing | Watched folders reconcile indexed descendants after a scratch-named folder moves or disappears, without indexing activity from scratch file creation or deletion. Repeat on native Windows and confirm that displaced files no longer appear in citations. Expand beyond C# declaration AST to typed multi-language AST/LSP; verify the append-only C# parser-epoch refresh of unchanged prior files and both scan-fingerprint checks on a real repository, with ambiguity failing closed; 50k synthetic Linux incremental benchmark recorded; validate desktop Roslyn cancellation and rejection of linked files and NTFS junctions, and run native/real-repository incremental acceptance |
| BIC-11 | P2 | PARTIAL | Tokenizer-bound cache identity, final prompt budget | Local MiniLM embeddings report actual tokenizer input IDs through OpenAI and Ollama and omit unmeasured Ollama durations. Validate opt-in loopback vLLM plain-text render counts against native generation and its final usage report; authoritative chat counts for tool/MCP and other non-llama routes remain open |
| BIC-12 | P2 | DONE | Native workbook formulas, editing, charts, validation | — |
| BIC-13 | P2 | PARTIAL | Media, training and voice depth | Validate the native Dataset Hub preview, digest-bound save and training preflight, and validate guided image/edit/video discovery and local companion verification natively, including refusal to count an installed non-Standard or oversized checkpoint as ready, and refusal to borrow inventory or fetch companions for a different active checkpoint; extend discovery beyond image/edit/video and the reviewed ACE-Step music and BiRefNet-lite ONNX cutout families, and run native image, video and audio generation and verify that the guided and direct cutout setup preserve an occupied model destination; verify submitted-checkpoint display for single- and dual-expert clips and the unknown state after recovery, and validate the 3D viewport with a built-in textured GLB and refusal of partial/oversized worker outputs, precise STL height, centered-bore placement and refusal of a changed receipt-backed STL, local MP4 selection and clip save, and native rectangle, oval and freehand image changes without touching outside pixels; Wan 14B/I2V or successor, production resident Diffusers video (image benchmark lifecycle only); confirm the fixed Diffusers Z-Image renderer with an exact verified existing local pipeline, clear refusal of an unchanged-size corrupt file, dependency setup bounded to the captured Internet-enabled period, a bounded typed readiness record, and no automatic model download (the publisher API omits SHA-256 for required metadata); a fully verifiable fresh-install source and live Windows render evidence remain open; validate offline Engine Race CLIP from the Settings affordance using the exact existing local snapshot, including the no-download path and refusal when inputs become unavailable (automatic CLIP download is disabled because not all required files have publisher SHA-256; a fresh installation needs a fully verifiable distribution); same-chat durable story orchestration, generated narration and native storyboard scene creation, reordering and removal/restore, silent/narrated assembly and clip checks, human quality review |
| BIC-14 | P2 | DONE | Browser/mobile workflow coverage, paired-client acceptance | — |
| BIC-15 | P2 | PARTIAL | Isolated backup pools, strict local inference, listener races | Use the prepared owner-only plan for positive control and elevated capture (section 2); record coverage limits before judging egress |
| BIC-17 | P1 | DONE | Universal Local AI Gateway and one-click Claude Code/Codex/OpenCode integrations | — |

## Owner decisions

**Decided:** Playnite optional and owner-managed, native Gaming Home paused (2026-11-22); Corporate low memory admits the
model "busy" with a visible notice (2026-12-06); version 5.0.0 (2026-12-06); goal-automation probe hosts `all3dp.com`,
`hackaday.com`, `www.printables.com`, `www.tomshardware.com`, drafting never publishes; release 5.0.0 with the owner-only checks listed as NOT RUN (2026-12-07);
both local read-only and optional account linking for ordinary users (2026-12-08).
The owner reaffirmed the five Gaming choices on 2026-12-08: Playnite provides the library and Console frontend, while PaRuX
keeps the existing integrated launch/handoff, display switch/topology, controller setup/profiles/remapping/diagnostics and local
game guide. Emulator registry/discovery remains backend-only. Hide only the obsolete native TV pad navigation editor; the stored
overrides remain intact for rollback. Keep the chosen-TV startup preference for Playnite. Its existing presence gate does not
prove Fullscreen opens on the chosen monitor. An independent, default-off desktop watcher now needs a newly connected selected TV
confirmed by two Core observations, then sends one owner-only launch that rechecks the exact identity. Two absent observations are required to re-arm the same TV, so one temporary missing reading cannot trigger a duplicate. This does not switch/focus
a running Playnite instance or changing manual/startup behavior. Native hot-plug launch, controller regression and actual
Fullscreen placement on the selected monitor remain NOT RUN; Playnite still owns its monitor and theme preferences.

**Pending (work stops here, do not decide silently):**
1. Returning any SUPERSEDED native-library item is not in the agreed Playnite architecture and requires a separate owner decision.
2. Provider-specific OAuth publisher registration, real account validation and any external write scopes are separate from the approved connector strategy.
3. Default public research hosts for goal-driven automation and the scope of anything outward-facing.
4. Enabling BIC-16 AUTO, any UAC/MSI action or game launch, and Linux/macOS implementation require fresh owner approval.

## Linux/macOS feasibility (no implementation)

A loopback-only Core/CLI and limited existing web client can reuse the .NET contracts, local data and inference protocols.
Start with Linux x64 and macOS arm64; keep the Windows release scope. Estimate 1–2 engineer-weeks for a joint native
spike, then 3–5 for a supported Linux headless pilot and 4–7 for the macOS pilot, assuming one reference system per OS,
an approved existing GGUF, no managed media, and no new native shell. These are planning estimates, not measured durations.

The spike would check native .NET publish and launch, SQLite/ONNX package compatibility, a pinned CPU runtime followed
by CUDA or Metal, process identity and cleanup, offline RAG, owner authentication and secret protection. Linux packaging
and updates and macOS signing/notarization require separate validation. A new desktop shell would be a separate
8–16+ engineer-week project; WinUI, MSI, Windows gaming, media and Corporate policy guarantees do not transfer.
No porting, platform packaging or new dependency is authorized by this estimate.

### Linux x64 on Proxmox VE — proposed scope, awaiting approval

**Plan only:** Complete and verify the Windows execution plan first. No Linux port or Proxmox provisioning
is authorized. Revisit this scope with the owner only after Windows meets the applicable completion criteria.

- **First distribution:** Linux x64 headless service in a Debian VM on Proxmox, initially CPU-only. Reuse Core,
  the existing limited web client and CLI, SQLite state and a pinned local text model. Validate install, service
  startup as a dedicated non-root user, restart persistence, local chat/streaming, minimal offline RAG and backup/restore
  before calling it a pilot. Default to loopback; an opt-in private LAN/HTTPS route requires browser authentication
  and tests that the web client cannot reach owner-only endpoints. No public exposure or host installation.
- **Optional second target:** Unprivileged Debian LXC for CPU-only use after the VM baseline. Check user mapping,
  file ownership, key access, systemd restrictions, upgrades and recovery without relaxing host/container isolation.
  For GPU inference, prefer an optional VM with PCIe passthrough after verifying an available GPU, IOMMU/device
  isolation and driver support. Neither an LXC GPU setup nor the reference Windows eGPU is assumed transferable.
- **Evidence and gaps:** Core and CLI already build as `net10.0` on Linux, and the repository has an embedded web
  client, platform-aware llama.cpp asset selection and a Linux file-key secret protector. That is not deployment
  evidence. Native inference currently has Windows-only peer attestation on the managed path; a Linux equivalent
  must fail closed without weakening the control. Validate lifecycle, filesystem permissions and backup/key handling
  natively. Windows WinUI, gaming/Playnite, MSI, Windows Computer Use and the managed Windows ComfyUI stack are
  out of scope. macOS remains a separate decision.
- **Estimate:** 3–5 engineer-days for the CPU VM feasibility spike, then roughly 3–5 engineer-weeks for the
  supported headless pilot; allow a separate 3–7 engineer-days for CPU-only LXC validation and 1–2 engineer-weeks
  for a GPU VM pilot after compatible hardware is available. These are planning estimates, not measured durations.
  See the [Proxmox VE administration guide](https://pve.proxmox.com/pve-docs/pve-admin-guide.pdf) for VM/LXC
  and passthrough, and [Microsoft's Debian .NET guidance](https://learn.microsoft.com/en-us/dotnet/core/install/linux-debian)
  for the host runtime. No Linux implementation, packaging, guest provisioning or network changes were made.

## Validation prerequisites

- `tests/PaRuX.UITests` drives the **Debug** app; rebuild it first. Beside it the harness needs a self-contained
  `PaRuX.Server` (`dotnet publish src\PaRuX.Server -c Release -r win-x64 --self-contained`), and the XInput shim
  (`scripts\build-xinput-shim.ps1`) must exist before the Server build.
- Real-hardware UI tests need the app in the foreground and an otherwise idle PC.
- Server xUnit: `tools\validation-runs\run-server-tests-throttled.ps1` (this PC has powered off under full load).
  The testhost owns one fresh receipt-marked data root; it does not sweep shared TEMP. A crash may leave that root.
- Claude Desktop is an MSIX app: processes it starts have `%LOCALAPPDATA%` writes redirected into its package folder.
  Start PaRuX with `explorer.exe <path>` when the owner's real data is meant.
- Playnite probes read a copy of the library; a `%TEMP%` path that crosses a link is rejected by design.

## Competitive Windows scenarios

Compare equivalent, end-to-end workflows rather than counting menus, aliases or advertised
providers. Keep two counts by area: implemented, and verified on comparable native runs.
Mark unsupported or untested scenarios separately; an applicable missing workflow stays in
the canonical backlog. A specialist advantage is not evidence that an entire product wins.

For each reference, use a fixed list of applicable scenarios and report PaRuX and the
reference separately: `implemented / applicable` and `native passes / applicable`.
Include failed and NOT RUN cases in the applicable denominator; justify exclusions.
Count distinct user outcomes rather than formats, providers, runtimes or UI entry points
that produce the same outcome. Examples: preparing a dataset is separate from training
and from exporting/reopening it; generating an image is separate from editing it; curing
a failed workflow run is separate from authoring it. Use the same input, success criteria
and evidence format for each pair. A comparison is incomplete until both products have
been checked; an unknown outcome is not a competitor failure.

Use `python tools/validation-runs/measure-competitive-workflow-coverage.py <manifest> --evidence-root <local-folder>`
to record the fixed cohort before testing. Keep exact versions, the device/conditions profile and workload
digests in the private manifest; on subsequent runs pass the original `--expected-cohort` SHA-256. The
calculator separates each area's PaRuX coverage from common competitor scenarios, verifies local evidence
hashes for implementation and execution claims, and keeps unknown or unrun entries in the denominator.
It does not run competitors, independently attest a native run, or infer a winner.

| Reference | PaRuX baseline | Native acceptance still required |
|---|---|---|
| [Unsloth Studio: Data Recipes](https://unsloth.ai/docs/new/studio/data-recipe), [training and export](https://unsloth.ai/docs) | Dataset Hub previews mapped rows and local document recipes; both owner save endpoints require the exact preview SHA-256, refuses to save truncated document extraction, and selects continued pretraining without starting a job; Training Lab, held-out evaluation and adapter/GGUF export routes | Run the same review, dataset save, tune, held-out quality evaluation, export and offline reload. Compare completion, train time and peak RAM/VRAM at equivalent settings. Keep unsupported recipe/method/quantization combinations visible (BIC-13). |
| [Locally Uncensored: setup](https://locallyuncensored.com/guide/first-start/), [local studio and Compare](https://locallyuncensored.com/guide/what-it-is/) | Standard-first, hardware-aware Model Hub; local Chat/media; reviewed workspace actions | Test clean first-use, exact-file A/B, a paused/stopped local generation, and recovery without losing previous work. Count successful chat, image, editing, video, audio and 3D outcomes independently; a missing runtime is not success (BIC-16, BIC-13, BIC-09). Do not copy bypass defaults. |
| [AnythingLLM: document workspaces](https://docs.anythingllm.com/chatting-with-documents/introduction), [Agent Flows](https://docs.anythingllm.com/agent-flows/overview) | Local indexing, retrieval and citations; retrieval and index readiness read registered IDs without per-folder statistics while preserving their different enabled-source gates, and explicit single-folder Document Search fails closed without broad fallback, and new/forked/opened chats do not inherit another conversation’s document switch or folder selection; saved workflow versions with dependencies and local routing | From an identical permitted corpus, verify source-backed answers, unknown answers, exact source opening, incremental refresh and no cross-workspace leakage. Compare retrieval quality and response times, then edit/recover a local workflow without requiring a cloud account (BIC-10, PRX-AUTO-001…004). |

Report PaRuX's product breadth separately from pairwise overlap, by area: local AI and model
management, coding, media, documents and RAG, goal automation and computer use, Corporate
Offline, Gaming/Playnite, and Android companion. Count distinct outcomes once in the product
total, with a plan reference and acceptance evidence for each; track related cross-area
features without counting them again.
Use the comparison to surface and prioritize gaps, not to replace sections 3 and 4 or
narrow the remaining Windows work to the benchmarked area. Continue independent
Windows work while a native check or owner decision is pending; Linux/Proxmox remains
planning only. A new approved outcome enters the backlog and the
applicable denominator before it can enter the verified numerator. Do not rank competitors
down for workflows outside their supported scope.

### Initial Windows breadth cohort

The additional outcomes below fill distinct workflow gaps in the starting scope without changing an
already frozen comparison. For an expanded run, freeze a new manifest and retain the previous cohort
and its results. Do not combine counts from different cohort fingerprints.

Use these outcome IDs when preparing the first private manifest. This is a fixed starting scope, not the
whole product inventory and not a count of working features. All native outcomes below start as
**NOT RUN**; vendor documentation establishes which tests to attempt, not a result or an exclusion.
Include further mandatory outcomes from the active backlog before claiming full product coverage.
Every scenario needs its own pinned input/fixture and acceptance conditions captured before execution.
Run `python tools/validation-runs/measure-competitive-workflow-coverage.py --list-planned` to print
the current scope and starter rows directly from this table. Empty results and null workload pins
are intentional; fill the actual workload hashes, versions and run profile before freezing a manifest.

| Outcome ID | Area | Plan | Comparable outcome |
|---|---|---|---|
| model-onboard | model-hub | BIC-16 | On the same detected device, discover an executable Standard candidate, explain the fit and verify the exact installation. Repeat with an unsuitable or unverifiable candidate; confirm refusal without an unintended transfer. |
| model-compare | model-hub | BIC-16 | Repeat two exact local model/configuration runs on the same corpus. Require recorded quality and speed evidence for the recommendation and an intelligible no-winner outcome when it is insufficient. |
| code-review-selective | coding | BIC-09 | Stage an identical multi-hunk change; approve one hunk and verify that the others and the original line endings are not silently changed. |
| code-symbol-refresh | coding | BIC-10 | Find cross-file definitions in a fixed 50,000-file multilingual corpus, change a reference and verify incremental refresh without stale results. |
| media-image-local | media | BIC-13 | From the same prompt, seed and output size, generate one local still image, preserve it, and record runtime, peak VRAM and quality separately. |
| media-mask-local | media | BIC-13 | Apply the same mask to a user-selected image, verify unmasked pixels and the original file stay unchanged, then save an edited copy. |
| media-character-story | media | BIC-13 | From the same character references, compose two scenes in one conversation, keep identity and scene order through local video export, and verify isolation on a fork. Review continuity blind; a successfully encoded clip alone is not a pass. |
| media-print-revision | media | BIC-13 | Produce a valid dimensioned STL, then edit the existing artifact from a follow-up. Check manifold topology, requested millimetres and unchanged original bytes. |
| speech-transcribe-local | media | BIC-13 | Transcribe the same pinned offline Italian and English audio, compare word error rate, start-to-text time and peak memory, and demonstrate CPU fallback without treating compatibility metadata as speed evidence. |
| speech-synthesize-local | media | BIC-13 | Use the same language, text and equivalent local voice from the fixed cohort. Verify intelligibility, time to first audio frame, cancellation and refusal of missing assets without an inference-time download. |
| rag-source-answer | documents | BIC-10 | Answer verified questions using the same fixed local corpus, open each correct source at its evidence, and abstain rather than citing irrelevant results on a held-out question. |
| rag-incremental-source | documents | BIC-10 | Modify one watched local document and verify correct updated citations without leaking another workspace. Match the shared single-document outcome first; evaluate recursive folders and Gaming pause separately before claiming an advantage. |
| training-recipe-review | training | BIC-13 | Prepare labeled rows from the same permitted local dataset, preview and save the exact data, then change a row after review and verify the stale approval cannot save it. |
| training-export-reload | training | BIC-13 | Train on the same synthetic dataset and equivalent settings, evaluate unseen examples, export a compatible local artifact and reload it without a cloud account. |
| automation-goal-draft | automation | PRX-AUTO-001…004 | Create a reusable goal that produces a private draft from the same permitted dated sources. Verify traceable evidence and per-step model selection, with no external publication. |
| automation-stop-recover | automation | PRX-AUTO-003 | Stop an in-progress workflow and resume a separately interrupted run; verify completed work is not duplicated and authorization is still enforced. |
| corporate-offline-start | corporate | BIC-15 | In the same clean standard-user Windows environment, use the agreed offline local runtime and open a synthetic document with no unapproved network traffic or administrative change. |
| gaming-tv-controller | gaming | PRX-GAM | With separately authorized launch, confirm Playnite behavior both with TV connected at login and on hot-plug; navigate with a controller and verify session return without losing user settings. |
| android-paired-control | android | PRX-AUTO-003 | From a physically paired authorized phone, review a private run, stop it and verify state; revoke pairing and confirm subsequent control is refused. |
| chat-interrupt-reopen | local-ai | BIC-16 | Stop a streaming response, reopen its conversation after restart, and resume with the same prior context without duplicating turns. Verify that stopping releases the active generation slot. |
| media-video-from-reference | media | BIC-13 | Animate one pinned still image using a supported local video graph. Verify that the reference input reached the graph, and examine duration, identity, peak VRAM and export separately from text-to-video. |
| media-video-from-speech | media | BIC-13 | Generate a local video from a pinned image and speech clip. Check audio alignment and output duration against the reference, not merely whether a video file opens. |
| media-interactive-artifact-edit | media | BIC-13 | Open a pinned self-contained GLB, pan and rotate the view, then set the object to 150% size and export a copy. Verify the exported bounds and topology while the original stays intact; moving the camera or revising from chat alone does not satisfy this case. |
| media-image-crop-copy | media | BIC-13 | From a pinned local image, select a crop visually, refine its bounds from the keyboard, and save a separate file. Compare the exact rectangle and decoded pixels; keep the original and refuse to reuse an invalid selection. |
| media-video-trim-copy | media | BIC-13 | Open a pinned local MP4, review and refine a bounded in/out interval, then export a separate clip. Verify output duration and that invalid marks cannot reuse prior selection; keep the source bytes unchanged. |
| automation-visual-editor | automation | PRX-AUTO-001…004 | Reorder and edit steps of an existing local workflow in the editor, save as a new version, and execute that exact version. Confirm the previous version and run history remain reproducible. |
| corporate-role-revoke | corporate | UAI-07 | Change the role of a synthetic account during a local session, verify subsequent actions enforce the new role and confirm the audit records who changed it and what changed without including credentials. |
| gaming-ai-resource-handoff | gaming | PRX-GAM | With separately authorized launch, begin AI activity before the game, confirm queued background work pauses and unused model VRAM returns to baseline, then close the game and verify safe restoration without duplicate work. |
| android-paired-recover | android | PRX-AUTO-003 | Reopen the companion after temporary connection loss and verify that it reconciles the already running workflow and its results without scheduling a duplicate run or regaining revoked access. Separately switch the companion to another PC during ordinary goal creation or verification: verify no late follow-up is sent to the former PC, the old results disappear, and a current access denial clears them. |

The native ASR candidate preview, `python tools/validation-runs/preview-native-speech-assets.py --live`,
reads official release and Hub metadata only. It reports stable Windows CPU/Vulkan/CUDA artifact choices where
available, the publisher's single Parakeet GGUF, the licenses and the required byte lengths and SHA-256 values.
It downloads no assets, selects no backend or default model, and does not change installed runtimes.
Freeze the selected archive, declared attribution, model revision and workload before authorized native trials.
Use an explicit verified model path in the trial so an upstream default cannot silently fetch a different weight.
For the fixed Windows x64 CPU comparison, `python tools/validation-runs/check-native-asr-pilot.py --archive <zip> --model <gguf>`
checks explicitly provided local inputs against the pinned lengths and publisher SHA-256 values.
The archive-only form leaves model verification NOT RUN. The checker inspects the archive's x64 CLI
header and bundled attribution without extraction. This is a fixed baseline for one comparison, not
a default or discovery-list entry; installation, offline transcription, quality and latency remain NOT RUN.

For the transcription quality comparison, prepare a private JSON manifest and run
`python tools/validation-runs/score-offline-asr.py <manifest> --evidence-root <folder> --freeze`
before scoring. Pin the run conditions as `conditionsSha256`. Each `baseline` and `candidate`
has an `id`, `runtimeSha256`, `modelSha256` and `configSha256`. The latter hashes bind
operator-maintained conditions and settings records; the scorer cannot attest the running process.
Each `cases` row has an `id`, `language` (`it` or `en`), `audio` and human-reviewed `reference`
(`{file, sha256}` relative to the evidence root), and `outputs` (initially null).
After equivalent trials, fill `outputs.baseline` and `outputs.candidate` with
`{status: "COMPLETE", transcript: {file, sha256}}` only for completed runs.
Re-run with `--expected-cohort <frozen-sha>` instead of `--freeze`. An interrupted run, changed
scope or missing transcript does not return a comparison; an empty completed output counts as omissions.
The report gives word error rate per language and pooled by reference word count, but attests no native
execution and measures no timing or memory. Keep recordings, references and transcripts private.

## Windows performance acceptance

- Compare the same Windows hardware, drivers, power/thermal conditions and workload. Keep exact
  candidate, runtime, model/quantization or dataset identity, configuration, and output quality
  comparable. Alternate baseline/candidate order and report sample count, variability and failed runs.
- Keep cold start and warm response separate. Track startup, idle CPU/RAM, peak RAM/VRAM, inference
  time-to-first-visible-token and verified decode throughput, and comparable media/RAG completion and
  quality. For gaming, keep the strict average-FPS gate and report present-interval tails separately.
- A fixture, unverified parity, unsupported operation or missing native measurement cannot support a
  competitor win. Use scoped same-machine results, never a global best-in-class assertion.

## Release runbook (5.0.0 and later)

Stop at the first failing gate; fix the root cause with a regression test and start again on the new commit.

1. One clean commit on `main`, version consistent in `Directory.Build.props` and the Android Gradle file.
2. Gates on that commit: full server xUnit + AppContainer smoke; full FlaUI suite on a fresh Debug app; critical branch
   coverage ≥ 90 % on the unchanged perimeter; static, license, dependency and IT/EN audits; SBOM; Android tests, lint
   and 16 KiB alignment; Corporate Lite build and acceptance.
3. Artifacts from that commit: signed MSI and update envelope (`scripts\build-msi.ps1 -Release`, WiX 7 EULA accepted via
   `PARUX_ACCEPT_WIX7_EULA=1`, Authenticode PFX via `PARUX_SIGN_PFX`/`PARUX_SIGN_PFX_PASSWORD`, manifest key via
   `PARUX_RELEASE_PRIVATE_KEY`/`PARUX_RELEASE_KEY_PASSWORD`); signed APK (`scripts\publish-android-apk.ps1`, keystore via
   `PARUX_ANDROID_KEYSTORE` and the two password variables); SBOM. Signing material stays in the owner's folders outside
   the repository; never print, log or commit a key, password or token.
4. Verify Authenticode, the update envelope, `apksigner`, 16 KiB alignment and `scripts\verify-release-assets.ps1`.
5. `tools\check-public-safety.ps1 -Mode Range -Range origin/main..HEAD` exits 0, then a normal push (never forced), the
   tag on the gated commit, and the GitHub release with signed assets, checksums, SBOM and honest notes.
6. Record the outcome in HANDOFF.md and section 1/2 of this plan in a follow-up commit.

## Where the evidence is

- Per-commit gate results and live runs: [HANDOFF.md](HANDOFF.md); local raw output under the ignored `.ai/artifacts/`.
- Frozen history of the old plan: [docs/validation/PARUX_EXECUTION_PLAN_HISTORY_2026-12-06.md](docs/validation/PARUX_EXECUTION_PLAN_HISTORY_2026-12-06.md).
- Reference detail (not plans): `docs/MASTER_GAP_REGISTER.md`, `docs/REQUIREMENTS_TRACEABILITY_MATRIX.md`,
  `docs/RELEASE_READINESS.md`, `docs/DEVELOPMENT_STATUS.md`, `docs/TEST_PLAN.md`, `docs/KNOWN_ISSUES.md`,
  `docs/validation/`, competitor measurements in `docs/COMPETITOR_BENCHMARK_2026-11-2*.md`.
