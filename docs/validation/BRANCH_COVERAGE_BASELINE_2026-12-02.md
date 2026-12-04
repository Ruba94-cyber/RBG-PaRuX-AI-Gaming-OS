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

## 3 December checkpoint with new archive policy and protocol

The working source matched every tracked file at
`571ca3f72a6caa9e0643483476907c2d3e425acc` (verified against the fetched
tree). The matching managed Release assembly was already built. Coverlet
10.1.0 used the same type filters and the 16 prior test classes plus
`ArchiveWorkerProtocolTests`. Actual TRX: **443 executed, 443 passed, 0 failed,
0 reported skipped**. The selected coverage is **2,249/3,308 branches
(67.99% from Cobertura counters)**, below 90%.

Compared with the earlier 2,026/2,792 result, more branches were exercised,
but the instrumented code grew, including the archive worker protocol and
workbook relationships and legacy refresh. These are not identical
denominators; don't interpret the percentage difference as a same-source
coverage regression. No full release scope or native/platform evidence
is implied. Windows-required test bodies may not execute on this host.

## Wider ongoing test selection (3 December)

Exact fetched source `22b87d7ba910f1a364c39c1aaba419b8b3706aa6` matched
the working tree before instrumentation. With the same type filters, the
previous tests plus lease admission, Playnite theme file policy, edition
guards and six benign archive cases ran **532/532**, 0 failed or reported
skipped. Managed branch coverage was **2,334/3,360 (69.46%)**. The 90% gate
remains unmet. The new admission helper expanded the instrumentation
denominator, while the added tests covered more branches. Custom platform
checks that need Windows still require native evidence.

## 3 December expanded regression and current measurement

The source tree matched every tracked path and introduced no extra source files at
`51d71f4a99bd3833f7d07729f053e583dd7e7cfb`. On the freshly built Release graph,
Coverlet console 10.1.0 used the same five Core type patterns
(`*KnowledgeIndex*`, `*Archive*`, `*GameDownloadManager*`,
`*PortableGameInstallService*`, `*StreamingMcpToolLoop*`).
With the wider runnable scope in [current test results](../TEST_RESULTS.md),
the actual instrumented TRX has **1,185 executed, 1,185 PASS, 0 FAIL,
0 skipped**, in 64 reported classes. The separate 1,186-case run includes and
retains the failing Windows folder-lock test on Linux; only the managed
coverage selection omits that exact test. No test was removed or changed to
pass under Linux. No physical device or native behavior is inferred.

Cobertura counters: **2,515 / 3,470 branches (72.48%)**. Coverlet displays
72.47% with its own rounding; the gate uses exact counters. The required
90% remains **FAIL**. The denominator changed as source changed and does
not represent full release-critical logic or a same-source A/B comparison.

## Broader 3 December rerun

The exact fetched tree at `661bd43b65408fdc0aee29bb6e373b17d753acee` was
checked before running the same five type patterns. The wider selection omitted
only the same separate Playnite folder-lock diagnostic. Its TRX records
**1,314 executed, 1,313 PASS, 1 FAIL, 0 skipped**. The failing case is
`ScopedEmulatorRestoreJournalTests.Concurrent_publication_cannot_overwrite_the_winner_or_reuse_old_evidence`:
two competing callers reported publication of the same revision. This is
distinct from the Playnite diagnostic and cannot be waived as a Windows-only test.

Cobertura counters are **2,520 / 3,470 (72.62%)**. The numeric 90% threshold
is **FAIL**, and the suite itself failed. These are observations from the
named source, not evidence that a newer fixes-only build or native lane passed.

## 3 December instrumented rerun after journal and cancellation fixes

The exact fetched source `7dd7bbb496c851948bf6d5c6bacb76e19700ed44`,
tree `6ba67f49a77b7a3644ad25e3807239b2b22fdac2`, matched all tracked
and untracked-source checks before compiling. A managed Linux Release build
completed with zero errors. Coverlet console 10.1.0 retained the same five
type patterns. The expanded 1,326-test diagnostic fragments plus managed
source archive, portable cleanup, RAG cancellation, Candidate Stop, and
provider terminal/error cases yielded **1,362 executed, 1,362 PASS, 0
failed or skipped**. The prior concurrency test passed. This numeric lane
omits only the same exact separately retained Playnite busy-folder diagnostic;
that fixture is available and has not been removed. Its native execution is
still **NOT RUN**.

