# Current test results

Current scoped Linux diagnostic: source `17e3150acd7602527458acc2b81957286c6b0039`.
**Not a release acceptance pass.** This is standard Release Core compilation and xUnit,
not a desktop, native package, real game/controller or connected-provider run.

| Check | Source | Outcome |
|---|---|---|
| Expanded Linux diagnostic, prior exact fragment scope plus new tests and Playnite/save sync | `17e3150a` | 1,186 executed, **1,185 passed, 1 failed, 0 skipped** in 43 seconds of fixture execution |
| Windows-specific busy folder behavior under Linux | `17e3150a`, compared with independent older assembly based on `a97cbcd1` | Exactly the same Playnite busy-folder test failed on both (Linux allowed the rename). The assertion was retained. **Windows behavior NOT RUN.** |
| New bounded Aniki archive checks | `17e3150a` | Eight new tests passed within the above run; actual install/theme/game not run |
| Earlier Linux focused regression including interrupted portable install retry | `30e6c4b4` | 1,001/1,001; this separate selection used exact-match class delimiters and omits some wider fragments |
| Scoped voice and rendered prompt integration | `bb471af1` | 182/182; the earlier attempt recorded one source-wiring assertion failure retained in private logs, then strengthened guard and wiring checks verified without dropping the test |
| Source/receipt/package tools | `a2450795` | 73/73 Python tests. Actual APK-only intake is BLOCKED and all three Windows evidence lanes are NOT RUN |
| Current Android artifact | `878ce334` | Actual unsigned APK built and inspected, 103/103 Gradle unit tests. Phone and paired Core NOT RUN |
| Managed feature branch coverage | `51d71f4a` | [2,515 / 3,470 (72.48%)](validation/BRANCH_COVERAGE_BASELINE_2026-12-02.md), below 90%; instrumented TRX 1,185/1,185. This selection omits only the named Playnite folder-lock diagnostic above. |
| Scoped managed Python wheel admission and Aniki policy | `51d71f4a` | Portable lane 75/75. Wider run 109 PASS / 2 FAIL; both Linux Windows-path formatting assertions also fail unchanged on older `a97cbcd1`. No native uv install, engine execution, or actual Aniki installation was tested. |

Executed counts overlap; never add them. Windows-specific emulator-path diagnostics
also retain their own earlier failures and comparison evidence. .NET build warnings
include platform-specific analysis on Linux and other code/fixture warnings; not all
warnings are resolved or adjudicated. No source-only WinUI C# check establishes a native run.

See the [test plan](TEST_PLAN.md), [current gate verdict](RELEASE_READINESS.md)
and [historical Windows runs](QA_EVIDENCE.md) for their separate scopes.
