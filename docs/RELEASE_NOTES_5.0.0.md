# RBG – PaRuX AI & Gaming OS 5.0.0 release notes

- **Date:** 2026-12-08
- **Channel:** release `v5.0.0` (signed MSI + signed update manifest + signed Android APK + SBOM).
- **Supersedes:** `v4.10.0`.
- **Build commit:** recorded in `SHA256SUMS.txt` and the signed release manifest.
- **Version source:** `Directory.Build.props`, `PaRuXProductVersion` = `5.0.0` (Android `versionName` `5.0.0`, `versionCode` `34`).
- **Status:** PARTIAL — every software gate passed on the release commit; the owner-only physical checks listed at the end
  are **NOT RUN**. The single plan with what is implemented, what is missing and what only waits for a real test is
  `PARUX_EXECUTION_PLAN.md`.

## Chat and models

- First-run setup picks a chat model that fits the PC and confirms local chat really answers before saying "ready"; a
  stale "ready" is withdrawn when its model is gone, and a small helper model is never chosen as the main chat model.
- Simple arithmetic ("Quanto fa 17 per 23?", "what's 100 divided by 8") is answered exactly and locally, in Italian and
  English; questions that ask for an explanation still go to the model.
- Replies interrupted by a crash, shutdown or dropped connection are kept, labelled as interrupted and can be continued.
- Group Chats are saved to history, can be reopened and deleted.
- Model Hub advises the quantisation that fits this PC from a repository's real file list; downloads can be cancelled.
- Token totals for tool-using chats add up every model round; missing provider counts are shown as unknown, not zero.

## Create (image, edit, background removal, video, music, speech, 3D)

- All seven Create tools were generated through the real app on the reference PC (RTX 5080 16 GB): image, edit, background
  removal, video (Wan 2.2 TI2V 5B, 720p), music (ACE-Step 1.5), speech and image-to-3D.
- Guided setup proposes the standard-lane model that fits (a light RAM offload now ranks with full fits), never an
  uncensored one.
- Optional negative prompt where the workflow supports it; blank or unsupported prompts are refused before queueing.
- A job can use a different installed model from the default and records the model it actually used.
- ComfyUI unloads its models after ten idle minutes; a sleeping text server counts as idle and is not woken for media.
- A media prewarm that runs out of time now says so instead of reporting a plain cancellation.

## Performance tuning and resource handling

- Automatic "Tuning for your PC" runs only when idle, measures without the chat model resident, and yields to the user:
  a chat or a media job cancels it and it is re-queued.
- Model restarts account for the VRAM the old process is about to free; GPU samples taken during Gaming transitions are
  discarded; Corporate CPU fallback rechecks free RAM first.
- Indexing and re-embedding pause at Gaming checkpoints; Gaming Mode keeps local AI hard-off.

## Coding agent

- A real coding task runs end to end from Chat: read, fix, verify in the sandbox, review and apply.
- The last result stays in the prompt even on an 8k context; web results are bounded and safely formatted.
- Linked git worktrees keep their trusted root and timeouts are enforced.

## Goal-driven automations and 3D printing

- Goals can be previewed in Workflows before anything runs; every saved step is checked before work is queued.
- Recurring research runs only after the owner approves the exact schedule; drafts are reviewed on the desktop and
  nothing is published.
- Printing goals produce real STL files per idea; Chat can also create a printable STL with a preview.

## Documents and knowledge

- Documents inside ZIP and 7z archives (DOCX, PPTX, XLSX, PDF, Outlook MSG, legacy PowerPoint) are searched.
- Hidden slides, sheets and shapes stay out of results; a failed search says it failed instead of "not in the documents".
- Indexing stops cleanly when the disk is full and explains how to resume; large collections use partitioned exact
  vector search.

## Gaming, controllers and Playnite

- Real HID controllers can be detected, viewed live and mapped with a guided 20-step flow.
- Playnite (optional, owner-managed) mode availability and prerequisites are shown before any launch.
- Streaming HDR switching is opt-in and restored afterwards; Return to AI waits for Gaming shutdown to be confirmed.

## Corporate Lite

- Offline chat and document search, Unicode paths, read-only data root, a visible notice when memory is low, and
  recovery after a hard kill pass the acceptance run on this release.
- Roles default to deny and a damaged role policy fails closed; reviewed routes are audited without private payloads.

## Android companion

- Image and video jobs from the chat composer, with status polling without downloading the payload and on-demand preview.
- Clear messages for failed or expired pairing; private app state is excluded from Android backup.

## Security and privacy

- Paired Android routes allow only read-only, path-free metadata reads.
- Provider error streams are rejected even when followed by a completion marker; streamed frames are size-capped.
- OAuth callbacks validate state and issuer; the download restart manifest is protected with DPAPI.
- Local model and folder paths are kept out of chat routing metadata and fallback notices.

## Accessibility and Italian UI

- Create, Chat status, help, the guided tour and Model Hub details are available in Italian.
- The Recent list no longer announces "working" to screen readers after a reply finished.
- Closing Help returns focus to the control that opened it.

## Validation on the release commit

Server xUnit, the full Windows UI suite (FlaUI) on the real app, the AppContainer sandbox smoke, critical branch coverage
(≥ 90 %), dependency/license/IT-EN audits, SBOM, VS Code integration tests, Android JVM tests, lint and release build,
and Corporate Lite acceptance. Exact numbers and the release commit are in `HANDOFF.md`.

## Not run (owner or hardware checks)

These are implemented and covered by automated tests, but the real check was **not run** for this release:

- Gaming FPS with and without PaRuX on real games.
- MSI install, upgrade from 4.10.0, repair and uninstall on this PC (needs UAC consent).
- Android app on a physical phone, pairing and phone-driven automation.
- A clean PC and a managed corporate PC (AppLocker/EDR, 8 GB).
- TV, HDR/VRR and display modes on a TV; physical Stadia Guide press; eGPU hot-unplug and sleep/resume.
- A packet capture proving no outbound traffic; NPU execution (no supported NPU).

The Authenticode certificate is self-signed: Windows SmartScreen may warn until a publicly trusted certificate is used.