Cobertura: **2,563 / 3,478 branches (73.69%)**, below the required
**90%**. Comparison with 2,520/3,470 includes changed code and selection,
so this is not same-source A/B coverage. Neither the full release-critical
scope nor native Windows, device, model and physical performance acceptance
is certified.


## 3 December: RAG terminal status and archived workbook evidence

Exact checkout `352043c238112ce7a6f1062fef3b5b762e41644e` compiled in Release on Linux
with zero errors and 584 warning emissions; this is not a Windows solution build.
In the expanded instrumented scope, the new workbook-coordinate and first-run
shared-memory tests joined the earlier selection. The TRX recorded **1,434
executed, 1,434 passed, zero failed or reported skipped**. The independent
numeric check of Cobertura counters reports **2,620/3,530 = 74.22%**, below
90%. Source and denominators changed from earlier snapshots. The one named
Playnite busy-folder assertion remains in the standard diagnostic, not in this
instrumented figure. No native acceptance or full-candidate claim.


## 3 December: ordinary Gaming pause and streaming lifecycle

Exact public `5cfef36f3323c98e26118bbf387cbcfc7b443d6f` was checked against
the complete tracked and untracked source inventory. The managed Release build
reported zero errors on an incremental rerun. The same five instrumented type
patterns and an expanded selection returned **1,642 passed, zero failed, one
Windows-only skipped**, for 1,643 discovered tests. Coverage counters are
**2,640/3,548 = 74.41%**, still below 90% (Coverlet console truncates to
74.40%). The uninstrumented diagnostic retains the same named Playnite
busy-folder case; only that case was omitted from the instrumented selection.
The explicitly skipped attached-device query is not a Windows pass. These
results do not establish release coverage or any physical display behavior.

An expanded diagnostic on exact `f25cffba` found 1,712 tests: 1,710 passed,
one failed and one native-only case skipped. The failing Android UI
source-contract expected the retired global stop call instead of individual
polling leases. It was not omitted: a separate regression now verifies
lease cleanup across both Jobs and Gallery. The failed run measured
2,684/3,550 branches (75.61%); that number is diagnostic only, still below
90%, and does not replace the prior passing-subset measurement.

### Exact follow-up after retaining the Android lease assertion

Exact `251f634cb30e95df89c300537e375d3be9dfda23` produced **1,717 pass,
zero fail, two explicit skips** among 1,719 discovered cases. The Android
contract now requires both surfaces to release their own lease and was kept
in the instrumented filter. The present Windows device probe and explicit
large corpus opt-in were skipped in this run (the separate 30,000-page PDF
case was executed). The same five Core type patterns measured **2,684 /
3,550 branches (75.61%)**. This is below the 90% target; the separate Playnite
folder-lock diagnostic is kept outside the numeric subset but still recorded.
The full managed suite attempt at this revision was interrupted and does
not inherit the scoped run's result.


## 3 December: Office archive and download cancellation follow-up

The current managed Release assembly and its test/source set match public
`e614858916e136e2ad57f24f81ac1b6cb7bc58af` (explicit tracked/untracked
inventory across `src`, `tests`, and `tools`). Coverlet retained the five
type patterns above and the same previous selection, adding
`ArchiveOfficePackageReaderTests` and `GameDownloadWorkerLifetimeTests`.
The actual TRX contains **1,775 PASS, 0 FAIL, 2 explicit SKIP** (Windows
device probe and non-opted-in large PDF fixture, the latter tested separately).

Cobertura counts **2,766 / 3,552 = 77.87%**. Workbook reader branches improved
from 206/298 to 258/298, presentation from 97/124 to 119/124, and the download
manager from 310/420 to 317/422 after the new ownership logic. The **90% gate
remains FAIL**. The separately tracked Playnite folder-lock diagnostic remains
outside this numeric lane. This is neither full managed test completion nor
Windows, Corporate package, live provider or hardware acceptance.


## 3 December: archived Word acceptance-scope expansion

The managed Release source and test graph matched public
`5590bdaaa5173a5d74447a9fe2f2267267f1f4c9` across the exact `src`, `tests`,
and `tools` inventory. Coverlet console used the same five type patterns
and the same prior selection plus `ArchiveWordPackageReaderTests`.
The actual TRX reported **1,814 PASS, 0 FAIL and 2 explicit SKIP**:
the Windows device probe and the separately opt-in large PDF fixture.

