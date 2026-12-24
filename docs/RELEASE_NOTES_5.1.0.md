# RBG – PaRuX AI & Gaming OS 5.1.0 release notes

- **Date:** 2026-12-24
- **Channel:** release `v5.1.0` (signed MSI + signed update manifest + signed Android APK + SBOM).
- **Supersedes:** `v5.0.0`.
- **Version source:** `Directory.Build.props`, `PaRuXProductVersion` = `5.1.0` (Android `versionName` `5.1.0`, `versionCode` `35`).
- **Build commit:** `17eb280f`, recorded in the release provenance files.
- **Status:** PARTIAL. The owner-only checks at the end are **NOT RUN**.

## Chat and documents

- Code blocks are highlighted and common LaTeX formulas are rendered.
- An older window can no longer overwrite or bring back a saved chat; work it could not save goes to a visible recovered copy.
- Search in documents finds a word that ends a sentence.

## First run and Create

- First run, chat starters, "answer from my documents" and image creation take fewer steps and use plainer words.
- Create says when image setup is missing, instead of asking to wait for a check that has already ended.
- Printable meshes are simplified faster with identical output.

## Other apps

- New provider routes: rerank, transcription, speech and image generation. Each needs an owner grant per key and is off by default.
- Guarded Ollama model delete and pull status.

## Interface

- The Italian interface now covers Create, Model Hub, Projects, routing and Settings texts that still appeared in English. Some setup-progress and diagnostic messages are still in English.
- The Light theme is readable everywhere when Windows itself is dark, dialogs included. Pages keep one left edge from tab to tab.

## Reliability

- An engine install is reported as completed only after its state is saved.
- Android private chats close when the paired PC changes, and unconfirmed replies are neither saved nor spoken.

## Validation on the release commit

- Server suite (Release, small batches): 43,979 passed, 0 failed, 141 skipped.
- Windows UI suite on the real app: 337 passed, 1 failed, 8 opt-in real-model tests skipped. The failure (webhook test) was
  a test that did not wait for a dialog button; it passed on every later run, and the test now waits.
- Critical branch coverage: at least 90.46 %.
- Coding sandbox smoke, dependency, license and IT/EN audits, SBOM, VS Code integration (76/76): passed.
- Android: 890 unit test results with 0 failures, lint, signed APK, 16 KiB alignment, same signing certificate as 5.0.0.
- Installer signatures, update manifest, provenance and the 5.0.0 to 5.1.0 upgrade pair: verified without installing.
- Corporate Lite (not a download here, 3.7 GB): offline chat and search, Unicode paths, read-only data root, low memory and
  recovery after a hard kill passed. The check for files written outside its folder found no change, but is **PARTIAL**:
  one protected Windows folder on the test PC could not be read.

## Not run (owner or hardware checks)

- MSI install, upgrade from 5.0.0, repair and uninstall.
- Android app on a physical phone.
- Image, video, music, speech and 3D generation on an NVIDIA GPU for this version.
- Real third-party clients of the new provider routes.
- Gaming FPS, TV and HDR, a clean PC, a managed corporate PC, a packet capture and NPU execution.

The Authenticode certificate is self-signed: Windows SmartScreen may warn.
