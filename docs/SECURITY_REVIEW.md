## Current scoped dependency evidence (4 December 2026)

A fresh [OSV querybatch](https://google.github.io/osv.dev/post-v1-querybatch/)
for the exact `05da06c1` unsigned development APK's resolved graph
completed over HTTPS with 121 public Maven package/version coordinates,
one ordered result per query, no pagination and **no reported matches**.
No source contents, paths, credentials or artifact bytes were submitted.
BOM/request/response SHA-256:
`2db1153af378a23b719db46223d3cc0ba16d62f843e88680a8255c31456bf5d9`,
`18fb2aeafd795669e90c8d72dc0e8f5a8d01d4c2d88ef672a4a3660272684417`,
`1d5a677dadf1933cfc2a35c28fbc203f25b7a638ac614dc9cd3c4432a9865f25`.

The .NET 10.0.302 SDK separately rechecked its already resolved
`PaRuX.Server` `net10.0` graph against the official NuGet feed
without a restore: 14 direct plus 23 transitive packages and no reported
vulnerable package. The first attempt could not write the default audit cache;
the completed check used a separate writable cache. Resolved assets,
inventory, and advisory output SHA-256:
`eb027e9c3f2a953709384088a81d3d67077b1f9d9d7bbe52a7c613a10a468c04`,
`c10a5caefb3b97544d375fb8504bade7d5a7c5b4b11884680fd460767d16fc4f`,
`adb6452801cd7d8626e0b1d298bdb15d27d23b4cf39b07a591b6ec0019c15ddb`.
No native Windows package, runtime binary, source vulnerability, license
or reachability sign-off is inferred from either query.

### Public change-range hygiene (4 December)

The built-in public-safety scan found three path-pattern lines in the net
change range after inherited local model fixtures were moved into the skip
attribute implementation. `cd829118` removes the machine-specific defaults
from the current source: optional real fixtures must be explicitly configured
with absolute local paths; diagnostics do not echo those inputs. The verified
net range `9ccb5253..cd829118` now returns OK under the bundled built-in
checks. No private denylist was read or applied. This was not a full history
scan or a history rewrite, and older committed copies are not erased.

The follow-up removes known maintainer-profile path literals from the current
source tree: 86 local review links became seven exact repository-relative
links and 79 plain references; privacy expectations use synthetic path
examples; real CAN and Office samples require explicit local opt-in. The
built-in range check on `9ccb5253..b3505642` completed in isolation after
removing one remaining absolute path from a sandbox comment. The targeted
known-profile scan found zero matches in the committed code-and-fixture tree
at `5c607bf6`. Neither check is a full secret scan or a history rewrite.

### Prior scoped dependency receipts (3 December 2026)

The [exact CameraX-fix Android APK](validation/ANDROID_CAMERA_16K_UNSIGNED_2026-12-03.md)
has a separate complete OSV response with no matches for its 121 resolved
Maven runtime coordinates. The later exact localized Android artifact at
2daee1a2 updates code/resources and rechecks APK identity and actual native
alignment. Its exact APK-bound runtime graph has 121 resolved public
Maven coordinates with zero reported matches in a fresh OSV response.
Advisory matching and static alignment do not certify native code,
application reachability, real devices or licenses.

For the older [unsigned Android media-availability APK](validation/ANDROID_MEDIA_AVAILABILITY_UNSIGNED_2026-12-03.md), the exact runtime Maven graph returned zero matches in a fresh 119-coordinate OSV batch. Eight packaged native ZIP entries each match one cached AAR JNI entry by bytes. This is scoped evidence, not overall reachability, device execution or license sign-off.

The earlier unsigned [Android pairing APK](validation/ANDROID_PAIRING_UNSIGNED_2026-12-03.md)
rebuilt byte-identically in a separate clean export. On its exact resolved
Release Maven graph, a fresh OSV response reported no package-version matches
across 119 coordinates. Cached POM evidence has 114 direct declarations and
five without a direct declaration; this is not license clearance or a complete
binary audit.

The local .NET 10 SDK also rechecked the current resolved `PaRuX.Server`
`net10.0` NuGet graph against nuget.org without restoring. Separate inventory
records 14 direct and 23 transitive packages. No vulnerable packages were
reported in that scoped result; Windows/WinUI, native runtimes and actual
product behavior are not covered. The inventory and advisory-response JSON
SHA-256 values are `6a504102c94ac95c1907660a83842f94e8cc13c0d13bda36a957362f26dc0c4b`
and `a62b4ec39be947d867834d660688870e3701931f79be557ec5966b07f4139a9c`.

A separate [offline NuGet declaration receipt](../tools/validation-runs/DOTNET-RUNTIME-DECLARATIONS.md#optional-offline-nuget-license-declarations)
is tied to the 36 selected managed Linux runtime declarations by exact hash.
It reports 30 declared expressions, 5 license-file indicators, and one
missing direct declaration. No license file was opened, no private feed
contacted and no deployed package retention or legal compliance inferred.

The [exact unsigned confirmed-chat APK](validation/ANDROID_CONFIRMED_CHAT_UNSIGNED_2026-12-04.md#exact-apk-bound-offline-dependency-declarations)
has a separately hash-bound offline runtime receipt. Its 121 resolved public
coordinates match the set in the earlier artifact, and 116 cached POMs contain
direct declarations (5 missing). Those offline license declarations are not the independently refreshed advisory response above, or legal or binary sign-off. The final distributed set needs its own checks.

### Earlier dependency checks

On exact `7dd7bbb496c851948bf6d5c6bacb76e19700ed44`, the local .NET SDK
reported no vulnerable NuGet packages for the resolved `PaRuX.Server` graph
(37 packages including transitive dependencies, configured nuget.org source).
An independent later OSV check of the 37 public versions resolved by
Core, CLI, Contracts and Intelligence also returned no package-version matches.
The checks did not include a Windows artifact or its runtime binaries.
This check was read-only and does not cover WinUI, Android/Maven advisories,
OS/runtime components, optional staged engines, or source vulnerabilities.
The separate Android scan used public Maven coordinates only and queried all
118 components of the resolved `7f95be5f` release runtime graph. It found one
package-version match, [GHSA-xxph-c9ww-hj94 / CVE-2026-102554](https://osv.dev/vulnerability/GHSA-xxph-c9ww-hj94),
in Guava `33.0.0-android` (OSV/GitHub advisory severity High; fixed Android range
starts at `33.7.2-android`).
This holds that unsigned snapshot from candidacy; it is not confirmation of
reachability or a statement about the distributed APKs, complete dependency
closure, native binaries or license compliance.

Main now pins the fixed Android variant (`2e991cc7`). In pre-integration
offline testing (`6a858edd`), Gradle confirmed the affected Media3 1.4.1
transitive request was replaced with `33.7.2-android`; 117 JVM tests, release
lint and R8 passed. Independent fresh queries across all 119 components in the pre-integration
and exact clean public `2e991cc7` and `2631cd7d` Android graphs returned zero matches. The [rebuilt
unsigned APK](validation/ANDROID_GUAVA_UNSIGNED_2026-12-03.md) was checksum-
and source-inspected, with 117/117 JVM tests plus release lint/R8. Use the [scoped advisory
procedure](../tools/validation-runs/ANDROID-MAVEN-OSV.md) for every promoted
artifact. A native paired device and the remainder of the distributed
dependency audit are separate.


## Current candidate gate (2026-12-03)

**Not signed off.** Selected source and fixture results do not cover the complete
distributed Windows, Corporate and Android artifact set. The current dependency
scope, resources and native runtime policy must each be verified on the matching
candidate artifact.

- Structured Knowledge now requires bounded stateless visibility proof for
  direct legacy PowerPoint. Previous extraction versions that could also
  carry that content through stored mail attachments are not searchable
  until the source is indexed normally again. Original files and previously
  generated chat history are not modified by this measure. Real Office
  rendering and broad format support remain outside this verification.
- The admitted MCP turn stays attached to its original endpoint and provider
  mode. An ordinary route change is terminal instead of sending the existing
  prompt or tool result to another route, and there is no automatic replay.
  Managed tests covered the exact local preference switch without contacting
  the configured server. Same-endpoint native model-generation replacement
  and live provider behavior remain unverified.
- In a managed MCP turn with an exact Core-recorded launch at admission, an observed record change or removal stops tool/dispatch activity even on the same endpoint. No process or remote probe, no hot-model detection within one child, and no unknown-provider attestation. 67 focused Linux cases passed; native replacement was not run.
- Managed PyTorch lock admission limits new builds in reviewed binary-only
  scopes (`51d71f4a`); source-capable engine lock closures and native onboarding
  are not certified.
- Signed download URLs are redacted from the transfer source summary; encrypted
  recovery and platform-specific acceptance remain separate (`bf6bb3ed`).
- Local compatible API bounds individual SSE messages and buffered provider
  responses before returning them (`73efb1b2`, `776c3985`); tested with inert
  content, not a deployed inference provider or a product-wide load exercise.
- The browser-session inventory now explicitly records DENY for 18 current local
  and paired-device surfaces. An exact in-process registration check previously
  failed because the reviewed inventory omitted them; the runtime already denied
  access. The production policy and ALLOW set are unchanged. The 21-case
  scoped Linux run passed after the fixture update (`1703f060`); distributed
  binary and live Windows/browser security acceptance remain separate.
- The opt-in mobile Jobs metadata list applies the existing path-free
  projection. A complete disk-backed media result stays a desktop reference,
  not new authority to stream an arbitrary file. Inline/desktop-only/missing
  metadata is derived before stripping the response. The existing desktop
  and authenticated content handlers are unchanged. 72 managed Linux tests
  passed (`ba417dc4`); no paired phone, file-serving expansion or overall
  security sign-off. The public source range ending at `ba417dc4` also passed
  the existing narrow plaintext publication guard.
- Structured archive member coordinates, typed IPC and owner-bound byte
  previews are partial boundaries. They do not prove the missing native
  decoder sandbox or authorize writes to game-save folders.
- Current public repository pattern checks are a narrow publication guard, not
  a secrets scanning, vulnerability severity or package supply-chain sign-off.
  Historical review details below remain tied to their own revisions.

# PaRuX Release Security Review (gate SEC-001)

Date: 2026-11-09 (original read-only pass); remediation status and scanner results updated 2026-11-13
Reviewer: Claude (security-reviewer role), read-only pass
Repository state: branch `main`, HEAD `f420f347` plus uncommitted UI/test edits (not security relevant)

## 3 December continuation (scoped, not a security sign-off)

The local public-safety Range guard passed for `4e255875..bf6bb3ed` (built-in
patterns and file types); its nine synthetic self-tests also passed. This does
not replace a vulnerability assessment. Windows execution/ACL, full dependency
scope and real MCP/Google provider flows remain unverified. Download history
now retains only the remote host as HTTP source, not intermediate paths or
queries; active restart recovery and explicit artifact labels are separate.

## Scope

In scope: the local ASP.NET Core "Core" server (`src/PaRuX.Server`), the WinUI desktop app services that execute
commands or drive the desktop (`src/PaRuX.App/Services`), the update helper (`src/PaRuX.UpdateHelper`), the Android
client (`src/PaRuX.Android`), the MSI project (`installer/PaRuX.Setup`), and tracked repository content.

Areas covered: Core exposure and auth, secrets, process execution, downloads/updates/archives, file access and
deletion, prompt-injection authority, plugins/MCP/connectors, Android client, dependency manifests.

## Method

Static review only. Nothing was built, run, launched or tested, no network was used, and no source or test file was
modified. Findings come from reading code paths and from `git grep` pattern searches over tracked files. Where a path
was read end to end the confidence is "confirmed"; where an effect depends on behavior I could not observe (browser
behavior, third-party binaries, runtime configuration) it is "suspected". No CVE lookup was done: dependency
vulnerability status needs `dotnet list package --vulnerable --include-transitive` (see Follow-ups).

## Summary

| Severity | Count |
|---|---|
| Critical | 0 |
| High | 0 |
| Medium | 7 |
| Low | 10 |
| Info | 3 |

Status of the 20 findings on 2026-11-13 (the "Remediation status" table at the end is authoritative):

| Status | Count | Findings |
|---|---|---|
| Fixed and unit-tested | 11 | F03, F04, F05, F06, F07 (source), F09, F10, F11, F13, F14, F19 |
| Partial (exact residual in the table) | 5 | F01 (ComfyUI), F02, F08, F12, F15 |
| Not done | 2 | F16, F17 |
| Needs a real-device or external check | 1 | F18 (elevated packet capture) |
| Accepted / informational | 1 | F20 |

No finding gives an unauthenticated remote attacker code execution or data access in the default configuration.
The Medium items are boundary or supply-chain weaknesses that need a precondition (optional feature installed,
hostile backup imported, LAN or browser access enabled, EOL runtime). SEC-001 can pass on the code reviewed if the
owner accepts or fixes F07 (runtime end of support) and decides F01, F02 and F03 before release.

## Findings

Confidence: C = confirmed by reading the path end to end, S = suspected (depends on behavior not observed).

| ID | Sev | Area | Location | What can go wrong | Recommended fix | Conf |
|---|---|---|---|---|---|---|
| SEC-F01 | Medium | Local runtimes | `src/PaRuX.Server/LocalAiProcessManager.cs:1296,1318,1428`; `:297` (`MediaPort = 8188`); `LlamaCppRetrievalProviders.cs:78`; `LlamaServerPerformanceProbe.cs:128` | llama-server and ComfyUI are started on `127.0.0.1` with a fixed or predictable port and no `--api-key`. Any local process (any user on a multi-user PC) or a web page able to reach loopback can call them directly, bypassing the Core token, the Gaming hard-off and the owner checks. `WebUiArguments()` also exposes the llama-server web UI on that port. Whether a browser page can read responses depends on llama-server/ComfyUI CORS and Host handling in the shipped version. | Start each runtime with a per-launch random key (`--api-key-file` with an owner-only temp file, not argv), and have `ChatProxyService` and the attestation code send it. Keep the existing `ConnectedPeerAttestation` check. Add a test that an unauthenticated request to the runtime port fails. | C (no key in argv), S (browser reachability) |
| SEC-F02 | Medium | Supply chain | `AvatarEngineService.cs:67-91`; `SpeechService.cs:74-97`; `LoraGgufConversionService.cs:98-105`; `CutoutService.cs:15,74`; `ManagedPythonRuntime.cs:222-232` | `uv pip install` runs without `--require-hashes` for the Avatar (LatentSync `requirements.txt` with `insightface==` loosened to unpinned), Speech (`transformers`, `kokoro`, `librosa`... unpinned), LoRA conversion (`gguf`, `transformers`, `peft`... unpinned) and Cutout (pinned versions, no hashes) engines. Avatar also downloads two pickle `.pt` files (`latentsync_unet.pt`, `whisper/tiny.pt`) from Hugging Face `resolve/main` (mutable branch) with no hash (`AvatarEngineService.cs:88-92`, `DownloadIfMissingAsync` at `:173`). A compromised PyPI package or HF repo executes code as the user when the optional engine is installed or the checkpoint is loaded. The Training runtime already does this correctly (`TrainingRuntimeLock.cs:76-79`). | Move every managed Python install to hash-locked requirement files with `--require-hashes --no-deps` like `TrainingRuntimeLock`. Pin HF downloads to a commit SHA and verify SHA-256 in `DownloadIfMissingAsync`. Prefer safetensors or `weights_only` loading. | C |
| SEC-F03 | Medium | Backup/restore | `BackupService.cs:750,833,842`; `RemoteAccessService.cs:299-305,331-340` | Restoring a backup applies, without a separate prompt, the paired-device token hashes, the LAN Enabled/Port setting and the Internet switch. A hostile or tampered backup that a user is persuaded to import can add a device whose token the attacker knows (effective once LAN is enabled on a matching address) or turn Internet on. Backups are unsigned and unencrypted. Desktop-only guard and zip-bomb limits are sound (`BackupImportGuardMiddleware.cs`), so this needs user action. | Do not restore `paired-devices.json`, `remote-access-settings.json` or the Internet flag by default; show an explicit per-item confirmation, or require re-pairing. Optionally sign or MAC backups with a key held in DPAPI. | C |
| SEC-F04 | Medium | LAN/Android privilege | `PairedDeviceEndpointPolicy.cs:53,107,118-119,133-135`; `Program.cs:1160-1164,1817-1827,2013-2027` | A paired phone is allowed to `POST /api/v1/internet` (turn the Internet switch on, which is the strict-local boundary), to `POST /api/v1/orchestrator/tasks` with caller-chosen `GrantedCapabilities` and `CodingRunPermissionMode` (no remote allowlist; `TaskStore.cs:179,205`), to start Autopilot runs with a caller-chosen `PermissionMode` and to approve them, and to answer command-approval questions and approve Computer Use once. A stolen or compromised paired phone can therefore widen what the desktop agents may do. Impact on the workstation is bounded because workspace roots and repository authority can only be set by the desktop owner (`MobileControlEndpoints.cs:365-410`), so a phone-created coding task has no workspace. | Make Internet enable desktop-owner only (phone may turn it off). Restrict remote `GrantedCapabilities` to an allowlist (reject `mcp.external`, `coding.package-restore*`, `agent.delegate` from device owners) and force `ask` permission mode for device-created tasks. Add per-device revocation visibility and expiry (see F09). | C (reachability), S (downstream use of the extra capabilities) |
| SEC-F05 | Medium | Browser (web access) session | `Program.cs:473-476`; `DesktopOwnerRouteExtensions.cs:54-56`; `Program.cs` route table | Browser-session privilege is a deny-list: roughly 154 of 324 route registrations in `Program.cs` mention an owner check; every other route, and any route added later, is reachable by a signed-in browser session. Examples of state-changing routes without an owner check: `POST /api/v1/internet`, `DELETE /api/v1/skills/{id}`, `DELETE /api/v1/rag/sources/{id}`, `POST /api/v1/models/library/{fileName}/load`, `POST /api/v1/autopilot/runs/{id}/approve`. Paired devices use a proper allowlist; browser sessions do not. Feature is off by default and guarded by passphrase lockout, `Secure; SameSite=Strict` cookie and CSRF header (`WebAccessEndpoints.cs:62-70`, `Program.cs:457-471`). | Apply the same allowlist model used for paired devices to `web:` owners (default deny, explicit allow), with a test that fails when a new route is not classified. | C (design), S (full route inventory) |
| SEC-F06 | Medium | Prompt injection / agent | `CodingPermissionContracts.cs:20-23`; `CodingAgentService.cs:1679-1700,2331-2356,2513-2515` | Default coding run permission is `bypass` (a missing value normalizes to bypass). File tools (`write_file`, `delete_file`, `apply_patch`) then act on the real workspace without per-action approval, driven by model output that can contain injected text from repository files or fetched web pages. Containment is good (path check, reparse-point refusal, AppContainer shell with no network) so the blast radius is the workspace, but a hostile repo can make the agent edit or delete files and, with Internet ON, put workspace text into a `web_search` query (512 chars per call) as an exfiltration channel. | Default new tasks to `ask` (fail-closed value already exists), or at least require approval for `delete_file`, writes outside declared files and any `web_search` query derived from file contents. Keep Internet default off. | C (default), S (exploit chain) |
| SEC-F07 | Medium (Resolved in source) | Dependencies/runtime | `global.json`; all `src/*/*.csproj` (`net10.0*`) | Originally the Core server, desktop app and helper targeted .NET 8; they now target .NET 10 LTS (SDK 10.0.302 pinned in `global.json`, framework-coupled packages moved to 10.0.15). Original finding: the projects targeted .NET 8. Per Microsoft's published lifecycle .NET 8 (LTS) support ends 2026-11-10, so from the release date the shipped Kestrel/BCL stack receives no security patches. This is from my knowledge of the lifecycle, not from the repo. | Done on branch `chore/net10-migration`: retarget to .NET 10 LTS. Remaining: re-run the self-contained publish/MSI/portable/corporate scripts and the Windows acceptance gates on .NET 10 before release (not executed in this change). | C (target), S (lifecycle date, verify) |
| SEC-F08 | Low | Secrets at rest | `ServerState.cs:75-98`; `RemoteAccessService.cs:100,441-452`; `KnowledgeSecurity.cs:131-155` | `bootstrap.json` (desktop token), `remote-access.json` (device token hashes) and `lan-certificate.pfx` (RSA private key, empty password, `Exportable`) are written with inherited ACLs. `LocalFileProtection.RestrictToCurrentUser` exists but is only applied to the RAG index (`KnowledgeIndex.cs:121`, `RagStore.cs:102`). Under the default `%LOCALAPPDATA%\PaRuX` this is already user-private; a custom `PARUX_DATA_ROOT` or Corporate-Lite `PaRuXData` next to the install can be broader. | Call `LocalFileProtection.RestrictToCurrentUser` on `StateDirectory` at start; protect the PFX with DPAPI (`SecretProtection`) or a random password. | C |
| SEC-F09 | Low | Pairing | `RemoteAccessService.cs:169,192-200,221-238` | Pairing code is 6 digits, 5 minutes, single use, 10 failures per minute shared across all callers: online guessing success per window is about 50/900000, but any private-LAN host can lock out legitimate pairing, and `pair/complete` is reachable by every private-LAN host once LAN is on. Device tokens never expire and every authenticated request does a synchronous file write under the global lock (`SaveDocument`). | Per-source-IP limiter, 8-digit code or QR-bound secret, token idle expiry, debounce `LastSeenUtc` writes. | C |
| SEC-F10 | Low | Loopback hardening | `Program.cs:424-446,428` | No Host-header allowlist on the loopback listener (DNS rebinding). `/api/v1/health` is unauthenticated from loopback and, while web access is on, `GET /app/login` and `POST /api/v1/web/session` are too. A rebinding page cannot get past the token or session cookie, but it can burn the shared 5-attempt/15-minute passphrase lockout (`WebAccessService.cs:44-45`). | Reject requests whose `Host` is not `127.0.0.1`, `localhost` or `[::1]` with the Core port (and the configured LAN address on the LAN listener). | C |
| SEC-F11 | Low | Token handling | `Program.cs:593-594` | The desktop token is accepted from `?token=` on `/app`. Tokens in URLs reach browser history and logs; mitigated by loopback-only, `Referrer-Policy: no-referrer` and the page stripping it. | Use a one-time exchange code instead of the long-lived token. | C |
| SEC-F12 | Low | Runtime downloads | `RuntimeArtifactSecurityPolicy.cs:44-47` | The SHA-256 that authenticates a managed runtime archive comes from the same GitHub release API response as the asset, so it proves transport integrity, not publisher authenticity. A compromised upstream release account yields an installable, "verified" runtime. Host allowlist, size bound and range checks are sound. | Ship expected digests (or a signature) in the signed PaRuX manifest for pinned runtime versions. | C |
| SEC-F13 | Low | Download integrity | `MediaCompanionFetcher.cs:215`; `MediaCompanionRegistry.cs:335-337`; `ManagedSourceArchive.cs:26-52`; `ModelDownloadService.cs:1186-1189` | Companion and model hashes are optional (`if (item.Sha256 != null ...)`); companions may be `.pt`/`.pth` pickle files; `ManagedSourceArchive` extracts a GitHub zip with no entry-count or size quota (path check present). Fetch hosts are restricted to huggingface.co / GitHub. | Make hashes mandatory for shipped registry entries, drop `.pt`/`.pth` or load with `weights_only`, reuse `SafeArchiveExtractor` quotas in `ManagedSourceArchive`. | C |
| SEC-F14 | Low | Skills | `SkillPermissionPolicy.cs:50-60` | `RequiredPermission` classifies only known tool-name prefixes and returns "no permission needed" for any other name. A skill that lists an unlisted tool alias (for example `bash`, `powershell`) passes validation without the Shell permission. Harmless only if the runtime refuses unknown tool names; I did not trace the runtime enforcement point. | Invert to an allowlist of tool names that need no permission; reject unknown names. | S |
| SEC-F15 | Low | Coding workspace | `MobileControlEndpoints.cs:371`; `AgentRepositoryAuthoritySetStore.cs:150`; `WindowsCodingSandbox.cs` (`GrantWorkspaceAccessAsync`) | The desktop may point a coding task at any existing directory, including a drive root or the user profile, and the sandbox then grants its AppContainer SID Modify on that tree through persistent `icacls` ACEs. Desktop-owner only, so this is a footgun rather than an attack path. | Reuse `SensitivePathPolicy.EvaluateFolder` (block/needs-consent) for workspace roots; remove the AppContainer ACEs when a task ends. | C |
| SEC-F16 | Low | Torrent adapter | `EmbeddedTorrentTransport.cs:61-77` | The embedded MonoTorrent engine disables UPnP/LAN discovery and caps upload at 64 KB/s, but sets no `ListenEndPoints`, so MonoTorrent defaults apply (inbound peer listener and DHT while a transfer runs). It is blocked in Gaming and Corporate modes and starts only for a queued user job. Whether it is also gated by the Internet switch was not traced. | Bind the engine explicitly (outbound-only where possible) and gate it on the Internet setting; document the inbound listener. | S |
| SEC-F17 | Low | Pairing/LAN TLS | `RemoteAccessService.cs:84-103` | Self-signed 5-year RSA-2048 certificate with SAN for `parux.local`, loopback and every private IPv4 at creation time; the certificate is regenerated only when the address changes. Android pins the SHA-256 fingerprint (good), but there is no rotation or revocation if the PFX leaks (see F08). | Shorten validity, rotate with re-pair, keep the key protected. | C |
| SEC-F18 | Info | Egress evidence | `docs/STRICT_LOCAL_EGRESS_EVIDENCE.md` | Strict-local is enforced in code and by sampling; the elevated packet capture and firewall-block proof (layer 3) has not been run. | Run layer 3 before claiming "no cloud inference" externally. | C |
| SEC-F19 | Info (Resolved) | Repo hygiene | `.gitignore` (previously only `.ai/telemetry/` ignored; now `.ai/*` ignored with `!` exceptions for the three tracked docs); untracked `.ai/*.log`, `.ai/manual-corp/`, `.ai/manual-test-data/`, `.ai/test-docs/` | Untracked local evidence sits in a tracked-by-default folder; a `git add -A` would publish it. `tools/check-public-safety.ps1` exists and should catch company data, but run it before commit. | Add `.ai/*.log` and the manual-test folders to `.gitignore`. | C |
| SEC-F20 | Info | Tracked identity data | `PaRuX-signing-certificate.cer`; `README.md:106`; `.github/FUNDING.yml:1` | Public signing certificate (subject includes a personal e-mail) and a PayPal donate link with the same address are tracked. No private key, token or password pattern was found by `git grep` (only synthetic test strings, e.g. `CodingSecurityFollowupTests.cs:164`). Confirm the e-mail exposure is intended. | None if intended. | C |

## Verified controls

Core exposure and auth
- Kestrel binds loopback only (`Program.cs:36-37`); the LAN listener is opt-in, HTTPS only, and only for an address that is currently assigned and private (`Program.cs:39-43`, `RemoteAccessService.cs:52-61,348-374`; wildcard addresses are never selected).
- Non-loopback requests need a private source address, HTTPS, no `Origin` header, and a valid paired-device token unless completing pairing (`Program.cs:490-522`). Comparisons use `FixedTimeEquals`; device tokens are stored only as SHA-256 hashes; the raw token is returned once (`RemoteAccessService.cs:202-217`).
- The desktop token is random 256-bit, regenerated every start (`ServerState.cs:68`). API keys are limited to `/v1` and Ollama paths and are rechecked after in-flight admission (`Program.cs:535-586`).
- There is no CORS configuration anywhere in Core, so cross-origin browser calls fail preflight.
- Paired devices are default-deny with an exact-path allowlist and a second desktop-owner assertion on backup import (`PairedDeviceEndpointPolicy.cs`, `PairedDeviceAbuseMiddleware.cs`, `BackupImportGuardMiddleware.cs:41-48`). Desktop-only gates were present on MCP server management, runtime install/locate, remote config and pairing start, AI backend/cloud-fallback/API key/web-access/gateway settings, document output folder, game hooks, model deletion, adapter deletion, coding-task creation with workspace.
- Web access: PBKDF2 passphrase, lockout, HttpOnly/Secure/SameSite=Strict cookie, per-session CSRF token, CSP and no-referrer headers (`WebAccessEndpoints.cs`, `WebAccessService.cs`).

Secrets
- Credentials go through `SecretProtection` (DPAPI with per-purpose entropy on Windows, AES-GCM key file elsewhere): Hugging Face token, LoRA token, MCP credentials, remote provider and cloud fallback keys, IGDB/SteamGridDB keys, integration secrets, torrent recovery store. API keys are stored as hashes (`ApiKeyService.cs:222`).
- No `Log.Write` call that includes tokens, passphrases or prompt bodies was found; Android stores the pairing token in an AndroidKeyStore AES-GCM blob (`DeviceCredentialStore.kt`).
- `git grep` found no private keys, cloud/API token patterns, `.env`, `.pfx`, or personal absolute paths in tracked files.

Process execution
- Model-requested shell commands run in a Windows AppContainer with no network capability, sanitized environment, kill-on-close job object and no unsandboxed fallback (`WindowsCodingSandbox.cs:20-37,150-330`); a command preflight and denylist run first (`CodingAgentTools.cs:527-546`).
- File tools resolve against the workspace root and refuse symlinks/junctions in every path segment (`CodingAgentService.cs:2331-2356`). Host git is refused in worktrees whose `.git` link could have been altered by the sandbox, runs with `core.fsmonitor=false`, and agent diffs disable external diff and textconv (`CodingAgentTools.cs:604-612,747-780`).
- Computer Use launches only built-in apps or the user's configured allowlist by exact name, re-validates at execution, honors the Internet setting for browser opens and Gaming mode, denies password-like targets and requires confirmation for sensitive labels (`ComputerUseService.cs:105-255`, `ComputerUseSensitiveActionPolicy.cs`).
- Game launches pass only URIs PaRuX builds from discovered installs, or user-registered executables; hooks are off by default, `.exe` regular files only, bounded arguments and timeout (`ManualGameSessionService.cs:555-580`, `GameLaunchHooks.cs:90-99,167-181`).
- Automations can only create agent tasks; automation git uses the same worktree trust check (`AutomationEngine.cs:378-392`).

Downloads, updates, archives
- Updates require an RSA-SHA256 signed envelope against an embedded public key, an exact GitHub release URL, canonical version, package size/SHA-256, a strictly newer version, and re-verification of the copy staged under Program Files before `msiexec` (`SignedAppUpdateChannel.cs:65-140`, `UpdateHelper/Program.cs:95-170`).
- Managed runtime archives require a GitHub SHA-256 digest, exact byte count, trusted release host after redirects and a repository-bound URL (`RuntimeArtifactSecurityPolicy.cs`). The uv bootstrap is pinned to a SHA-256 (`ManagedPythonRuntime.cs:60-70`).
- Model downloads are limited to huggingface.co resolve URLs and an allowlisted transfer host set, with the hub token attached only to official hub hosts (`ModelDownloadService.cs:1441-1445,1943-1947,2408-2457`).
- `SafeArchiveExtractor` rejects rooted/drive/ADS paths, reserved names, symlink entries, traversal and reparse points in any ancestor, enforces a byte quota, and extracts via temp-then-rename (`SafeArchiveExtractor.cs:50-140`). Portable game ZIPs get entry-count, duplicate, symlink and expanded-size checks (`PortableGameInstallService.cs:183-215`). Backup import is flat-named, counted and decompression-budgeted.
- Torrent: magnet and `.torrent` sources are strictly validated; the external client adapter is off until configured; the embedded engine disables port forwarding and LAN discovery and is cancelled by Gaming mode (`GameDownloadSourceValidator.cs`, `EmbeddedTorrentTransport.cs`).
- Web search/fetch connects only to DNS-validated public addresses through a `ConnectCallback`, no proxy, bounded redirects and bodies (`WebSearchService.cs:25-70`), and labels fetched text as untrusted.

File access
- RAG ingestion blocks credential stores, key files, browser profiles, wallets, PaRuX's own data and system folders, requires consent for drive roots/profile/AppData, and skips reparse points (`KnowledgeSecurity.cs:14-125`, `KnowledgeIndex.cs:318`). Index and database files are restricted to the current user.
- Destructive operations (model, adapter, game library entry, backup safety snapshots, MCP server removal) are desktop-owner only; Epic/Steam/GOG, linked Ollama/LM Studio models are not deleted.

Plugins, MCP, connectors
- Stdio MCP servers can be added only by the desktop owner; HTTP MCP servers must be https unless loopback/private, URLs cannot carry credentials or query strings, credentials are stored encrypted and never read back (`McpServerEndpointPolicy.cs`, `Program.cs:1510-1514`). MCP tools reach the coding agent only through the `mcp.external` capability, server identity is kept, reserved action names and lookalike names are refused (`AgentMcpToolAuthority.cs`). The Core `/mcp` endpoint exposes read-only memory/document/skill search behind the normal auth.
- Plugin/import automations can be created disabled; skill permissions can be changed only by the desktop owner (`Program.cs:1798-1809`).

Android
- `allowBackup=false`, `usesCleartextTraffic=false`, one exported activity (launcher and SEND filters), FileProvider not exported and scoped to `shared-media/` only; no accessibility service. OkHttp client trusts only the fingerprint pinned at pairing (no system CAs), disables redirects and refuses desktop-only endpoints client side (`PinnedTrust.kt`, `PaRuXHttpClient.kt`). Release signing secrets come from properties, not the repo.

## Not reviewed

- Binary/native components: llama.cpp, ComfyUI, MonoTorrent internals, SharpCompress, ONNX Runtime, WindowsAppSDK, bundled third-party runtimes and models.
- `CodingCommandPreflight.cs` rule completeness (only its call site was read); the full AppContainer ACL setup beyond the parts cited.
- Remaining ~170 routes in `Program.cs` and the Gaming, Ollama-compatibility, V2 and training endpoints beyond the samples cited; every `Directory.Delete(..., true)` call site (41) was not individually traced.
- MCP OAuth flow details (PKCE is delegated to the MCP SDK; the callback state check is in `McpOAuthCoordinator.cs`, see SEC-F21), connector (`ValidatedRemoteConnector`) and cloud-fallback request paths, ExternalTextProvider egress.
- Installer MSI custom actions beyond `Scope="perMachine"` (`installer/PaRuX.Setup/Package.wxs`), WinGet templates, release tooling and CI workflows, `.claude/` worktrees.
- Runtime behavior of any kind (no tests, no live probing); Android Kotlin outside the network, credential and manifest files; the web client JavaScript (`WebClient/`).
- Corporate Lite mode switches beyond the middleware at `Program.cs:343-368`.

## Follow-ups (outside this static pass)

1. `dotnet list package --vulnerable --include-transitive` for each project, and a Gradle dependency check for the Android project. Direct packages worth a specific look: `SharpCompress 0.50.4`, `MonoTorrent 3.0.2`, `PdfPig 0.1.16`, `ExcelDataReader 3.9.0`, `DocumentFormat.OpenXml 3.5.1`, `Parquet.Net 6.1.0`, `System.Drawing.Common 8.0.0/8.0.10/8.0.31` (three different pins across projects), `ModelContextProtocol 2.2.0`, `Microsoft.ML.OnnxRuntime 1.29.0`, `Microsoft.CodeAnalysis.CSharp 5.9.0`, Android `okhttp 4.12.0`, `retrofit 2.11.0`, `media3 1.4.1`, `coil 2.6.0`. No `-preview`, `-rc`, `-beta` or `-alpha` suffixes were found in the manifests.
2. Live check for SEC-F01: confirm the shipped llama-server and ComfyUI versions' behavior for cross-origin and non-loopback `Host` requests on their ports.
3. Run `tools/check-public-safety.ps1` before the release commit (SEC-F19).

## Remediation status

| Finding | Status | Notes |
|---|---|---|
| SEC-F11 | Fixed (unit and in-process HTTP tested; real browser/CLI launch not run) | `?token=` is gone. `POST /api/v1/web/launch-code` (desktop owner only) issues a 256-bit, 2-minute, single-use code held in memory (max 32 pending); `GET /app?code=` on loopback with a loopback Host redeems it under one lock (`BrowserLaunchCodes.Consume` removes before it checks expiry, so a code can win only once and a wrong code never burns a valid one). The redeemed page is `no-store`, `Referrer-Policy: no-referrer` and carries no code; the Hosting "Request starting" log line (which prints the query) is filtered to Warning and a test proves neither the code nor the token reaches any log. The CLI prints `/app?code=`. Covered by `BrowserLaunchCodeSecurityTests` (concurrent in-process and HTTP redemption have exactly one winner, expiry boundary, cap, restart, non-loopback). Not verified: a real browser opening the CLI URL end to end. |
| SEC-F10 | Fixed (unit and in-process HTTP tested; no real DNS-rebinding page or real LAN client run) | `HostHeaderPolicy` runs before every other middleware, including `/api/v1/health` and the web sign-in. Allowed Host names: `localhost`, `parux.local` (the LAN certificate name), loopback and bound-machine IP literals, and operator-configured names from `PARUX_ALLOWED_HOSTS` or `allowed-hosts.txt` in the server state folder; ports are ignored; anything else answers 403 and never reaches the passphrase lockout. Behaviour change: a reverse proxy that forwards its public Host (Nginx Proxy Manager, Caddy, Traefik default) must have that name listed, otherwise it now gets 403; container aliases such as `host.docker.internal` likewise. The Android client connects to `https://<LAN address>:<port>`, which stays allowed. Also allowed by default: this PC's `Environment.MachineName` and `<MachineName>.local` (case-insensitive). The configured names and bound addresses are re-read outside the lock, one refresh at a time; requests keep using the previous sets while a refresh runs, so a slow or locked `allowed-hosts.txt` cannot stall the request path. An empty or missing Host is refused even from loopback (`/api/v1/health` included); a survey of `scripts/`, `tools/`, `tests/portable`, `tests/corporate`, `src/PaRuX.App`, `src/PaRuX.Cli` and `packaging/` found no raw Host-less health probe, since every probe uses HttpClient, Invoke-WebRequest, WebRequest or curl. Covered by `HostHeaderPolicyTests` (including the regression that a rebound page cannot burn the shared passphrase lockout) and the updated launch-code test. |
| SEC-F09 | Fixed in code and unit tested; real Android pairing and expiry not run | 8-digit code (5 minutes, single use), per-source and global failure budgets with 1/2/4/8 then 15-minute backoff (locked attempts do not extend it; a global lock is never permanent and the desktop owner clears it by starting a new pairing; 429 with Retry-After). Paired tokens expire: 90-day sliding idle window and 365-day absolute cap (configurable in `remote-access.json`); an existing paired device keeps working because its stored `CreatedUtc`/`LastSeenUtc` are used, but one unused for more than 90 days at upgrade is expired on first use. Expired devices stay listed and revocable; renewal is a normal new pairing (no in-place renewal, because the Android client has no re-auth call and shows a generic failure on 401). `LastSeenUtc` is flushed in the background at most once per 15 minutes, never on the request path; registry saves are atomic with a backup. Android: the pairing code is a free-text/QR field, so 8 digits needs no client change. Covered by `RemoteAccessPairingHardeningTests` (concurrent redemption, clock jump, failed write, revoked-device resurrection). |
| SEC-F05 | Fixed (route-decision and in-process HTTP tested; real browser session not run) | Browser sessions are default-deny: `WebSessionEndpointPolicy` allows only the method+path pairs that `WebClient/index.html` calls (conversations, model library list/load/unload, runtime status, Internet read/set, chat completions, health, session, `/app`); every other route answers 403 before the handler runs, including routes added later. `WebSessionRouteDecisionTests` enumerates all registered routes against the reviewed baseline `Fixtures/web-session-route-decisions.txt` and fails on a route with no decision, a stale entry or a decision that disagrees with the policy. Behaviour change: an integration that drove other routes through a browser-session cookie now gets 403 (desktop token, API keys and paired devices are unchanged). |
| SEC-F06 | Fixed | New coding runs/tasks/conversations default to `ask` (`CodingRunPermissionModes.NormalizeRequested`, `Default`). Stored records keep their meaning: a missing stored value still resolves to `bypass` (`NormalizeStored`; legacy SQLite column default, checkpoint field default and the `Conversation` JSON constructor). Explicit `bypass` is honoured. Paired-device task creation forces `ask` (see F04). The picker lists Ask as the default and no longer describes Bypass as "keep current behavior". |
| SEC-F04 | Fixed (unit and wiring tested; no real phone run) | `POST /api/v1/internet` with `enabled=true` is desktop-owner only (a paired device or browser session may still turn it off). `POST /api/v1/orchestrator/tasks` from a non-desktop principal rejects (403) any capability outside `context.read`, `web.research`, `repository.read` and forces `ask` on root tasks. 2026-11-13: `POST /api/v1/autopilot/runs` from a non-desktop principal is always created `supervised` (held in `pending_approval`), and `POST /api/v1/autopilot/runs/{id}/approve` is desktop-owner only and was removed from the paired-device allowlist, so a phone can start a run but only the desktop owner can release it. Tests: `PairedDeviceAutopilotAuthorityTests`, `PairedDeviceAutopilotWiringTests`. Behaviour change: the Android approve action now gets 403. Review follow-up: pending runs are now manageable: `GET /api/v1/autopilot/runs?status=pending_approval` (desktop owner only) lists them, `POST /api/v1/autopilot/runs/{id}/cancel` is allowed for the desktop owner and for the device or session that started the run (`StartedBy`), and a run not approved within 24 hours becomes the terminal `expired` state with its held tasks cancelled. The browser-session route-decision fixture denies both new routes and the paired-device policy allows only cancel. The Windows Settings page shows the waiting runs with Approve and Cancel, and Android replaces Approve with a desktop-approval message plus Cancel run. Tests: `AutopilotPendingRunTests`, `AutopilotPendingRouteWiringTests`, Android `AutopilotRunTextTest` (4 cases, run with Gradle). Residual (by design, unchanged): command-approval answers and Computer Use approve-once from a paired device remain allowed because the desktop owner pairs the device and those prompts are the approval flow itself; per-device expiry is F09. |
| SEC-F03 | Fixed | A restore no longer applies `paired-devices.json`, `remote-access-settings.json` or `internet.json`; this PC keeps its current values. The ignored items are listed in `BackupImportResult.IgnoredSecuritySensitive`, in `Message`, and in the existing restore-completed dialog. No new dialog; backups remain unsigned. |
| SEC-F01 | Partially fixed (llama-server, real-runtime checked on CPU b12283 and Vulkan b10549); ComfyUI open | llama-server: every managed launch gets a per-launch 256-bit key (`ManagedRuntimeCredentials`), generated by Core, passed ONLY through the child's environment (`LLAMA_API_KEY`, verified in `llama-server --help` of the installed b12109 build; not argv, not disk), held in memory, rotated on every launch, retired when the runtime stops, and redacted from the drained stdout/stderr logs and launch failure messages. llama-server leaves `/health`, `/v1/models` and the web UI public; every other route (`/v1/chat/completions`, `/v1/embeddings`, `/props`, `/slots`) answers 401 without the key. All Core clients built on `ManagedRuntimePeers.CreateHandler()` (chat proxy, output-sanity probe, token counter, arena, orchestration, research, presentation, vision) now attach the key through `ManagedRuntimeKeyHandler`, outside the attested handler so it is written only on a connection attested to the launched process; any caller-supplied Authorization is replaced. `/props` and `/slots` use attested clients. The isolated servers (retrieval embedding/rerank, performance probe, candidate quality runner) each get their own key and client. The actual-launch fence is unchanged: the descriptor already drops credential variables, and tests pin planned == actual with any key. Retirement is per launch: the isolated retrieval, performance-probe and quality launches retire their key when disposed, and the text key when it is replaced or stopped. Redaction keeps every live key regardless of how many launches follow it; only retired keys are bounded (64). The performance probe now pins its launched process identity through `AttestedLoopbackHttp` like the retrieval server, instead of a plain `HttpClient`. Tests: `ManagedRuntimeApiKeyTests` (unit + real child process through the production loader with a key-enforcing `PaRuX.RuntimeStub`). Known gaps: (1) ComfyUI (port 8188) is NOT protected: it has no native API-key option, and a loopback reverse proxy would not be a boundary because the real ComfyUI port stays discoverable and connectable by any local process, so no shim was added; open. (2) The llama-server web UI is still served but its API calls now need the key, which is never shown, so the built-in web UI no longer works against a keyed runtime (use PaRuX Chat or the Core gateway). (3) `LocalRuntimeService.CurrentManagedProviderEndpoint` still publishes the port, but external tools can no longer call it directly. The desktop App no longer talks to the runtime port: the coding-agent context budget reads the window from the Core endpoint `GET /api/v1/runtime/context-window` (desktop owner only, browser sessions denied in the route-decision fixture, answers an "unknown" window with a reason when no runtime is running or the runtime rejects the key); the App only displays the endpoint in Settings diagnostics. The CLI and the benchmark tools use Core or their own unkeyed throwaway servers. (4) llama.cpp router (hot model pool): verified on a real runtime that the router passes `LLAMA_API_KEY` to its per-model child (CPU b12283, one model loaded: child `/props` and `/v1/models` 401 without or with a wrong key, 200 with the key, key absent from both command lines; evidence in the local audit artifact `llama-api-key-check.md`). The hot pool is therefore enabled again as before SEC-F01 (the temporary gate `HotModelPoolKeyPropagationVerified` was removed); the router is launched through the same keyed text launch path and `ManagedRuntimeHotPoolKeyTests` plus `RuntimeOutputSanityLaunchTests` pin that it receives the key. Not verified: multi-model residency and `--models-max` eviction, the CUDA build the pool actually uses (only CPU b12283 and Vulkan b10549 with `-ngl 0` were run), and the PaRuX child-launch path against a real router. An open `/health` 200 is liveness only and is never treated as proof that the key was accepted (a launch succeeds only after the keyed output-sanity request). (5) Real-runtime check done outside the PaRuX launch path: CPU b12283 and Vulkan b10549 llama-server honour `LLAMA_API_KEY` (`/props`, `/slots`, `/v1/models`, `/v1/chat/completions`, `/tokenize` answer 401 without or with a wrong key and 200 with it; `/health` stays open; key absent from the command line and logs). ComfyUI was not started. ComfyUI residual risk: any local process can reach 127.0.0.1:8188 (fixed `MediaPort`); ComfyUI has no key option and PaRuX does not patch it. |
| SEC-F02 | Partial (mechanism and 8 lock sets unit-tested; no real engine install run on this date) | `ManagedPythonRuntime.PipInstallAsync` now passes every argument list through `ManagedPipInstallPolicy`: it must be `--require-hashes --no-deps -r <validated lock>` (every entry `name==version` or `name @ https-url` with `--hash=sha256:`, any option/range/editable/nested line refused, only the two PyTorch indexes allowed), or the channel `torch==2.10.0 --index-url` pin (rewritten to the hashed `torch-cu128`/`torch-cpu` closure), or belong to a registered unlocked set; anything else throws `ManagedPipRefusalException` before a process starts. Shipped locks (`src/PaRuX.Server/managed-locks`, generated by `uv pip compile --generate-hashes` against PyPI and download.pytorch.org for Windows x64, CPython 3.11; regenerate with `tools/managed-locks/generate.ps1`): cutout, lora-convert, threed, diffusers-engine (pins checked against the engine constants), speech (including the hashed spaCy model wheel URL), avatar (resolved from the pinned LatentSync commit's requirements), torch-cu128, torch-cpu. The Avatar checkpoints (`latentsync_unet.pt`, `whisper/tiny.pt`) are fetched from Hugging Face commit `c42c7e6c` and published only when the pinned size and SHA-256 match (`VerifiedDownload`); tiny.pt's digest was verified by downloading it, the 5 GB unet digest comes from the same commit's LFS metadata and `X-Linked-ETag` (not re-hashed locally). Tests: `ManagedPipInstallPolicyTests`, `VerifiedDownloadSecurityTests`. Review follow-up (2026-11-13): locked installs must have exactly the shape `--require-hashes --no-deps [--index-url <PyTorch index>] -r <lock>` (no `--no-verify-hashes`, `--constraint`, second `-r`); the `exllamav3-wheel` set must be exactly one existing local `.whl`; a managed venv whose Python minor (read from `pyvenv.cfg`) differs from the locks' 3.11 is recreated only when the version was read and differs (PARUX_MANAGED venvs only; unreadable versions delete nothing) and a locked install is refused in a mismatched venv; the avatar lock now pins `insightface==0.7.3` per LatentSync's requirements at the pinned commit (the earlier unpinned entry resolved to the incompatible 2.1 rewrite) and carries one `onnxruntime-gpu` and one `opencv-python` (the alternative builds are excluded with `--no-emit-package`); `ManagedLockLintTests` fails when any lock holds two distributions of one import package (onnxruntime*, opencv-*, pillow/pillow-simd, tensorflow*, faiss*, torch/torch-directml, pycryptodome*). Tests: `ManagedPipInstallPolicyTests`, `StrictLockShapeAndPinsRound3Tests`, `VenvPythonVersionTests`, `ManagedLockLintTests`. OPEN ITEM: `insightface==0.7.3` is sdist-only on PyPI (needs a C++ build toolchain on Windows); the previous unpinned entry avoided that by resolving to a wheel. Whether the real avatar install succeeds, and whether LatentSync runs on 0.7.3, was not exercised and must be checked on a real PC. Accepted residual: the lock files themselves carry no self-digest or signature beyond being part of the signed PaRuX build. Real-app follow-up (2026-11-14, uv 0.12.1): the real insightface sdist build fetched its build-system requirements (`setuptools`, `numpy`, `cython`, declared unpinned in its `pyproject.toml`) from the index outside `--require-hashes`, and the build resolved `numpy` 2.x although the lock pins 1.26.4. Now every locked install also passes `--build-constraints managed-locks/build-constraints.lock.txt` (hashed `setuptools`, `wheel`, `numpy`, `cython`, generated by `tools/managed-locks/generate.ps1`; the policy accepts only that exact shipped file); a tampered hash made uv fail with `Hash mismatch for cython` (measured). The two locks installed into one venv (torch closure then engine lock) used to pin different `filelock`/`markupsafe`, so the second install replaced packages of the first; the engine locks are now compiled with the torch closure as constraints and `ManagedEngineFollowUpTests` fails when any torch lock and engine lock disagree on a version. OPEN RESIDUAL (Low): uv applies hash checking to build requirements only for names listed in the build constraints (measured: with only `setuptools` listed, the unlisted `numpy`/`cython` were still fetched unhashed and the build succeeded). A future sdist-only package with a build backend outside `setuptools`/`wheel`/`numpy`/`cython` (for example `hatchling`, `flit_core`, `maturin`) would build with unhashed build tools until that name is added to `build-constraints.in` and the lock is regenerated; this is not an exhaustive inventory of source-build exceptions.
Residual: (1) the ExLlamaV3 wheel install is the one registered unlocked set (`exllamav3-wheel`: the wheel is SHA-256 verified, its dependencies resolve unpinned); (2) sdist-only packages in the avatar lock (for example `python-speech-features`) are hash-pinned but build with their build backend's own unpinned build requirements; (3) the two Avatar checkpoints are still pickle files loaded by LatentSync (pinned by commit and hash, not converted to safetensors); (4) locks target Windows x64 and Python 3.11.9 only; (5) installing now needs the locked versions, which differ from the previous unpinned resolution, so the engines should be reinstalled and smoke-tested on a real machine (not done here). |
| SEC-F02 follow-up | Partial, scoped wheel admission | The admitted install for the exact shipped `character-trainer-torch-cu128` lock now passes `--only-binary=:all:`; it lists only the pinned Windows CPython 3.11 CUDA wheels for Torch/TorchAudio/TorchVision. The exact broader CPU/CUDA Torch locks pass `--only-binary=torch` for the primary package only; companion pins are not certified as wheel-only. The wheel filter is injected by PaRuX after normal argument/lock admission, not accepted from callers. Avatar (known source pins include `insightface==0.7.3` and `python-speech-features==0.6`) and Speech (`docopt==0.6.2`) are unchanged; their existing hashed build constraints do not close every unknown backend requirement. Also unchanged: the local ExLlamaV3 wheel's unpinned dependency closure. Per [uv pip install](https://docs.astral.sh/uv/reference/cli/#uv-pip-install--only-binary), uv may reuse wheels built earlier; this is a guard against starting a new source build in the named scope, not wheel-origin verification. No engine install, source build or package download was performed for this follow-up. |
| SEC-F08 | Partial | `ServerState.ProtectStateDirectoryIfShared` restricts the `server` state folder (bootstrap token, device registry, LAN certificate) to the current user and SYSTEM when it sits outside the per-user profile (custom `PARUX_DATA_ROOT`); Corporate and Standard Portable already did. Test: `ServerStateFolderProtectionTests`. Review follow-up: the restriction is applied only to the PaRuX state folder and is skipped (returns "not applicable") for user roots such as the profile, `%APPDATA%`, Documents or Desktop; a failure (for example FAT/exFAT without ACLs) is surfaced through `TokenProtectedForCurrentUser` instead of aborting startup. Residual: `lan-certificate.pfx` still has an empty password (it is protected by the folder ACL only, not by DPAPI), and the default profile location relies on the inherited per-user ACL. |
| SEC-F12 | Partial | `RuntimeDigestPins` + `runtime-digest-pins.json`: when a reviewed pin exists for (repository, asset name) the digest GitHub advertises must equal it or `ValidateAsset` refuses the asset; a missing/malformed advertised digest was already refused. Two pins ship (the already-reviewed llama.cpp b12282/b12283 CPU archives from `packaging/llama-cpu-archive.lock.json`). Test: `RuntimeDigestPinTests` (mismatch, match, no pin, missing digest, shipped file). Review follow-up: a pin file that exists but cannot be read, is not an object with a `pins` array, or holds a malformed pin for the requested asset now fails closed (test `StrictLockShapeAndPinsRound3Tests`). Residual: every other runtime asset (CUDA/Vulkan llama.cpp builds, ComfyUI, ExLlamaV3) still trusts the GitHub-advertised digest; pins need a reviewer to hash each asset and are not signed separately from the PaRuX build. |
| SEC-F13 | Fixed (unit-tested) | `SafeArchiveExtractor` now also enforces an entry-count limit (100,000; checked from the central directory first), a total compression-ratio limit (200:1, judged only above 32 MiB of output) on top of the existing byte quota, traversal, ADS/reserved-name, symlink-entry and reparse-point checks. The game Download Manager portable-ZIP path goes through the same extractor (it already had entry-count, duplicate, symlink and expanded-size checks). `ManagedSourceArchive` no longer extracts by itself: it downloads with a 512 MiB cap, extracts to a staging folder through `SafeArchiveExtractor` (2 GiB, 50,000 entries), requires exactly one top-level folder and promotes it atomically, leaving no partial tree on failure. `MediaCompanionFetcher.MoveIntoPlace` discards a companion with no pinned or a wrong SHA-256, and `MediaCompanionRegistry` refuses a `.pt`/`.pth` companion that has a downloadable source (such files stay a manual install). Tests: `ArchiveQuotaSecurityTests` (entry count, zip bomb, zip slip, junction in destination, source-archive layout/symlink/count/bomb), `SafeArchiveExtractorTests`, `VerifiedDownloadSecurityTests`. Verified by reading: managed model downloads and the external model import accept only `.gguf`/`.safetensors` (`ModelDownloadProvenanceManifestStore.IsSafeFileName`, importer `*.gguf`), and the LoRA installer already refuses pickle; the product exposes no user override for pickle files, so none was added. Review follow-up: the extractor's reparse-point check can be limited to the PaRuX-owned tree (source archives check only their staging folder, so a data root under a junction or OneDrive works; the default and the game path still check every ancestor); source archives skip and report symlink and case-colliding entries (traversal is still refused) and promote by moving the old tree aside, moving the new one in, deleting the old one and rolling back on failure (this is a rollback-safe swap, not a single atomic rename); user-chosen game ZIPs are judged by their real expanded size against the 12 GB budget and free space, not by the 200:1 ratio, with a 200,000-entry cap and actionable messages. Tests: `ManagedSourceArchiveRound3Tests`, `WorkspaceAndGameArchiveRound3Tests`. Residual: a user-chosen Hugging Face GGUF/safetensors download without an LFS digest is still reported as "unverified" rather than refused (it is not a PaRuX-pinned download); GitHub commit source archives are bound by the commit id in the URL, not by a content hash. |
| SEC-F14 | Fixed (unit-tested) | `SkillPermissionPolicy` is default-deny: only a short allowlist of read-only or owner-confirmed PaRuX tools (`git`, `memory`, `parux_desktop_*`, `parux_kb_*`, the three document writers) and the already-classified privileged prefixes are known; any other name (`bash`, `powershell`, `cmd`, MCP tool names, typos) is treated like `*` and passes only when every privileged permission is granted. Test: `SkillUnknownToolPolicyTests`. Behaviour change: an imported skill or plugin that lists such a name is rejected unless granted every permission. Review follow-up: default-deny is enforced on create, import (including plugin import) and execution only. Restoring a backup or loading an existing database keeps the skill and quarantines it (`SkillRegistryService.List` disables it and sets `StatusReason`; enabling it needs every permission granted, which lifts the quarantine); a privileged tool without its permission still fails a restore as before. Tests: `SkillPermissionPolicyTests.Restore_quarantines_a_skill_with_an_unknown_tool_instead_of_rejecting_the_backup` and `Restore_still_rejects_...`. |
| SEC-F15 | Partial | A workspace root can no longer be a drive root, the whole user profile, a Windows/Program Files folder, a credential store folder or PaRuX's own data folder. The credential-name match (`Vault`, `wallet`, `Ethereum`, ...) now applies only inside the user profile, AppData and ProgramData, or to dot-directories such as `.ssh`, so `D:\dev\Vault` is accepted while `%APPDATA%\...\wallets` is refused (`AgentRepositoryAuthoritySetStore.RejectUnsafeWorkspaceRoot`, applied to the primary and additional repositories). Test: `WorkspaceRootSafetyTests`. Residual: the AppContainer ACEs that `WindowsCodingSandbox` adds to the workspace are still not removed when a task ends (sandbox code not changed here). |
| SEC-F16 | Not done (proposal written 2026-11-14) | Proposed fix: set `EngineSettingsBuilder.ListenEndPoints` / `DhtEndPoint` explicitly (a loopback-only or outbound-only endpoint map for a download-only job) and refuse to start a transfer while the Internet switch is off; both need a real swarm to prove that peers still connect, and gating on the Internet switch changes product behaviour (model downloads are not gated either), so neither was applied. The embedded torrent engine still uses MonoTorrent's default listener/DHT and, like model downloads, is not gated by the Internet switch; binding it outbound-only cannot be proven without a real swarm and was not attempted. It remains an explicit user job, blocked in Gaming and Corporate modes. |
| SEC-F17 | Not done (proposal written 2026-11-14) | Proposed fix: issue a 1-year certificate, have `RemoteAccessService` regenerate it 30 days before expiry, publish the new SHA-256 fingerprint to already paired devices over the existing authenticated channel so Android can replace its pin without a re-pair, and keep the old pin valid for one overlap period. Needs a real-device pairing run. The LAN certificate keeps its 5-year validity; shortening it only helps with a rotation and re-pair flow (the Android client pins the fingerprint), which needs a real-device check. |
| SEC-F21 | Fixed (unit-tested with a real loopback listener; no real MCP server run) | MCP OAuth callback (2026-11-14 review): `McpOAuthCoordinator` ended the flow on the first request that reached its one-shot loopback listener, whatever its path, method or `state`, so a local process or a web page probing loopback ports could end the flow early with a bogus code or an `error`. PKCE binds a code to the verifier held by the SDK, so an injected code could not be exchanged (denial of the flow, not account takeover), but the callback now also requires GET, the exact callback path and the `state` PaRuX sent (read from the authorization URL, compared in constant time); anything else gets a 400 and the wait continues until the timeout. Tests: `McpOAuthCallbackStateTests`. Scopes: `ClientOAuthOptions.Scopes` is the user-entered list, or null, in which case the SDK requests what the server's challenge or metadata advertises; the scope list is therefore server-chosen unless the person narrows it in the server settings. Proposed follow-up (not done, UI work): show the scopes the authorization server asked for before the browser opens and refuse `*`-style wildcard scopes unless confirmed. |
| SEC-F18 | Needs real-device/external check | Layer-3 packet capture and firewall-block proof not run. |
| SEC-F20 | Accepted (informational) | Identity data is public by design (signing certificate, funding link); no change. |

## Scanner results (2026-11-13)

- `gitleaks detect --no-banner --redact` with the repo's `.gitleaks.toml` (gitleaks 8.30.1, full history, 2573 commits, plus a working-tree `--no-git` pass): the first run reported 3 `generic-api-key` findings, all in test fixtures (`GameSaveHookPresenterAndIgdbTests.cs` lines 151-152: a synthetic `abcdefghij1234567890` token reply; `MediaPrewarmAndSamplingTests.cs` line 361: a public model file name flagged by entropy). They were allowlisted by exact path and line pattern in `.gitleaks.toml`; the rerun reports 0 leaks in both modes. No secret value was printed or recorded.
- `dotnet list PaRuX.sln package --vulnerable --include-transitive` after `dotnet restore PaRuX.sln` against nuget.org: no vulnerable direct or transitive packages in any of the 11 projects (App, Contracts, Intelligence, Server, Server.Tests, Cli, UpdateHelper, WinMlWorker, UITests, RuntimeStub, WinMlWorkerStub). The Android Gradle dependency check was not run.
- `tools/check-public-safety.ps1`: OK.

## Real-engine installs that must still be exercised before release

None of the following was run on a real machine: Avatar engine install (insightface 0.7.3 sdist build, LatentSync run), Speech (Kokoro, spaCy model wheel), Cutout, LoRA GGUF conversion, 3D, the Diffusers image engine, the ExLlamaV3 pack (hashed torch closure plus unlocked wheel dependencies), CPU and CUDA torch closures on a clean venv, venv recreation when the Python minor differs, an Android pairing run that starts, shows and cancels a held Autopilot run, and the desktop Approve/Cancel list with a real phone.

## Verification of this remediation round (2026-11-13)

Focused xUnit only (no UI tests, no GUI app, no real engine installs): the eight new test classes pass (107 cases) and the related regression filter (skills, archives, paired devices, web-session route fixture, media companions, Autopilot, repository authority, runtime artifacts, torch, speech, training lock, plugin bundles, runtime install, portable games, LoRA, ExLlama) passed 1121 of 1122 (1 skipped, a real-engine Cutout test). The full suite was not run.
