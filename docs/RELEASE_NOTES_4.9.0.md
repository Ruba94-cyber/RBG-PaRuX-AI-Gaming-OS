# RBG – PaRuX AI & Gaming OS 4.9.0 release notes (official release)

- **Date:** 2026-11-28
- **Channel:** official release (`v4.9.0`), signed and verified.
- **Supersedes:** `v4.8.0`.
- **Build commit:** recorded in `SHA256SUMS.txt` and the signed release manifest.
- **Version source:** `Directory.Build.props`, `PaRuXProductVersion` = `4.9.0` (Android `versionName` `4.9.0`, `versionCode` `32`).

## Highlights in 4.9.0

- **Expanded live-verified model catalog & task coverage:**
  - Curated catalog expanded from 10 to **34 live-verified, ungated Hugging Face GGUF repositories** spanning CPU/8 GB RAM, 8 GB, 12 GB, 16 GB, 24 GB, and 48 GB+ tiers.
  - Distinct capability groups across **Chat** (Standard and separate Uncensored lane), **Reasoning**, **Coding**, **Documents / RAG**, **Vision** (with `+mmproj` companion projector support), **Image** (generate/edit), **Audio** (STT/TTS/Music), and **Video** generation.
  - Updated vision projector families (`qwen3.5`, `gemma-4`, `gemma-3`, `mistral-small`/`pixtral`, `moondream`) and media catalogue metadata.
- **Unified hardware-fit evaluation & benchmark honesty:**
  - Unified GPU/VRAM/UMA/RAM/disk/quota/backend/license evaluation in `FirstModelAdvisor` with explicit `EstimateConfidence` (`high` / `medium` / `low` / `unknown`).
  - Eliminated double-discounting of `UsableSystemRamBytes` in `ModelHubQuantAdvice` and aligned the `32K -> 16K -> 8K -> 4K` context-halving ladder and DXGI/UMA fit checks across App and Server.
  - Strictly separates estimated hardware compatibility from comparable locally-measured speed (`tok/s`) and quality evidence—never fabricates unmeasured speed or quality claims.
- **Motivated alternatives & Model Hub / Onboarding UX:**
  - Model Hub Discover and Onboarding surface deduplicated, motivated tier alternatives (**Installed**, **Fast**, **Balanced**, **Quality**) with hardware requirements, tradeoffs, confidence, license status, and `+mmproj` indicators.
  - One-click switching for installed models (including manually-placed local GGUFs without `RepoId`) and full English + Italian localization.
- **Discovery resilience, user choice, and Store / Offline parity:**
  - Centralized `ModelNetworkPolicy` offline gate preserving cached catalogs and refusing network refreshes cleanly when offline.
  - Hardened Hugging Face discovery: supports repositories with `>40` files, handles array and `null` `cardData.license` metadata, refuses gated/unavailable repos cleanly, and keeps broad discovery candidates active during explicit single-repo refreshes.
  - Preserves explicit user pins (`UserRoleOverridePinReason`) without auto-downloading or overwriting user choices, and enforces Microsoft Store Edition restrictions (`store_requires_locate` / HTTP 403 for non-bundled executable downloads while allowing GGUF model downloads).

## Known limits

- Multi-GPU hardware tiers beyond the local RTX 5080 host were verified via deterministic unit profiles and live Hugging Face repository metadata, not on separate physical GPUs for every tier.
- Local `tok/s` and task-quality comparisons remain unmeasured until the user runs local benchmarks on their own PC.
- No physical Android phone was used; the Android app was verified by unit tests, lint, and signed APK assembly/verification (`apksigner`).
- In the desktop UI automation session, `ModelHubSuggestionsCoverageTests` passed (2/2), while `ModelHubSuggestionLaneCoverageTests` was blocked by Windows UIPI `Mouse.SendInput` access denial.
- Microsoft Store Edition requires locating non-bundled external runtimes in Settings for features that rely on external executables.
