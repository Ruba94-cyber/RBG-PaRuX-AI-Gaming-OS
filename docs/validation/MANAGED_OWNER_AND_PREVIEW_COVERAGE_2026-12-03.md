# Scoped coverage for recent owner and document checks

The compiled Linux graph through `15c6e2dde71eedb2cf8be915ccae29d47a783121`
was instrumented with Coverlet 10.1.0. The focused run executed **93 tests**,
all passed, with zero reported skips. The test and instrumented Server
assemblies returned to their original digests after the run.

| Instrumented component | Covered branches | Interpretation |
|---|---:|---|
| First-run text starter eligibility | 22 / 24 | Pure fit and capability policy; not actual WinUI, runtime, model or hardware |
| Internal Microsoft owner acquisition | 123 / 132 | Synthetic owner/acquisition scope only, no registered provider, live approval or account |
| Bounded archive worker request | 28 / 32 | Request transport only; no decoder, process, or containment proof |
| Local workbook edit proposal | 145 / 206 | Selected in-process OpenXML workflows; no Excel or native desktop |
| Total for these four components | 318 / 394 (80.71%) | This distinct scope is still below 90% |

Use this evidence to target missed branches, not to replace the separate
[five-pattern critical diagnostic](BRANCH_COVERAGE_BASELINE_2026-12-02.md),
to combine overlapping tests, or to freeze the release denominator.
