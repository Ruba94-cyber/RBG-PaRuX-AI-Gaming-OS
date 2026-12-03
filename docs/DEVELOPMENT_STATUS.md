# PaRuX development status

Current checkpoint: 2026-12-03, source revision `336f075a535f86fdfea4b571149c55928edbc619`.
**NOT READY.** A technical APK exists; there is no current complete, unsigned release candidate.

Start with the [canonical execution plan](../PARUX_EXECUTION_PLAN.md), then the
[gap register](MASTER_GAP_REGISTER.md) and [requirements traceability](REQUIREMENTS_TRACEABILITY_MATRIX.md).
The historical reconciliation currently contains 669 input rows, of which 621 await current
review. Inputs overlap and include non-requirements; they are not a completion denominator.

| Area | Verified this cycle | Remaining gate |
|---|---|---|
| Retrieval | `ccbcd5b5`: typed archive citations, real ZIP and SQLite migration; 223 selected Linux tests | Bounded native decoder, legacy formats, native scheduling and citation UI |
| Gaming | `bc6f2c0c` and `771d2dac`: read-only owner restore preview and Windows button-label UX, 104 combined Linux tests; `336f075a`: exact content fingerprint, 58 selected Linux tests | Failure-safe scoped restore, native WinUI, real controllers, Playnite/HDR and game lifecycle |
| Corporate | `e19eec45`: retry the same model once after releasing idle PaRuX retrieval on a measured refusal; 104 selected Linux tests | Actual clean, non-admin Windows package, offline use, restrictive policies and 8/16 GB memory recovery |
| Android | `878ce334`: exact unsigned technical APK, 103 Gradle unit tests, package and SHA verified | Install and pair a physical phone with the candidate Core |
| Windows packaging | `0095fd63`: exact source- and hash-bound unsigned build scripts verified at the source/tool level | Native MSI and Corporate package build and lifecycle, before any signing |
| Regression and coverage | [1,042 selected, passing Linux tests](validation/CONTINUATION_REGRESSION_2026-12-03.md) at `0095fd63`; [69.46% scoped branch coverage](validation/BRANCH_COVERAGE_BASELINE_2026-12-02.md) at `22b87d7b` | Full mandatory suite, higher critical branch coverage, and freshly bound evidence |
| Security / performance | [Historical security review](SECURITY_REVIEW.md); [paired FPS evaluator](validation/GAMING_FPS_MATCHED_CAPTURES.md) tested with synthetic data only | Current artifact-wide audit and actual repeatable Windows performance results |

Test counts above represent overlapping selections at different revisions; do not add them.
Known Linux platform and fixture boundaries are retained in the evidence; they are not Windows passes.
Use the [release readiness dashboard](RELEASE_READINESS.md) for the remaining final gates.
No GitHub Actions, new release, final signing, or definitive tag was used for this checkpoint.
