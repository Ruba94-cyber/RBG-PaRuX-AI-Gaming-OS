# Critical branch coverage: first measured baseline (2026-12-02)

**90% target not reached.** This is a Linux diagnostic on source
`3bd0b0986be91b1ca4de7be4dd3735d9133afbb5`, not a release-wide
measurement. Coverlet console 10.1.0 instrumented the Core assembly's
`KnowledgeIndex*`, `Archive*`, `GameDownloadManager*`,
`PortableGameInstallService*` and `StreamingMcpToolLoop*` types.
The source files and test graph matched that revision. Managed instrumentation
does not replace native Windows, runtime, device or hardware acceptance.

| Exact selection | Test result | Branch evidence |
|---|---|---|
| `GameDownloadManagerTests`, `PortableGameInstallServiceTests`, `GenericExtractorTests`, `KnowledgeIndexTests`, `StreamingMcpToolLoopTests` | 161 passed / 0 failed / 0 reported skipped | 1,187 / 2,288 branches; Coverlet output 51.87% (51.88% rounded from exact counters) |
| The above plus `GameDownloadTorrentTests`, `KnowledgeLargePdfTests`, `KnowledgeAnnTests`, `KnowledgeLksTests`, `KnowledgeRerankTests`, `KnowledgeRetrievalModeTests`, `KnowledgeAutoRecoveryTests`, `KnowledgeWatchAndRetrievalTests` | 345 passed / 4 failed / 0 reported skipped | 68.88% reported. Diagnostic only: a failing test suite is not acceptance evidence |

The expanded selection exposed a caller-cancellation mismatch in RAG search
and three Linux path-policy regressions. Use the same covered types and test
classes to remeasure after the fixes. A runner PASS also does not imply
execution of real platform-specific work when a test returns early off Windows.
Uninstrumented source, native Windows and the final critical-scope denominator
are not certified by these runs.

## Exact-source rerun after repairs

A clean checkout of `49253624def84a3eaf886ede3b3112a3f909af65` built in
Release with zero errors and ran the same expanded 13-class selection:
**372 passed, 0 failed, 0 reported skipped**. This includes the four previously
failing paths and new tests. The same instrumented type patterns now cover
additional source files added since the baseline, so the denominators are not
directly comparable. Measured counts were **1,852 / 2,656 branches** (69.73%
rounded from exact counts, Coverlet console 69.72%). The 90% gate still fails.

## Expanded source and skills coverage

A clean Release build of `98bb9f7eb2685277bebc36824ca8e7efad2b2bb6`
ran the 13 classes above plus `KnowledgeSkillsTests`, `KnowledgeBrowserToolsTests`
and `KnowledgeSpreadsheetHeaderTests`. All 16 classes are present in the TRX:
**414 passed, 0 failed, 0 reported skipped**. The selected instrumented Core
types had **2,026 / 2,792 branches covered (72.56%)**, below the required
90%. This source also includes nested Word 97, faster scoped retrieval and the
real partition comparison fixtures; scope and denominator are not identical
to earlier runs. No Windows, physical performance or release-wide percentage
is inferred from this evidence.
