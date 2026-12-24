# RBG – PaRuX AI & Gaming OS

<p align="center">
  <img src="src/PaRuX.App/Assets/px-orbit-app.png" alt="RBG – PaRuX AI &amp; Gaming OS" width="200">
</p>

<p align="center"><strong>A local AI workspace and game library for Windows, running on your own PC.</strong></p>

<p align="center">
  <a href="https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases"><strong>Download</strong></a> ·
  <a href="#features">Features</a> ·
  <a href="#install">Install</a> ·
  <a href="#first-five-minutes">First five minutes</a> ·
  <a href="#privacy">Privacy</a> ·
  <a href="#support-parux">Donate</a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/version-5.1.0-blue" alt="Version 5.1.0">
  <img src="https://img.shields.io/badge/platform-Windows%2010%2B%20x64-0078D6" alt="Windows 10+ x64">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-FSL--1.1--MIT-blue" alt="FSL-1.1-MIT license"></a>
</p>

## What it is

PaRuX is one Windows application for chatting with local AI models, asking questions about your documents, creating images and other media, running coding agents and launching your games. Your PC runs the models. No account or paid cloud API is needed, and cloud fallback is off by default. "OS" describes the intended experience: PaRuX runs on Windows and does not replace it.

## Project status

**PARTIAL — v5.1.0 is published (MSI, Android APK, update manifest); PHYSICAL_PC_ACCEPTANCE_REQUIRED for the checks that need real hardware (see [Not yet verified](#not-yet-verified)).** The single source for what is done, partial or missing is [PARUX_EXECUTION_PLAN.md](PARUX_EXECUTION_PLAN.md). Older "software complete" notes elsewhere in the repository are historical, not the status of the current code.

## Features

### Proven on the reference PC

Each item was run on one Windows 11 PC (RTX 5080 16 GB external GPU, Radeon 780M, 26 GB RAM). Other hardware may behave differently, and "proven" means the stated run, not every option.

- **Local chat** (Qwen3.8-27B and Qwen3.5-4B), **chat with your documents** and exact local arithmetic.
- **First-run automatic setup** and per-PC advice on which model quantisation fits.
- **Create:** image generation (92 s), image editing (50 s), background removal (17 s), 5 s 720p video (340 s), 30 s of music (91 s), speech (77 s) and image-to-3D (26 s).
- **Agents:** one coding-agent task with the 27B model, one goal-automation run (9 of 10 expected files) and one STL model made from Chat.
- **Gaming:** controller support (HID, mapping, Xbox shim, Stadia), a read-only Playnite library probe, and idle tuning.
- **Corporate Lite:** offline chat and document search.

### Implemented but not proven

Present in the source, partial or not yet run on real hardware. Do not rely on them:

- Console / TV fullscreen mode (an early foundation, not a finished console shell).
- Store discovery and launching (Steam, Epic, GOG), game downloads, mods and the Minecraft skin studio.
- Android companion (controls PaRuX on your PC; it does not run models on the phone) and browser access.
- Workflows, Skills, MCP, Computer Use, training options and some model families.

Not supported: Linux and macOS desktop.

### Not yet verified

MSI install, upgrade, repair and uninstall; Android on a physical phone; a clean or corporate 8 GB PC; TV and HDR; FPS impact while gaming; NPU acceleration; packet-level network capture.

## System requirements

Guidance from measurements on the reference PC, not guarantees.

| Use | Memory | GPU |
|---|---|---|
| Operating system | Windows 10 or newer, x64 | |
| App and background service, idle | about 0.5 GB RAM | none |
| Small model on CPU (Qwen3-4B) | about 7 GB RAM in use; a real 8 GB PC is **not verified** | none (about 13 tokens/s) |
| Same model on GPU | about 1 GB system RAM | about 4.3 GB VRAM |
| 30B coding model | more | about 14 GB VRAM |

Media generation needs extra engines and, for some, an NVIDIA GPU. The MSI download is about 0.97 GB; each model adds several GB. Installed size has not been measured.

## Install

There are two distributions: the **MSI** (normal install, signed in-app updates) and **Corporate Lite** (portable, offline, for managed company PCs).

1. From [Releases](https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases) download `PaRuX-5.1.0-win-x64.msi` and `PaRuX-5.1.0-win-x64.sha256.txt` into the same folder.
2. Verify the file in PowerShell. The two hashes must be identical:

   ```powershell
   (Get-FileHash .\PaRuX-5.1.0-win-x64.msi -Algorithm SHA256).Hash
   Get-Content .\PaRuX-5.1.0-win-x64.sha256.txt
   ```

3. Check the signer:

   ```powershell
   (Get-AuthenticodeSignature .\PaRuX-5.1.0-win-x64.msi).SignerCertificate.Thumbprint
   ```

   Expected: `F73FDA46DD3A0A7DE82C0E479AE1F1E5091416F8`. The certificate is self-signed, so Windows may report it as untrusted and SmartScreen may warn. If the hash or thumbprint differs, do not run the file.
4. Run the MSI and start **RBG – PaRuX** from the Start menu.

**Corporate Lite:** not attached to the GitHub release; you receive it as a package from your distributor or build it yourself. Extract it to an NTFS folder and run `PaRuX.exe`. See [Portable](docs/guides/PORTABLE.md) and [Corporate](docs/guides/CORPORATE.md).

**Android:** the APK is on the same release page. See [Android setup](docs/PARUX_ANDROID_README.md).

## First five minutes

1. **Setup.** On first run, accept the suggested automatic setup or choose the components yourself. Downloads ask for your confirmation.
2. **Get a model.** The MSI includes none. Use the button on the empty Chat screen, or open **Model Hub** and take the suggestion for your PC. You can also import a GGUF file you already have.
3. **Chat.** Type a message and send it. The model engine starts when needed; the first reply takes longer.
4. **Ask about your files.** Attach a file in the composer, or add a folder in **Document search**, wait for indexing, then turn on **Documents > Answer from my documents**. Scanned-PDF text recognition is not verified.
5. **Create an image.** Open **Create > Image**, follow the setup card if one appears, pick an example prompt and press **Generate image**.

The default interface is the simple one; advanced controls are opt-in.

## Screenshots

Captures of the Windows app from an earlier version, with synthetic game titles and no model engines installed.

| | |
|---|---|
| ![Home](docs/screenshots/01-home.png)<br>Home / Chat | ![Model Hub](docs/screenshots/04-model-manager.png)<br>Model Hub |
| ![Game library](docs/screenshots/05-gaming-library.png)<br>Game library | ![Document search](docs/screenshots/07-knowledge-rag.png)<br>Document search (Corporate) |

## Privacy

- No analytics, telemetry or accounts.
- The background service listens on `127.0.0.1`. Remote browser access is opt-in.
- Cloud fallback and background downloads are off by default.
- The network is used when you choose to, for example to download models, check for updates or search the web (DuckDuckGo or your own SearXNG).
- Data stays in `%LOCALAPPDATA%\PaRuX` (override with `PARUX_DATA_ROOT`), or in `PaRuXData` next to `PaRuX.exe` for Corporate Lite. Local logs can contain prompts and file paths: review them before sharing.

Details: [Privacy](docs/guides/PRIVACY.md).

## API compatibility

A local gateway, enabled by default at `http://127.0.0.1:11435`, lets other AI clients use your models. Authenticate with your PaRuX API key (`parux-sk-...`) as a Bearer token or in `x-api-key`.

| Style | Endpoints |
|---|---|
| OpenAI | `/v1/chat/completions`, `/v1/responses`, `/v1/models` |
| Anthropic | `/v1/messages`, `/v1/messages/count_tokens` |
| Ollama (on the service port, 51123) | `/api/chat`, `/api/generate`, `/api/tags` |

Compatibility is **PARTIAL**: not every client or parameter works. See [Universal gateway](docs/UNIVERSAL_GATEWAY.md).

## Build from source

Requires Windows x64 and the .NET SDK 10.0.302 (see `global.json`).

```powershell
dotnet build PaRuX.sln -c Release -p:Platform=x64
dotnet test tests/PaRuX.Server.Tests/PaRuX.Server.Tests.csproj -c Release
```

`build.cmd` and `run.cmd` are shortcuts. For packaging and signing see [Releasing](docs/RELEASING.md). Validation is run locally. See [Contributing](CONTRIBUTING.md).

## More

[Install guide](docs/guides/INSTALL.md) · [Gaming](docs/guides/GAMING.md) · [Console / TV](docs/guides/CONSOLE_MODE.md) · [Troubleshooting](docs/guides/TROUBLESHOOTING.md) · [FAQ](docs/guides/FAQ.md) · [Changelog](CHANGELOG.md) · [Architecture](docs/ARCHITECTURE.md) · [Security](SECURITY.md) · [Report a problem](https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/issues)

## Licence

PaRuX is **source-available** under [FSL-1.1-MIT](LICENSE), which is not an OSI-approved open-source licence. Each released version converts to MIT two years after its release. Third-party models and runtimes keep their own licences: see [Third-party notices](THIRD_PARTY_NOTICES.md).

## Support PaRuX

PaRuX is free to use, with **no required subscription or paid feature unlocks**. If you enjoy the project, you can support its continued development with an entirely optional donation.

[![Donate with PayPal](https://img.shields.io/badge/Donate-PayPal-00457C?logo=paypal&logoColor=white)](https://www.paypal.com/donate?business=paolo.ruba.1913%40gmail.com&no_recurring=0&item_name=Support+PaRuX&currency_code=EUR)

Thank you for supporting PaRuX — donations never unlock or restrict features.

---

<p align="center"><sub>Made by Paolo Rubagotti · <a href="https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases">Releases</a> · <a href="docs/guides/INSTALL.md">Documentation</a> · <a href="https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/issues">Feedback</a> · <a href="#support-parux">Support the project</a></sub></p>