Coverage was **2,824 / 3,552 branches (79.50%)**, below the **90% gate**.
The legacy Word reader moved from 73/126 to 113/126; the OOXML Word
reader moved from 78/96 to 96/96 in this measured graph. These are scoped
managed branches, not release-wide acceptance or real Office/Windows
interoperability. The separately reported Playnite folder-lock diagnostic
remains outside the numeric lane.


## 3 December: exact HTTP recovery and ANN invalidation additions

The matched managed Release scope at public
`8e0f7d9c94aa900c2d366846ebd1b59605d32328` reused the same five Coverlet type
patterns and kept the previous suite, including four new SQLite ANN cases
and adding 10 typed HTTP recovery admission fixtures. Actual outcomes:
**1,828 PASS, 0 FAIL and 2 explicit SKIP** for the Windows probe and the
separately opted-in PDF benchmark. The separately retained Playnite folder
lock diagnostic remains outside this numeric scope.

Cobertura measured **2,858 / 3,552 = 80.46%**, below **90%**, with the same
branch denominator as the prior reading. The isolated download manager
moved from 317/422 to 343/422 and the main ANN reader/index class moved from
105/156 to 113/156. The tests validate portable admission, pause and
fallback semantics and actual disposable SQLite; they are not evidence of
DPAPI restart, native hardware, real model performance or WinUI execution.

## 3 December: workbook citation boundaries and portable staging cleanup

At exact public `faf81b5051bed7ae10dbea868891975751237dcc`, the managed Release
source matched all tracked paths and had no additional source files under
`src`, `tests`, `scripts`, or `tools`. The same five Coverlet type patterns
produced **1,834 PASS, 0 FAIL, 2 explicit SKIP**, and **2,875/3,552 (80.94%)**
covered branches. That is 17 more covered branches on the same denominator
and still below 90%. The workbook reader moved from 258/298 to 268/298; the
portable-install async body moved from 45/70 to 47/70. Other gains may come
from intervening matched fixture/source changes; this is not a one-test
attribution. The Windows device probe, separately opted-in large PDF run
and separately documented Playnite Windows lock remain outside this result's
PASS count. The test assembly was restored after instrumentation. This is
not Windows, packages, physical hardware or full-candidate coverage.

## Exact semantic coherence rerun (3 December)

At fetched source `202bfba4a8f980575946bb4cd0a01a3a7cfbb9a1`, the same
five Core type patterns and previous managed selection plus the
`KnowledgeExactSemanticCoherenceTests` class produced **1,843 PASS,
0 FAIL and 2 explicit SKIP**. The skips are the Windows device probe and
the separately opt-in large PDF fixture. The existing Playnite diagnostic
remains separately recorded. The managed test assembly's checksum matched
before and after instrumenting it. The measured Cobertura counters were
**2,884 / 3,562 branches (80.96%)**. The 90% gate remains unmet.
This is neither a frozen release-wide denominator nor native validation.

## Later 3 December diagnostic after Gaming and retrieval changes

A pre-run comparison using an index populated from exact public
`73cb7ca1623993c285f888fac8d27918e38fe56d` matched all tracked source,
tests, tools, scripts and docs, with no additional untracked files in
those scopes. The same five selected Core type patterns ran the retained
coverage filter on that exact compiled tree. The TRX records **1,892 PASS,
18 FAIL and 2 explicit SKIP (1,912 total)**. Sixteen route cases used a
test server without the full `ManualGameLibrary` registration, one Android
source guard expected obsolete Jobs wiring, and one watcher burst fixture
observed two reindexes. The underlying watcher callback race was separately
identified in source; the wall-clock fixture alone cannot isolate it.

Exact counters: **3,036 of 3,842 (79.02%)**. The new denominator differs
from the previous run; this is a failed diagnostic rather than a
release-coverage or same-source performance comparison. Both the test
and Core assembly hashes matched before and after instrumentation.
No changes to test selection were used to conceal the result. Native
device and separately opt-in large PDF results are not counted as passes.

## Same-scope rerun after fixture and watcher repairs

A fresh exact-source check at `3f42bf403da63312808add84b18c6afdddb5f680`
matched the tracked and untracked test inputs before instrumenting. The
five filter patterns were unchanged. The rerun retained the previous
test selection and added the seven deterministic watcher cases, completing
with **1,929 PASS / 0 FAIL / 2 explicit SKIP** out of 1,931 discovered.
The earlier 18 failing results remain visible above. The test runner and
Core binaries were SHA-256 identical before and after instrumentation.

