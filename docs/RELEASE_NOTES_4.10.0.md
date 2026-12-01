# RBG – PaRuX AI & Gaming OS 4.10.0 release notes

- **Date:** 2026-11-30
- **Channel:** release `v4.10.0` (MSI + Android APK + signed update manifest).
- **Supersedes:** `v4.9.0`. Corporate Lite is not rebuilt for 4.10.0: the 4.9.0 Corporate Lite package remains current.
- **Build commit:** recorded in `SHA256SUMS.txt` and the signed release manifest.
- **Version source:** `Directory.Build.props`, `PaRuXProductVersion` = `4.10.0` (Android `versionName` `4.10.0`, `versionCode` `33`).

## AI

- **Model Hub media search (Hugging Face).** Keyword search no longer hangs: it checks the most relevant repositories
  (up to 12, four at a time) within a 25-second limit. If time runs out, verified results are shown and the search is
  marked *incomplete* — never "no results". Both lanes (Standard / Uncensored) share one search for five minutes.
  Results PaRuX cannot run yet (GGUF without the verified loader, MLX, INT8 ConvRot, diffusers parts, unknown weights) are
  listed with the reason and cannot be downloaded.
- **ComfyUI-GGUF loader (new, opt-in).** Runtime Manager can install the open-source ComfyUI-GGUF node (Apache-2.0) at
  a pinned commit (`6ea2651e…`, archive SHA-256 `aad273a0…`) into PaRuX's own ComfyUI only, after explicit consent:
  archive hash checked before extraction, zip-slip protection, the `gguf==0.19.0` Python wheel installed hash-locked and
  without extra dependencies, rollback on any failure. GGUF media models stay blocked until the node is installed
  **and** verified against a ComfyUI started after the install. Copies installed by the user are never modified.
- **Media engine tuning (calibration)** measures the model you selected or says why it cannot (missing files, GGUF
  loader missing) instead of silently measuring another one; finds models in sub-folders (preferring the top-level
  copy); shows ComfyUI validation errors in readable form; understands ComfyUI 0.46 input lists.
- **Engine installs.** Several engines can be installed one after another: each card has its own progress, "queued"
  state and Cancel; a queue race that could leave an engine queued forever is fixed.
- **Wan 2.2 T2V 14B now really runs.** The shipped graph was the 5B graph and failed at decode; it is now the official
  two-expert graph (high-noise then low-noise expert, Wan 2.1 VAE), downloaded with its companions, written at 16 fps, never
  auto-selected, and limited to short 640x352 clips (needs 15.5 GB VRAM and 24 GB RAM, measured).
- **Qwen-Image 2.1 Turbo settings are applied.** The 8-step hint used to land on the wrong node and was ignored.
- **Chat no longer fails when another app occupies port 1234** before PaRuX starts its text engine (every chat returned an
  error before).
- **Runtime updates with a model loaded.** Auto-unload survives a Core restart, happens only after the job is saved,
  and the previous text model is reloaded after the update — unless Gaming is active or you started/unloaded a model
  meanwhile (bounded to 5 minutes, failures reported on the job).

## Gaming / Console

- **Desktop mouse from the controller (opt-in).** Left stick moves the pointer, right stick scrolls, A/B click
  (XInput pads). Desktop profile only, paused while a full-screen window is in front, no click from a button held
  during a mode switch; those controls are reserved for the mouse while it is on.
- **Xbox controllers:** short button taps are no longer missed when the desktop mouse is off, and the on-screen keyboard
  action now opens (it needs elevation and failed before).
- **New controller actions:** on-screen keyboard, send a hotkey (e.g. Ctrl+Alt+Tab), run a chosen program (local
  .exe/.lnk), close the foreground window (press twice within 3 s; never PaRuX or the desktop shell). Hotkeys and window
  closing are never sent while Gaming is active.
- **Streaming screen and mode.** Settings and the Console launcher can switch a chosen TV to a chosen refresh rate or
  resolution while streaming, with explicit consent (off by default); restored when streaming stops. If the chosen TV
  is not connected, PaRuX uses another TV you chose (only if it can be identified) or leaves the display unchanged and
  says why.

## Security

- ComfyUI can no longer be exposed on the network through edited speed-tuning settings: the loopback address and port are
  fixed and network flags in a tuning list are refused.

## Installer

- Desktop / Start menu shortcut choice is remembered on upgrade and repair (a declined shortcut stays declined);
  wizard navigation no longer depends on MSI event ordering. Already-installed ViGEmBus, HidHide and Sunshine are
  detected and not offered again.

## Verification for this release

- Full server xUnit regression in serial, RAM-monitored blocks (the unbounded full suite froze the PC and is not used).
  Counts for the release commit are recorded in `PARUX_EXECUTION_PLAN.md`.
- App build: 0 errors. Real-app UI (FlaUI, isolated profile): Model Hub music/voice navigation, Settings,
  Update/Runtime Manager, media catalogue.
- Live Hugging Face media search `Qwen-Image-2.1`: 5.8 s, both lanes, metadata only (previously over 60 s).
- **Real ComfyUI-GGUF install** into an isolated copy of the PaRuX-managed ComfyUI 0.46: pinned archive downloaded and
  hash-checked, wheel installed with real pip, ComfyUI (CPU) loaded the node, `UnetLoaderGGUF` / `CLIPLoaderGGUF`
  verified via `/object_info`, then uninstalled cleanly.

- **Real models (isolated data, RTX 5080 16 GB):** first "ciao" through PaRuX Core with Qwen3.5-4B Q4_K_M: cold 7.8 s,
  warm 68 ms, 192 tok/s. Real generation: FLUX.1 schnell 30 s (4 s warm), Qwen-Image 2.1 20 s, Wan 2.2 5B 720p 49 frames
  113 s, Wan 2.2 14B two-expert 640x352 17 frames 56 s.
- **Simulated controller** (virtual Xbox pad via ViGEmBus, isolated profile): desktop mouse, scroll, full-screen pause,
  A/B clicks, on-screen keyboard, hotkey, run program, double-press window close, held-button guard: all pass.

## Known limits

- The full app job path for video (multi-clip 5 s video, ffmpeg finalising) was not run with real weights; Wan 2.2 14B is
  limited to one short clip per job.
- Not tested on physical hardware for this release: a real controller (XInput/HID), TV streaming display switch, Playnite
  Desktop/Fullscreen, cold start on a clean PC, MSI install/upgrade on a clean PC. The three FlaUI `RealHardware` tests need a
  physical controller and are not part of this evidence.
- The MSI is signed with the owner's self-signed code-signing certificate: Windows can show an unknown-publisher /
  SmartScreen warning on PCs that have not imported the public certificate.
- The current Console Mode app and its Windows tasks are unchanged; the cut-over to PaRuX's orchestrator is still to
  be coordinated by the owner.
