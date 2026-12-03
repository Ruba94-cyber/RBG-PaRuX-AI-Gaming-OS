# PaRuX development status

Current checkpoint: 2026-12-03. Evidence is tied to the revision or matched changes listed below.
**NOT READY.** A technical APK exists; there is no current complete, unsigned release candidate.

Start with the [canonical execution plan](../PARUX_EXECUTION_PLAN.md), then the
[gap register](MASTER_GAP_REGISTER.md) and [requirements traceability](REQUIREMENTS_TRACEABILITY_MATRIX.md).
The historical reconciliation currently contains 669 input rows, of which 540 await current
review. Inputs overlap and include non-requirements; they are not a completion denominator.

| Area | Verified this cycle | Remaining gate |
|---|---|---|
| Retrieval and attachments | `f1babc82`: 217 Linux regressions for Core PowerPoint extraction and cache eligibility; `7d20ce8f`: shared visible slide extraction linked into desktop Chat, 130 compiled Linux cases | Bounded native decoder, legacy formats, native citation and interactive WinUI/Office acceptance |
| Gaming | `bc6f2c0c` and `771d2dac`: read-only owner restore preview and Windows button-label UX, 104 combined Linux tests; `336f075a`: exact content fingerprint, 58 selected Linux tests | Failure-safe scoped restore, native WinUI, real controllers, Playnite/HDR and game lifecycle |
| Corporate | `a4cd32a0`: exact next-page and final verification control, 48 scoped Linux PASS and separate current 30,000-page real synthetic PDF/SQLite run. `aea9cf9c`: fresh same-model RAM admission after failed Vulkan, 84 scoped Linux PASS | Actual clean, non-admin Windows package, offline use, restrictive policies and 8/16 GB memory recovery |
| Local Chat and API | Provider replies and diagnostic paths bounded; 167 Local API and 150 combined Chat/journal tests pass | Real model/provider, native environment and performance confirmation still required |
| Desktop voice | `e84c0bb2` + `d8e3dc6c`: correctly paired PCM transport/WinRT sink and exact-source opt-in fixture; 63 selected Linux tests and official SDK compile pass | Native interactive speaker test; Settings stays buffered by default with a per-visit experimental streaming option |
| Pairing and deployment | `9b1f9a07`, `79ed66b2`, `65afbb76`: 56 combined Linux tests for durable pairing, archive promotion, portable install cleanup, journal and chat; independent 15-run journal contention check | Native LAN/tunnel, packaging, storage, real game lifecycle and phone NOT RUN |
| Android | [`5d6915bb` exact technical unsigned APK](validation/ANDROID_CAMERA_16K_UNSIGNED_2026-12-03.md), two byte-identical clean offline builds, 167 Release JVM passes, both static 16 KiB checks pass on 12 native members. CameraX 1.4.2 repairs the earlier ELF failure; no matches for 121 resolved Maven coordinates in the scoped OSV response | Physical 16 KiB phone and camera/QR, actual paired Core, full artifact audit and signing |
| Windows packaging | `0095fd63`: exact source- and hash-bound unsigned build scripts verified at the source/tool level | Native MSI and Corporate package build and lifecycle, before any signing |
| Managed post-integration checks | `3d7808e4`: 492 Linux Release PASS and one explicit Windows skip across 50 named classes; subsequent scoped results at `a4cd32a0` (Corporate PDF, model/layout recheck), `9d7d9b02` (private repository stage) and `ba417dc4` (mobile media availability) tracked separately in [test results](TEST_RESULTS.md) | No whole mandatory suite, native device acceptance or coverage claim |
| Regression and coverage | [1,843 PASS and 2 SKIP](TEST_RESULTS.md) in exact managed coverage subset at `202bfba4`; [80.96% scoped branches](validation/BRANCH_COVERAGE_BASELINE_2026-12-02.md). Earlier full Linux attempt aborted after 3,338 PASS / 57 FAIL / 6 SKIP. Separate v4 at `514b9d8c` attempted all 172 shards: 17,841 PASS / 143 FAIL / 94 SKIP, three shard results inadmissible and 344 cases unaccounted. Separate `27620511` attempt: 18,012 PASS / 131 FAIL / 99 SKIP, two inadmissible shard results and 235 of 18,477 cases unaccounted; focused repairs are distinct | Full mandatory suite, repaired reruns, 90% critical branch target and native evidence |
| BIC Chat context and incremental indexing | `6aaadef1`, `023eb60f`: bounded Chat projection that retains corrections and tombstones; overlapping writes cannot publish an older same-Core repository snapshot. Combined tranche 183 managed PASS | Actual model and full candidate proof; larger corpus and cross-process behavior not inferred |
| Build warnings | Clean managed `cfda95ee` Release: 612 emissions at 592 distinct file/span/ID sites (251 production, 341 tests); 352 are Windows API compatibility sites. Clean `514b9d8c` repeats the build at 609 emissions and zero errors following the three unsuppressed Candidate proof fixes (`c9b90466`) | Resolve or justify remaining warnings with current whole-build evidence; do not infer WinUI/native results or suppress the platform warning group |
| Security / performance | [Historical security review](SECURITY_REVIEW.md); [performance evidence and acceptance](PERFORMANCE_REPORT.md); matched FPS evaluator tested with synthetic data only | Current artifact-wide audit and actual repeatable Windows performance results |

The widened `718071d3` instrumented selection recorded **1,990 passes,
0 failures, 5 explicit skips** and 3,236/4,030 branches (80.30%) for six
Core patterns. The earlier five-pattern `d812fae4` measured 3,107/3,846
(80.79%) on a smaller denominator. The 90% numeric gate still fails;
full mandatory acceptance, physical Windows and other native checks are
separate. See [test results](TEST_RESULTS.md).

The clean `d196a556` rerun retained 3,236/4,030 (80.30%) but
returned 1,989 managed passes, one mod fixture failure and five skips.
The 191-test focused correction separated capped enumeration from a
known blocker; it does not retroactively pass that run. Related 178 scoped
passes verify earlier failed document reprocessing and exact controller status.
The keyboard Help focus fix was API type-checked and its FlaUI fixture
cross-compiled; full desktop XAML compilation and UI runtime remain native gates.

The clean expanded `deff1048` selection recorded **2,025 PASS,
0 FAIL, 5 explicit SKIP**, with **3,284/4,034 branches (81.41%)**, still below
the 90% gate. This adds 15 covered branches to the prior `de450cfc` diagnostic
at the same denominator. Managed Playnite restoration and Corporate starter
selection fixes passed a separate 100-test selection. Those are not native acceptance.

Test counts above represent overlapping selections at different revisions; do not add them.
Known Linux platform and fixture boundaries are retained in the evidence; they are not Windows passes.
See the [test plan](TEST_PLAN.md) and [known issues](KNOWN_ISSUES.md).
Use the [release readiness dashboard](RELEASE_READINESS.md) for the remaining final gates.
No GitHub Actions, new release, final signing, or definitive tag was used for this checkpoint.