Coverlet counters are **3,036 / 3,842 (79.02%)**, the same exact counters as
the preceding diagnostic and below the required 90%. The instrumented
type set does not include the watcher itself. The two skips are the native
Windows device probe and the separate opt-in large PDF trial. This is
not a release-wide denominator, an all-shard rerun, or native certification.

## Expanded checked-in filter with archive control contracts

At public source `d812fae4b6001be415c10a7413093001018ee9ea`, the checked-in
[managed filter](../../tools/validation-runs/managed-linux-shards/critical-managed.vstest-filter)
retains the preceding managed selection and adds the typed archive worker
request/projection tests and Dogfood host-refusal test. The five instrumented
Core type patterns are unchanged. The exact tracked-source and build check
ran **1,959 PASS / 0 FAIL / 3 explicit SKIP** out of 1,962 results; pre-run
and restored instrumented/test assembly hashes match. Numeric branch gate:
**3,107 / 3,846 (80.79%)**, below 90%. Coverlet displays 80.78% with its own
rounding; the gate uses exact counters.

The skip rows are the Windows device and junction acceptance fixtures and
the separately opt-in 30,000-page test. Request/projection coverage is not
proof of a contained native decoder, and this selection cannot substitute
for full mandatory acceptance or physical testing.

## Widened scope: durable portable intent and new release checks (3 December)

At public source `718071d30c90cc99df61f6897b94090ed65844e5`, all managed
source and validation inputs matched the authoritative tree. Both instrumented
assembly hashes matched after restoration. The checked-in selection completed
with **1,990 PASS / 0 FAIL / 5 explicit SKIP** out of 1,995 results. It adds
the portable intent/review, document readiness and current GPU/CPU controls.
The two native Windows subprocess tests, Windows device and junction checks,
and separately opted-in 30,000-page test were not run in this selection.

The instrumented `PortableGameInstallIntentJournal*` is a **sixth** type
pattern, in addition to the preceding five. Exact Cobertura counters:
**3,236/4,030 (80.30%)**, below 90% (Coverlet display: 80.29%). The earlier
3,107/3,846 five-pattern diagnostic cannot be compared as a fixed denominator.
The output is not full mandatory, all-shard, Windows, Android or physical
hardware acceptance.

## 3 December clean exact-source diagnostic

`d196a5562b7b6cdc75d0d8ec967c054ed3f9847c` built in a separate clean
detached Linux checkout with .NET SDK 10.0.302 and Coverlet console 10.1.0.
The retained six type patterns and checked-in test filter did not change.
The 90% validator returned **FAIL**: **3,236 / 4,030 branches (80.30%)**.
The independently parsed TRX recorded **1,989 PASS / 1 FAIL / 5 explicit
SKIP** (1,995). The failed capped mod case expected unknown despite a
real installed blocker whose observation depended on enumeration order.
`8fceaa2b6` isolates the cap while retaining the separate definite-blocker
assertion; the later 191 scoped passes are not a replacement for this red
receipt.

Git source and clean status were verified before and after the run. Both
instrumented assemblies and filter were rechecked by SHA-256 after restoration:

| Evidence | SHA-256 |
|---|---|
| Tests DLL | `d21399e3f839de5a9459ab581b926ea66f96393e0b4b9bfdcc7e50698b1f7b8f` |
| Core DLL | `3d11b8ed254c702176f7ae478ae702a2f6f6acf9a6935082c119b142d82fd342` |
| Retained test filter | `10a90159ad9d80c5ba9e37d160040419288ee30fda1fe5041480474a10f40dc7` |
| Cobertura | `cfb3f3caf29138c2c200ba1402c236f9ea5716f35c6f8b077b85cb09d934fa64` |
| TRX | `ea07f309eb75c96778bebfe9c9b74684b774860197ceed5cb9dca4d7ca8bd503` |

This scope is diagnostic only. At the same measured denominator it needs
391 more covered branches to reach 90%. The complete mandatory scope,
paired native/device results, clean-package acceptance, and release
candidate coverage remain unverified.

## 3 December current extended managed diagnostic

