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

## After the additional workbook workflow tests

At matching compiled source `70a8578261bf5bde2124201aeb042a6b73b316eb`,
the same four instrumented components measured **335/394 branches (85.02%)**.
Workbook coverage moved from 145/206 to **162/206**; all other counters stayed
unchanged. The instrumented selection added 12 workbook cases and includes
two newer installed-model presentation cases: **107 PASS / 0 FAIL /
0 explicit SKIP**. The cases use actual inert OpenXML workbooks and cover
turn admission, caller ownership, changed destination, cancellation,
shared strings and ordinary input correction. Test, Server and Contracts
assembly checksums matched after instrumentation. This directly comparable
narrower scope remains below 90%; the separate five-pattern scope and all
required native behavior still need evidence.

## After the benign trusted-adapter failure tests

The matching `18655437f957deafb94e6a6e969a9ea712a10e89` compiled graph
with both new exact-owner recovery cases produced **109 PASS / 0 FAIL /
0 explicit SKIP** in the same targeted instrumented selection. The same four
types measured **337/394 branches (85.53%)**; the internal Microsoft
coordinator is now 125/132 and the other three counters are unchanged.
Test, Server and Contracts assembly digests matched after instrumentation.
No real Microsoft account or provider was used. This is still below 90%
and not release-wide coverage. The 385-pass cross-module rehearsal is
a separate, overlapping managed diagnostic, not native acceptance.
