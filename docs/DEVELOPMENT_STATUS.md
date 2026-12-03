# PaRuX development status

Current checkpoint: 2026-12-03, source revision `73efb1b2f0c898d03ad70ac4ce935ffbd7bf8e40`.
**NOT READY.** A technical APK exists; there is no current complete, unsigned release candidate.

Start with the [canonical execution plan](../PARUX_EXECUTION_PLAN.md), then the
[gap register](MASTER_GAP_REGISTER.md) and [requirements traceability](REQUIREMENTS_TRACEABILITY_MATRIX.md).
The historical reconciliation currently contains 669 input rows, of which 618 await current
review. Inputs overlap and include non-requirements; they are not a completion denominator.

| Area | Verified this cycle | Remaining gate |
|---|---|---|
| Retrieval | `ccbcd5b5`: typed archive citations, real ZIP and SQLite migration; 223 selected Linux tests | Bounded native decoder, legacy formats, native scheduling and citation UI |
| Gaming | `bc6f2c0c` and `771d2dac`: read-only owner restore preview and Windows button-label UX, 104 combined Linux tests; `336f075a`: exact content fingerprint, 58 selected Linux tests | Failure-safe scoped restore, native WinUI, real controllers, Playnite/HDR and game lifecycle |
| Corporate | `e19eec45`: retry the same model once after releasing idle PaRuX retrieval on a measured refusal; 104 selected Linux tests | Actual clean, non-admin Windows package, offline use, restrictive policies and 8/16 GB memory recovery |
| Desktop voice | `e84c0bb2` + `d8e3dc6c`: correctly paired PCM transport/WinRT sink and exact-source opt-in fixture; 63 selected Linux tests and official SDK compile pass | Native interactive speaker test; Settings playback remains buffered |
| Android | `878ce334`: exact unsigned technical APK, 103 Gradle unit tests, package and SHA verified | Install and pair a physical phone with the candidate Core |
| Windows packaging | `0095fd63`: exact source- and hash-bound unsigned build scripts verified at the source/tool level | Native MSI and Corporate package build and lifecycle, before any signing |
| Regression and coverage | [Current diagnostic: 1,185 PASS / 1 FAIL](TEST_RESULTS.md), same Linux folder-lock failure as older baseline; [earlier 1,042 selected PASS](validation/CONTINUATION_REGRESSION_2026-12-03.md) at `0095fd63`; [72.48% scoped branch coverage](validation/BRANCH_COVERAGE_BASELINE_2026-12-02.md) at `51d71f4a` | Full mandatory suite, higher critical branch coverage, and freshly bound evidence |
| Security / performance | [Historical security review](SECURITY_REVIEW.md); [paired FPS evaluator](validation/GAMING_FPS_MATCHED_CAPTURES.md) tested with synthetic data only | Current artifact-wide audit and actual repeatable Windows performance results |

Test counts above represent overlapping selections at different revisions; do not add them.
Known Linux platform and fixture boundaries are retained in the evidence; they are not Windows passes.
See the [test plan](TEST_PLAN.md) and [known issues](KNOWN_ISSUES.md).
Use the [release readiness dashboard](RELEASE_READINESS.md) for the remaining final gates.
No GitHub Actions, new release, final signing, or definitive tag was used for this checkpoint.