Clean `de450cfcb16078ed358551f2499e144331f3f274` built under .NET
10.0.302, with Coverlet 10.1.0 and the previous six instrumented type
patterns. The expanded filter includes the new failed-document recovery
and portable admission classes. Exact TRX parsing independently recorded
**2,013 PASS / 0 FAIL / 5 explicit SKIP**, 2,018 total. At **3,269/4,034**
(81.04%) the numeric gate returned **FAIL**; 362 additional branches are
needed at that denominator. This run covers 33 more branches than
`d196a556`; the denominator grew by four, so it is not a like-for-like
ratio or a replacement for that historical red receipt. No native
acceptance, unselected mandatory tests, or full candidate claim.

| Evidence | SHA-256 |
|---|---|
| Tests DLL (checked unchanged after instrumentation) | `38b909f4b555dee212ac970c8d9f8839414ae2969dc49b52e59ace00515a8e56` |
| Core DLL (checked unchanged after instrumentation) | `8cd4938e0e65cacfaf9184c625095c1520465653ddfe1b3947d7cd96c20e1842` |
| Expanded test filter | `98a78832dc2a81f92fb238ee15d71bf1a6c2928f117820f3cf333ebffb6ac781` |
| Cobertura | `a7f6fb212800d45e929ab9e9e30593da0e776b96180fac854c6fe0217aebef74` |
| TRX | `ec13c1fe1eed29c8c225457ccbdce129a9f1cbd5f994e1d3c17da15c425dd109` |

## 3 December clean follow-up, measured retention

Exact detached source `deff10487db38a6121af74b58701d6ff0912e40e`: same
.NET 10.0.302, Coverlet 10.1.0 and six production type patterns. The checked-in
selection incorporates additional boundary regressions. **2,025 PASS / 0 FAIL /
5 explicit SKIP** of 2,030, on Linux. **3,284 / 4,034 branches (81.41%)**:
15 additional covered branches at the same denominator. The unrounded 90%
gate still **FAILS** (exit 1); 347 more branches at this denominator are
needed. The test/coverage process exited 0; this is not a gate pass.

| Clean runtime/filter or evidence | SHA-256 |
|---|---|
| Tests DLL (checked unchanged after instrumentation) | `bf07c0f3b80484deefc194953ca24f251508dd93d58f6362e3c4541ad0726cad` |
| Core DLL (checked unchanged after instrumentation) | `eb3b35c0454ed2f2efe62ffdae0bfc6c1ec0d508c78f5fb2b2113ba7a1b31bbc` |
| Checked-in filter (checked unchanged after instrumentation) | `4bdc4e830841564661eea5dedefde50e63a17097d54efe80de0ca7309847eec8` |
| TRX | `6c36707bc6dda47ae0199a31fc084805d34f50f17d65b767ab6ffa99a6e659f2` |
| Cobertura | `0d7cf5787c1db0343a43e4e384f01353186541bd63a6ec8c606d4e95c6f3aa39` |
| Numeric threshold result | `fbe31eb01990b4f15a710e00ad458d2b151e8d2cdab641caea1153e89e52a5ee` |

This is a diagnostic of selected managed regressions at that source. It
does not represent unselected mandatory tests, any native Windows or mobile
behavior, or completeness of the still-unfrozen acceptance scope.

## 3 December exact archive-aware managed follow-up

Exact clean 0ae5427723f72b8cb57c53bca43d213dc006019a built with .NET 10.0.302
and exercised with Coverlet 10.1.0. Same six instrumented patterns; added
narrow archive/RAG regressions and the original native theme-sharing
assertion now discovered as explicit Windows SKIP, not silently excluded.
**2,059 PASS / 0 FAIL / 6 explicit SKIP** of 2,065 on Linux.
**3,343 / 4,096 branches (81.62%)**, numeric 90% gate **FAIL** (exit 1).
The test/coverage process exited 0. This revision requires 344 more branches
at its own denominator; the previous 81.41% run had a different denominator.
No full candidate, mandatory suite, native Windows or phone acceptance.

| Evidence and verified restored inputs | SHA-256 |
|---|---|
| Tests DLL | 4561eb288bf1b019b44c157903e3a287fb17f1cc71ec3e76aee8b116b3242704 |
| Core DLL | 4ccc850c63c9727585396b77a9e50d6c1c362fda618f83beaaf9e7d39001c6bc |
| Filter | fe4bec73c7bd99d1589f0d1063271af8dec4a9c09fbf78f300144a9267ef2add |
| TRX | aea96c04dd3ed5e7c73bbee09649b90e8b4fc82f7cac85dda2b78edd66b8e83d |
| Cobertura | 0a0585075872c091f4a58e8956ecccaf3f7e208401a706edd4ce20ad4708337f |
| Numeric gate | ff76c8522807a162742051bd38e4b16055ee150747d29da55a0dd3e48a31d742 |

