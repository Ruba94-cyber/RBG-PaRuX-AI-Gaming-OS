> **Reference, not a plan.** The only plan and the current status are in [PARUX_EXECUTION_PLAN.md](../PARUX_EXECUTION_PLAN.md); where this file disagrees, the plan wins. This file is kept as dated detail and history.

## Current development checkpoint (2026-12-04)

**Not release-ready.** An unsigned Android technical build was produced, not a complete candidate set. Windows acceptance has not run on this source.
See the [current development status](DEVELOPMENT_STATUS.md), [master gap register](MASTER_GAP_REGISTER.md) and [traceability matrix](REQUIREMENTS_TRACEABILITY_MATRIX.md)
for this tranche. The 4.1.0 material below is historical; the December 1 execution
plan records the later signed 4.10.0 release, which does not certify subsequent main changes.

| Gate | Current evidence |
|---|---|
| Requirements and gap closure | Reconciliation in progress; no full mandatory totals yet |
| Selected automated tests | [Latest completed broad Linux diagnostic](validation/MANAGED_LINUX_BROAD_2026-12-03.md) at `9ccb5253`: all 19,253 rows accounted for in 180 shards, 19,094 PASS, 0 FAIL and 159 explicit SKIP. Runner is **INCOMPLETE** because of explicit skips; the older `6fdf4592` failure remains recorded. Native and mandatory acceptance remain open. |
| Critical branch coverage | [Latest scoped Linux diagnostic](validation/BRANCH_COVERAGE_BASELINE_2026-12-02.md): 4,013/5,213 branches (76.98%) at `9ccb5253` with an expanded seventh type pattern for legacy slide proof; 2,131 PASS, 0 FAIL and 6 explicit SKIP. The 90% numeric gate still fails; the older six-pattern result is not directly comparable. Earlier exact diagnostics used different filters or denominators. No candidate or 90% acceptance. |
| Native Windows, Corporate clean PC and Gaming hardware | Not verified on current source; Corporate archive-bound results and a host prerequisite inventory are available |
| Android companion | [Exact `05da06c1` unsigned APK](validation/ANDROID_CONFIRMED_CHAT_UNSIGNED_2026-12-04.md): 171 Release JVM passes, zero lint errors and all 12 16 KiB ELF/ZIP checks PASS. Older scoped dependency advisory/reproducibility reports apply to their own bytes only. Real device, camera and paired Core NOT RUN. |
| AI cloud scope | Local inference remains the default and no remote chat fallback is enabled. Desktop Settings now describes only the explicit credential catalogue check. The separately controlled manual-remote consent and delivery path is open; no live-provider sign-off. |
| UX, security audit and performance | No current release-wide sign-off. The .NET Core dependency audit reported no vulnerable NuGet dependencies for the tested package graph; it does not cover WinUI, Android, native assets or product behavior. The separately queried Android graph returned the [Guava advisory](https://osv.dev/vulnerability/GHSA-xxph-c9ww-hj94) in the historical unsigned APK; the `05da06c1` resolved 121-coordinate graph received a separate complete fresh OSV response with no matches. The current resolved managed Core graph likewise returned no package matches in its separate NuGet query. See [scoped receipts](SECURITY_REVIEW.md#current-scoped-dependency-evidence-4-december-2026). Native binaries, license clearance, reachability and the full security gate remain open |
| Artifacts and signing handoff | `05da06c1` exact technical Android artifact checked unsigned status, digest and static native alignment. The two byte-identical builds apply only to `5d6915bb`. Actual pre-signing inventory matches the APK receipt but is BLOCKED (exit 1): the same-source Windows MSI and Corporate ZIP inputs are absent. Paired-device acceptance, native Windows packages, complete candidate and signing handoff remain open. See [pre-signing inventory](../tools/validation-runs/PRE-SIGNING-INVENTORY.md) and [signed APK preflight](validation/ANDROID_SIGNED_PREFLIGHT.md). |

## Candidate evidence dashboard

```sh
python3 tools/release-readiness-dashboard.py docs/release-evidence.json
```

Exit 0 means verified on the supplied ledger, 1 means valid but incomplete,
and 2 means invalid evidence. The CLI refuses ambiguous duplicate JSON keys,
invalid Unicode, non-finite numbers and inputs beyond the size or nesting
bounds, without producing a dashboard for invalid input.

The current ledger links additional [canonical mandatory gates](REQUIREMENTS_TRACEABILITY_MATRIX.md#canonical-candidate-gates-best-in-class-tranche), but is not a counted baseline. Before marking
it frozen, reconcile the complete mandatory list against the canonical plan
and scope decisions. Use one check per requirement, gap or test, mark
`NOT APPLICABLE` with a reason, and tie each `PASS` or `FAIL` to the same candidate SHA
and inspectable evidence. A failed result from another revision, or one without
an evidence reference, cannot count as an executed candidate test. An unfrozen denominator produces no completion
percentages. For a frozen, identified candidate, overall readiness is the
share of the 12 mandatory gate categories fully verified. An unresolved
category cannot be outweighed by extra passing tests in another. The dashboard
lists unverified categories and distinguishes pass rate among executed tests
from mandatory test execution. Even if every listed test passed, the mandatory-test
gate still requires `criticalBranchCoverage`: exact branch counts (`covered`, `total`),
the candidate's full `commit`, an inspectable `evidence` reference for the reviewed
critical scope, and `reportSha256`, the lower-case SHA-256 of the original Cobertura
XML. Supply that unchanged report with `--critical-coverage-report`. A missing
report blocks the gate; wrong bytes, invalid XML or mismatched branch counts are
invalid evidence. Candidate validation also recounts the integer branch fractions
from the individual method lines in the [pinned Coverlet reporter](https://github.com/coverlet-coverage/coverlet/blob/v10.1.0/src/coverlet.core/Reporters/CoberturaReporter.cs).
A summary-only XML cannot satisfy the gate, even with matching bytes and totals.
The unchanged report must also match a separate, SHA-256-pinned critical
branch scope for that candidate. Its version 1 JSON has `scopeVersion`,
`candidateCommit`, and `classes`. Each class row is the exact Cobertura
`package`, `class`, `file`, and positive integer `branches` denominator.
To prepare a proposed inventory, run
`python3 tools/validation-runs/check-branch-coverage.py coverage.cobertura.xml --emit-inventory`
and review its `branchInventory` against the full intended critical scope
before approval. An absent scope blocks the gate; missing, additional,
duplicate or mismatched class rows cannot be credited. This verifies the
reported class set and denominators, not producer authenticity or whether
the independent review chose the right code. An exact ratio below 90%
fails; rounding cannot pass it.
The optional `linuxDiagnostics` section shows actual development runs with
their own commits and counts. It does not fill candidate coverage, count
toward candidate gates or certify a native result, even on the same SHA.
An incomplete diagnostic stays incomplete; explicit skips never count as
passes.

For a frozen ledger, supply the independently reviewed catalog and the exact
SHA-256 recorded at scope approval (do not derive the expected digest from an
unreviewed or regenerated file at evaluation time):

```sh
python3 tools/release-readiness-dashboard.py candidate-evidence.json \
  --scope-catalog reviewed-scope.json --scope-sha256 "$APPROVED_SCOPE_SHA256" \
  --critical-coverage-report coverage.cobertura.xml \
  --critical-coverage-scope reviewed-branch-scope.json \
  --critical-coverage-scope-sha256 "$APPROVED_BRANCH_SCOPE_SHA256"
```

The version 1 catalog has a `scopeVersion` of 1 and a `checks` array. Every entry
has its stable `id` and `gate`; only an approved exclusion has `excludedReason`,
which must agree with the ledger's `NOT APPLICABLE` reason. The ledger may not
omit or add rows, move a check to another gate, or introduce an exclusion not
approved in the catalog. Review the catalog against the full canonical scope
before pinning it, and repeat review if the catalog changes. No such catalog
has been approved for the current draft. The dashboard checks those bindings,
the ledger fields and the arithmetic; it does not authenticate approval, verify that the coverage XML was produced by
that candidate, or establish that the collection used the approved critical scope.
Keep the exact test run and scope evidence alongside the file. Exit code 1 means `NOT READY`; the tool does not run tests,
sign packages, or publish anything.

> **2026-11-25:** the Standard Portable distribution is discontinued; the portable rows and paragraphs below are historical. Distributions: MSI, Corporate Lite (portable), APK.

# Release readiness

**Verdict: PUBLISHED AS BETA PRE-RELEASE, NOT ALL GATES MET.** `v4.1.0` (commit `348a433c`) was published on GitHub on 2026-11-10 as a pre-release at the owner's instruction, after green xUnit, green FlaUI regression and verified packages. The gates below that are PARTIAL remain open and must not be described as passed. Evidence: [QA_EVIDENCE.md](QA_EVIDENCE.md), [RELEASE_CANDIDATE_4.1.0.md](RELEASE_CANDIDATE_4.1.0.md).

Updated 2026-11-10.

**Post-release source work (NOT part of any published 4.1.0 archive):** `3ddfd0a`, `d6c1abc`, `e88b428`, `31c05b8`, `764fbbe`, `4d14fe0` hardened Corporate Lite packaging, added optional local ONNX reranker and explicit strict offline acceptance, updated the canonical plan and corrected public README status. These changes are not yet compiled or tested on Windows and were not signed or released. The earlier successful xUnit/FlaUI results are for the previous tested tree; they do not automatically validate later commits. The next native gate is a full model-containing Corporate offline ZIP with `-RequireReranker`, clean extracted package and `tests/corporate/measure-corporate-lite.ps1 -EnforceAcceptance`. Passing this smaller corpus test does not certify 30,000-page PDFs, 8 GB machines or enterprise readiness.

**Further work since the previous source note (not included in the 4.1.0 beta):** Corporate Lite now pins baseline ONNX embedding/reranker assets and checks the official Qwen3-4B GGUF hash, offers a local file-presence/recheck surface, and has source tests plus an extracted-package smoke that must load the real ONNX engines. Strict Corporate acceptance requires the live engine loads, synthetic document retrieval, source-grounded Chat, and no observed non-loopback connections. A corrupted duplicate script tail was corrected before this checkpoint (single-builder guard added). **No current-source Windows build, xUnit, FlaUI, native execution, clean 8–16 GB test, benchmark or new signed package was run in this remote session.** See the latest `HANDOFF.md` and `PARUX_EXECUTION_PLAN.md`. The 4.1.0 release remains unchanged.

**Additional 10 November source tranche, not part of v4.1.0 beta:** Gaming's first-visit Steam/Epic/GOG detection is now opt-in with persistent skip and per-provider failure isolation; it refuses scans during active Gaming. A new FlaUI test for skip/persistence was authored but **not executed**. Corporate `ServerState.Publish` now uses fail-closed current-user ACL protection and refuses reparse points for portable Core tokens, with a source contract. These updates have **not** passed Windows build, real-game startup, low-spec Corporate, GPU/FPS, permissions/security or FlaUI regression gates. The published pre-release remains unchanged. See newest `HANDOFF.md` and `PARUX_EXECUTION_PLAN.md`.

**Further post-beta source work — portable distribution, NOT yet released:** The Standard ZIP builder now stages a hash-locked Qwen3-4B starter, CPU and Vulkan native inference engines, ONNX embedding and reranker, and .NET/WinUI self-contained Desktop/Core, with full-archive SHA256 verification and exact portable data-root markers. The direct EXE resolves colocated data even after relocation and a preexisting host install cannot supply missing models; Standard CPU fallback is source-implemented. The Corporate CPU build shell now uses a distinct stage and internal ZIP name, preventing it from overwriting the Standard Portable package; `-SkipPublish` rejects mismatched source/edition. Newly authored unit/source-contract tests and smoke code have not been run. **Current source may still fail Windows compile, PowerShell 5.1 parsing, native dependency loading or live AI/RAG tests.** No clean target PC/USB and no independent Windows QA; no new signatures/releases. Advanced media/training, game clients and Windows driver dependencies remain optional, and Corporate permission protection may reject FAT/exFAT USB volumes.

**Onboarding post-beta source, unverified:** the Standard Portable's packaged CPU engine can now appear in Runtime Manager, Component discovery and first-run readiness, and the starter-model screen recognizes the shipped GGUF without requiring a second download. Still needs Windows/FlaUI/restart verification. 

| Gate | Status | Basis |
|---|---|---|
| 1 Feature completeness | PARTIAL | 17 plan sections are SOURCE PARTIAL (written remotely, unit-tested only); per-section native checks are listed in `.ai/artifacts/native-verification-matrix.md` (local). Gaming parity gaps GAM-003..007 open |
| 2 UX/UI | PARTIAL | Real-app screenshots reviewed at 200% on 2560x1600 only; scaling 100/125/150%, 4K, TV, multi-monitor not tested (TV/second monitor need the owner's hardware) |
| 3 Stability | PARTIAL | P0 fixed: Core start when Windows reserves port 51123; onboarding profile switch blocked by detection fixed (QA-016) |
| 4 Performance | PARTIAL | [PERFORMANCE_BENCHMARKS.md](PERFORMANCE_BENCHMARKS.md): startup, RTX 5080 inference and Gaming VRAM release measured; in-game FPS, OOM recovery, CPU-only and RAG latency not run; open defects PERF-002/003 in the plan |
| 5 Security | PARTIAL | Static review (QA-017): 0 Critical / 0 High / 7 Medium; SEC-F03/F04/F06 fixed in `d81cf475`; F01, F02, F05 open; .NET 8 reached end of support in November 2026 (source retargeted to .NET 10 LTS on `chore/net10-migration`; packaging/acceptance re-runs pending); `dotnet list package --vulnerable` not run |
| 6 Testing | PARTIAL | At `5cdf56e3`: Server xUnit 13,068 pass / 0 fail (QA-024); FlaUI Regression 309/309 on a fresh publish (QA-025). Superseded by later FlaUI runs: 310/311 with one test fix, not rerun in full (QA-035), and 309/311 in an interrupted run (HANDOFF); a full rerun on the final source is pending. Earlier full runs showed 1-2 intermittent timeouts (QA-019/022). Real-app verification of the 17 SOURCE PARTIAL sections (REL-006) not done |
| 7 Packaging (MSI, Portable, Portable Corporate, APK) | PARTIAL | All four built locally as 4.1.0 ([RELEASE_CANDIDATE_4.1.0.md](RELEASE_CANDIDATE_4.1.0.md)); Portable/Corporate launch and relocation verified, APK runs on the emulator. MSI install/upgrade/uninstall NOT RUN (needs elevation by the owner); no clean-machine test. Only the v4.1.0 pre-release assets are published; later Corporate rebuilds are NOT released. The bundled Qwen3-4B build was chat-verified on CPU (QA-026). The published asset set differs between HANDOFF (NoModel zip) and the release inventory (NoModel zip plus Offline split); to reconcile (2026-11-13) |
| 8 Signing | PARTIAL | MSI Authenticode-signed with the owner's self-signed certificate and update envelope verified; APK signed with the release keystore (`apksigner` OK). Portable and Corporate zips and their EXEs are not signed (no signing step in the scripts). Self-signed certificate means SmartScreen warnings |
| 9 Documentation | PARTIAL | QA evidence, security review and this file current; README/feature matrix/release notes not refreshed |
| 10 Public readiness | NOT RUN | No screenshots or benchmark claims prepared; none may be asserted without evidence |

## Blocked on the owner's hardware
- TV 4K, second monitor, physical controllers, eGPU disconnect/reconnect, a low-spec PC for the Corporate profile, a physical Android device.

## Authorizations still needed
- Final approval before any tag push, GitHub release or distribution of installers.
