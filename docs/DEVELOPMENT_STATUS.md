> **Reference, not a plan.** The only plan and the current status are in [PARUX_EXECUTION_PLAN.md](../PARUX_EXECUTION_PLAN.md); where this file disagrees, the plan wins. This file is kept as dated detail and history.

# PaRuX development status

Current checkpoint: 2026-12-05. Evidence is tied to the revision or matched changes listed below.
**NOT READY.** A technical APK exists; there is no current complete, unsigned release candidate.

Start with the [canonical execution plan](../PARUX_EXECUTION_PLAN.md), then the
[gap register](MASTER_GAP_REGISTER.md) and [requirements traceability](REQUIREMENTS_TRACEABILITY_MATRIX.md).
The latest 5 December reconciliation reviewed 10 historical Corporate,
native QA, GPU and repository indexing rows. Seven await native evidence
and three remain open for further work or measurement. No requirement was
excluded or closed in this pass.
Of 669 historical inputs, 465 still await review. Inputs overlap and include
non-requirements; this is audit review, not release progress or a count of
missing functions. Use `python3 tools/export-gap-audit.py --summary` for current
counts.

| Area | Verified this cycle | Remaining gate |
|---|---|---|
| Retrieval and attachments | `f1babc82`: 217 Linux regressions for Core PowerPoint extraction and cache eligibility; `7d20ce8f`: shared visible slide extraction linked into desktop Chat, 130 compiled Linux cases | Bounded native decoder, legacy formats, native citation and interactive WinUI/Office acceptance |
| Gaming | `bc6f2c0c` and `771d2dac`: read-only owner restore preview and Windows button-label UX, 104 combined Linux tests; `336f075a`: exact content fingerprint, 58 selected Linux tests | Failure-safe scoped restore, native WinUI, real controllers, Playnite/HDR and game lifecycle |
| Corporate | `a4cd32a0`: exact next-page and final verification control, 48 scoped Linux PASS and separate current 30,000-page real synthetic PDF/SQLite run. `aea9cf9c`: fresh same-model RAM admission after failed Vulkan, 84 scoped Linux PASS | Actual clean, non-admin Windows package, offline use, restrictive policies and 8/16 GB memory recovery |
| Local Chat and API | Provider replies and diagnostic paths bounded; 167 Local API and 150 combined Chat/journal tests pass | Real model/provider, native environment and performance confirmation still required |
| Desktop voice | `e84c0bb2` + `d8e3dc6c`: correctly paired PCM transport/WinRT sink and exact-source opt-in fixture; 63 selected Linux tests and official SDK compile pass | Native interactive speaker test; Settings stays buffered by default with a per-visit experimental streaming option |
| Pairing and deployment | `9b1f9a07`, `79ed66b2`, `65afbb76`: 56 combined Linux tests for durable pairing, archive promotion, portable install cleanup, journal and chat; independent 15-run journal contention check | Native LAN/tunnel, packaging, storage, real game lifecycle and phone NOT RUN |
| Android | [Exact `05da06c1` technical unsigned APK](validation/ANDROID_CONFIRMED_CHAT_UNSIGNED_2026-12-04.md): 171 JVM passes, zero lint errors and 12/12 native alignment checks. Fresh scoped Maven advisory scan has no matches; previous byte-identical results are bound to older artifacts. | Physical 16 KiB device, camera/QR, live paired Core, complete artifact audit and signing |
| Windows packaging | `0095fd63`: exact source- and hash-bound unsigned build scripts verified at the source/tool level | Native MSI and Corporate package build and lifecycle, before any signing |
| Managed post-integration checks | `3d7808e4`: 492 Linux Release PASS and one explicit Windows skip across 50 named classes; subsequent scoped results at `a4cd32a0` (Corporate PDF, model/layout recheck), `9d7d9b02` (private repository stage) and `ba417dc4` (mobile media availability) tracked separately in [test results](TEST_RESULTS.md) | No whole mandatory suite, native device acceptance or coverage claim |
| Regression and coverage | [Exact `9ccb5253` broad run](validation/MANAGED_LINUX_BROAD_2026-12-03.md) accounted for all 19,253 rows: 19,094 PASS / 0 FAIL / 159 explicit SKIP. The separate [expanded critical subset](validation/BRANCH_COVERAGE_BASELINE_2026-12-02.md) had 2,131 PASS / 0 FAIL / 6 explicit SKIP and 76.98% branch coverage across seven type patterns. Neither proves candidate acceptance. | Run the mandatory native and package lanes, verify newer source, and improve measured critical branch coverage to 90% |
| BIC Chat context and incremental indexing | `6aaadef1`, `023eb60f`: bounded Chat projection that retains corrections and tombstones; overlapping writes cannot publish an older same-Core repository snapshot. Combined tranche 183 managed PASS | Actual model and full candidate proof; larger corpus and cross-process behavior not inferred |
| Build warnings | Clean managed `cfda95ee` Release: 612 emissions at 592 distinct file/span/ID sites (251 production, 341 tests); 352 are Windows API compatibility sites. Clean `514b9d8c` repeats the build at 609 emissions and zero errors following the three unsuppressed Candidate proof fixes (`c9b90466`); exact `0ae54277` reported 585 emissions and zero errors (565 distinct file/span/ID sites: 231 source, 334 tests; 348 platform-compatibility sites) | Resolve or justify remaining warnings with current whole-build evidence; do not infer WinUI/native results or suppress the platform warning group |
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