The broader run was started separately using the restored, hash-checked
binary from that same clean build. Its result is not implied by this section.

## 3 December exact route, recovery and legacy-slide follow-up

Clean source `f31163aff5dbe0c4dfe54fb5dbcdb675394f516c`, .NET 10.0.302 and
Coverlet 10.1.0. Managed Release build: 0 errors, 582 warning emissions.
The six instrumented type patterns are unchanged; the source and selected
cases now include legacy visibility migration, the pinned complete MCP turn
and orderly download shutdown. **2,095 PASS / 0 FAIL / 6 explicit SKIP** of
2,101 on Linux. **3,362 / 4,111 branches (81.78%)**; the 90% numeric gate
**FAIL** (exit 1), even though the selected test process exited 0. The same
denominator would require 338 more covered branches. This is not a native or
whole mandatory-suite acceptance result.

| Evidence and verified restored inputs | SHA-256 |
|---|---|
| Tests DLL | 96fdfdba0cb522030920aeeef58bf621a50c5b42b03ae734d11fdcc5be48a149 |
| Core DLL | c280b402ea9ea6f0dd66d2d995daf894ea65ff8df266da6a9fc066d27a2c0baa |
| Filter | a45e97e556b6baf975f20bc55ee2a4dc900e385efd9963d200f9263865f4eaf6 |
| MVC manifest | 5f850aefc9c0a6eb462240323f2e4034a0dca22734910a26ea4a6972d28e1b76 |
| TRX | aa894686eb2e3ffafdc72d08e487cb92c57b1c100622d7d9903f6449ef386b23 |
| Cobertura | 7b48931e574ed62856fed659b0ad8bd7056d1899564249d1d42f9c629f928ad8 |
| Numeric gate | 865d83dfa8d49bb5a5776931af2594f4efb474f5f1e9ca768da0fbfc7c9f2111 |

## Exact archive-session and recovery follow-up

Clean source `6fdf4592750420cc4b3cab1019c3423b1082e98c` built Release on Linux
with 0 errors and 582 warning emissions. The same six type patterns include
the new archive stream adapter and the selected recovery cases. **2,104 PASS /
1 FAIL / 6 explicit SKIP** of 2,111. The one failure was a retained source
assertion still expecting the old unverified incremental repository call.
A later correction is separate and cannot alter the result of this run.

**3,371 / 4,127 branches (81.68%)**. Both the test process and the 90% numeric
gate returned exit 1. The broader run on this clean, restored assembly is a
separate diagnostic; no build acceptance, native or candidate claim follows
from this coverage number. Inputs and assemblies were restored and hashed.

| Evidence and verified restored inputs | SHA-256 |
|---|---|
| Tests DLL | 4b3735e53bf99fb697f7a422999090ca3459c20748f7c1ac85d247736470138e |
| Core DLL | 9eb02f11b08477bd85ca3e72287bcc6356ccb53544f0c3a658840092981a1026 |
| Filter | b6348ea41127de81ea2b3dcf0fb3519b2f48d87742e2547398f461efbfbc6a3c |
| MVC manifest | b1c4a0de446f0d6d6a2b76f97d3bd494fae719bb1352aa11f90e3c0d14c926fa |
| TRX | 65d8fcff6d272d6ef5ebbe99753f665c2c00aef52571bcebc44da426401a6752 |
| Cobertura | a117997eee7eba2559fbc6addc7e06ad26e46619c19c800667beb2b96383acb2 |
| Numeric gate | fad1f2b9ebb9946d8fb95de6fdc8770339b9934be53087c4b1a356fd68e326ec |

## Exact 4 December follow-up: repaired incremental contract

Clean source `9ad65891e4478f82b19da3d1c3e36a483d19fa99` built Release on
Linux with 0 errors and 525 warning emissions. The same six type patterns
and the same test filter now yield **2,109 PASS / 0 FAIL / 6 explicit SKIP**
of 2,115. The previous incremental-source assertion is repaired; its
`6fdf4592` result remains a separate failure receipt.

