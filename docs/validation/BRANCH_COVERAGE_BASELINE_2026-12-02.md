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