**3,371 / 4,127 branches (81.68%)**. Coverlet and the tests returned 0, but
the independent 90% numeric gate still returned 1. Build warning emissions
were 57 fewer than on the previous exact run; normalized marked file/line/
column/ID sites were 505 rather than 562, with 57 fewer CA1416 locations.
This scoped diagnostic does not certify a candidate or native runtimes.

| Evidence and verified restored inputs | SHA-256 |
|---|---|
| Tests DLL | b0d0bd35c066e0418978d7b57dd159f3c391666c5369962b2142599688db2cc7 |
| Core DLL | 6cd71e45bca41baa98487e4865db5d3149ab441ea6f68ab3ca27850f60f9dcfb |
| Filter | b6348ea41127de81ea2b3dcf0fb3519b2f48d87742e2547398f461efbfbc6a3c |
| MVC manifest | 76d701b737adf67875f80b76f89c09b3714014c429f7988c57b07f2bcf7df4b2 |
| TRX | 8283196b4e9f87171f4f59d6035028e2b814f9436a9d63f7e91548cb0e74553f |
| Cobertura | fa7913c14002d7bf91758d4a06e09e00dfe2a8c5e7560bb14f0c1604e881c1cf |
| Numeric gate | fad1f2b9ebb9946d8fb95de6fdc8770339b9934be53087c4b1a356fd68e326ec |

## Exact 4 December broader critical scope, including legacy slide proof

Clean target `9ccb52532c853718f8dba2b0aabafe3cd2190495`. A first build
while the separate Android lint was active ended with Roslyn exit 137;
the serialized clean Release build then reported **0 errors and 515
warning emissions**. The execution environment disconnected during the
first instrumentation. After restoring the original assembly, an attempted
rerun passed its tests uninstrumented but had no usable coverage because a
PDB had been left behind. Neither interruption is counted as coverage.

The valid run used an isolated copy of the exact binaries and matching
original PDB, leaving the separate broad test run untouched. It retained
six previous type patterns and added `*LegacyPpt*` plus the new DEFLATE
fixture case class. **2,131 PASS / 0 FAIL / 6 explicit SKIP** of 2,137.
**4,013 / 5,213 branches (76.98%)**; Coverlet exited 0, the independent
90% check exited 1. The broadened denominator is not directly comparable
to the earlier six-pattern percentages. Neither is candidate acceptance.

| Evidence and verified restored inputs | SHA-256 |
|---|---|
| Tests DLL | cc275a0701d915e962339a05577b3152c33343cb2715cde60c99e0dc3e9a3926 |
| Core DLL | e6833801781127d5003478653f07471896908368f2f42526c2cf3b45b8af9c84 |
| Matching Core PDB | 7d8fd8a975ccd28474f7bd1920088feac44c5677a11a14ba98fdcae62ecb8591 |
| Filter | e872329662c79c1e7fe5ff91dd1103f2c123b5ad28b8601f0b78a93642c9cdd3 |
| MVC manifest | 88b40f9af452465ddb688dc783c710ecea7fe64cadc8e504be42885d8aa31261 |
| TRX | 33972eb754d02e14e563ecaf6822beb267289c21686bfca19db4f14833c1dbcf |
| Cobertura | 846ea3aaba48bf5a0fd07ae6509bb1e001fc8ce791487e15c8bbaf3cf71295eb |
| Numeric gate | dc02f69d0adc865e1fe01f82e86ecf8f26ca391d57a0fc1278c172fbdae05548 |

## 4 December: isolated legacy slide outline regression

Test-only commit `a5d0a0ece6c223ea592201029a0e47049c991436`
passes **119 / 0 FAIL / 0 SKIP** in the compiled Linux legacy selection.
A separate source-linked before/after diagnostic for the same production
`LegacyPptCurrentSlideProof.cs` increased branch coverage from **48.94%
to 60.00%**. The outline proof cluster moved from **0/28 to 18/28**:
stale Unicode and legacy copies do not leak or charge the exact budget,
hidden slide ordinals remain stable, and an interrupted outline never
publishes partial results. This is not the seven-pattern measurement, a
native Office test, or evidence of reaching 90%. Its XML SHA-256 hashes
are `da9622b7dfbf8fae54187c1b18a31a891277dc327f130ed81f7283740147b532`
(before) and `a87359f59cab5f8385a0bd0580909e53e913bc4b549284f7562763d5f57d6a0d`
(after).
