## 2026-12-24 — Release 5.1.0

Tag `v5.1.0` on `17eb280f`. On that commit: server suite 43,979 passed, 0 failed, 141 skipped; critical branch coverage
90.46 % (7,153/7,907, lower bound); sandbox smoke PASS_WITH_SKIPS; FlaUI 337 passed, 1 failed, 8 opt-in tests skipped;
Android 890 results, 0 failures, lint and 16 KiB alignment passed; VS Code 76/76; audits, SBOM and `verify-release-assets`
passed. MSI payload matches 5.0.0 plus `Acornima.dll`. APK certificate is unchanged.

The FlaUI failure was the webhook test clicking a dialog button before it appeared; it passed 4/4 reruns unchanged and 3/3
after the test was made to wait. The Corporate low-memory check expected a buffered reply from a route that always streams;
the harness now reads the complete stream and that stage passed on the same ZIP. Corporate acceptance still exits 1, so it is
PARTIAL: outside writes showed no change, but `ElevatedDiagnostics` under local app data cannot be listed without elevation.

Building the MSI from PowerShell 7 needs the Windows PowerShell module folder first in `PSModulePath`; otherwise
`Expand-Archive` in `stage-msi-runtime.ps1` fails. NOT RUN: MSI install, upgrade, repair and uninstall, physical phone,
NVIDIA media, live third-party clients, clean and corporate PCs.

## 2026-12-23 — Local-AI completeness batch

Saved-chat write guard, code and LaTeX rendering, simpler first run, provider compatibility routes, Italian texts, Light theme and
layout fixes, and repair of the server suite. Complete throttled Release x64 suite: 44,120 results, 43,979 passed, zero failed, 141 skipped (NOT RUN). Real local
Chat and a document-grounded answer passed through the desktop UI on Vulkan. NVIDIA media, live third-party clients and
release gates: NOT RUN. After that suite a small UI follow-up (image setup message, one accessible name, UI test fixtures) was
checked with the 89 server test classes that read the changed files (2,180 passed) and the affected UI classes.

Integration parent b9862e82.

## 2026-12-22 — Refuse positively audio-only Create Video results

Create Video opts into the exact held-stage MP4 track inspection before final publication. A nonfragmented MP4 with supported handlers all declaring audio cannot be saved as a video. Silent and narrated video, unknown track layouts and existing other callers keep their previous behavior. The exact managed parser and fake transport covered rejection without final output, compatible controls and separate existing narrated semantics. Three small locally encoded AAC/AVC fixtures were verified and passed through that same parser. Focused replay: 37/37 versus 34/37 prior. No native Windows file rename, interactive UI, GPU renderer or provider service was exercised.

Integration parent e8df7c68.

## 2026-12-22 — Retire queued media at the exact Core Gaming transition

New queued media work carries its exact captured Core Gaming epoch alongside the ordinary job cancellation token. A retired epoch cannot proceed to later resource or graph stages or enqueue a legacy text restore after it is already retired; a fresh operation can proceed under the new open epoch. Ordinary manual cancellation, existing Gaming stop bookkeeping, direct generation and durable recovery contracts retain their behavior. The actual source-linked queue, Core epoch, resource and restored-text guard tests passed 7/7; the earlier epoch-only candidate missed 3 restore checks, and the original missed all 4 original epoch scenarios. Four existing actual local FakeComfy Gaming/recovery cases passed. No real game, GPU, renderer or Windows was used; a new transition after a particular admission check remains outside this proof.

Integration parent 7fd122c9.

## 2026-12-22 — Do not start retired video post-processing

The existing video concatenation and post-process admission now observes cancellation before setup and at the process boundary. A call cancelled before launch does not attempt to open FFmpeg, delete an existing partial, or create a missing partial. The after-start cleanup still terminates its owned process and removes only its owned partial. Exact source-linked tests passed 3/3 versus 1/3 on the previous implementation: a nonexistent executable made both pre-start negatives observable, and an inert .NET child verified existing cancellation and cleanup. FFmpeg itself, live Gaming transitions, and native Windows remain NOT RUN.

Integration parent 13b216f7.

## 2026-12-22 — Record open data-integrity gates for saved Chat and managed embeddings

The normal Chat pinned-image lane remains PARTIAL. Reproduced stale saved-history replacement and deleted-row recreation in four synthetic SQLite cases; no renderer, personal data or production store was used. A route-local check alone does not cover the visit’s other retained saves and branch navigation. Preserve newer saved rows and unrelated unsaved work before enabling native acceptance for this lane. Managed embedding still needs exact isolated partitions and proof of model-file custody across native runtime recovery. No runtime or storage change is made here; the release remains held.

Integration parent 32a1aba5.

## 2026-12-22 — Keep accepted prediction counts within reported completion

For direct compatible terminal usage, accepted-prediction tokens are an already included subset, not an additive adjustment (OpenAI Chat Completions streaming events reference: https://developers.openai.com/api/reference/resources/chat/subresources/completions/streaming-events). An ambiguous, invalid, or oversized subset withholds only the unproved completion and total, preserving visible text and independently verified input/cache. Shared Responses and MCP scope is unchanged. The source-linked parser and actual local compatible HTTP/SSE service with stream bridge and reply reader passed 284/284 versus 276/284 on the exact previous implementation. No live provider, credentials, or native Windows tests were run.

Integration parent c26c481a.

## 2026-12-22 — Apply exact ordinary-file evidence to direct reviewed model comparison

The direct reviewed pair opens both managed models under the ordinary uniquely spelled path gate, checks current scope after the held read, and refuses stale pair data before publishing speed or a proof witness. The actual-launch endpoint checks reviewed files before calibration and before attaching a witness; legacy non-actual comparison ordering and shared activation policies remain unchanged. Direct comparison and final-publication fixtures plus the shortlist regression passed 137/137 versus 130/137 on the previous comparison behavior (initial, late and final-callback path ambiguity). Full current Server source was directly compiled with cached dependencies; live HTTP comparison, actual model execution, GPU timing and native Windows remain NOT RUN.

Integration parent 8e76433f.

## 2026-12-22 — Count managed music and image comparison as foreground generation

The actual coordinator leases for managed music and image-engine comparison now notify the generation-activity tracker and keep it busy through the same job drain. The idle clock restarts on release; existing ordinary media case handling and the independent idle-release observer exception for explicit runtime observations are preserved. No new calibration permission, process-stop behavior or media routing change. Source-linked coordinator, tracker and classifier checks with a controlled clock passed 15/15 versus 13/15 prior. Running calibration cancellation against native engines, 4B resident process exit, return to physical baseline VRAM and Windows are NOT RUN.

Integration parent aed1783b.

## 2026-12-22 — Require ordinary exact files across the whole measured model shortlist

The existing Standard single-GGUF cohort uses the shared ordinary exact path check at each held lease and again after the scope, clock and ledger observations. A second spelling of any selected file is ambiguous and cannot publish partial rankings, a leader or a recovery hint. The 16 GiB comparison budget, measured evidence and manual-review authority are unchanged. The actual measured-shortlist managed test matrix with synthetic files/ledger/fences passed 80/80, versus 77/80 on the exact preceding shortlist behavior (initial incumbent ambiguity, late second challenger ambiguity and late recovery-hint ambiguity). Current Contracts, Intelligence and full Server sources were directly compiled with cached dependencies; no model dispatch, online discovery, native hardware benchmark or Windows test was run.

Integration parent 5585fbd4.

## 2026-12-22 — Reject ambiguous managed download ranges and validators

Only a single complete range on HTTP 206 can append to a managed partial. When there is a saved ETag, a present remote validator must be a single valid match; an omitted one keeps existing compatibility. Rejected tails make only the existing authorized whole request, and whole responses carrying a range are refused before reading bytes. Source-linked HTTP framing passed 19/19 versus 12/19 prior. Five exact FakeHandler transfer cases passed after directly compiling the current tracked Contracts, Intelligence and Server against cached dependencies, versus 3/5 on the prior runnable Core; retry count, final bytes and partial cleanup were checked. Live downloads, external publishers, native Windows and package builds are NOT RUN.

Integration parent b52a0037.

## 2026-12-22 — Keep a promoted managed reranker tied to its exact artifact

The resolver verifies the current promoted artifact and will not admit a cached reranker wrapper under the same logical key if the exact full path or digest changed. Existing MiniLM fallback and in-flight delegates are preserved without launching a second resident wrapper or restarting Core. A fresh Core may resolve the new exact artifact through the established gates. Three test cases using the durable promotion store, synthetic file bytes and an inert factory passed 3/3 versus 0/3 on the extracted prior reuse branch, and the changed resolver compiled against current linked assemblies. Live llama.cpp/ONNX execution, Windows, physical GPU and warm fallback performance are NOT RUN.

Integration parent 8b85a7ba.

## 2026-12-22 — Apply only the schedule policy reviewed on the paired phone

The already authorized paired Android Pause or Enable uses a one-shot, bounded-receipt reviewed PUT and an atomic same-grant, same-policy and same-run comparison. A changed review retires the action without writing or resending. The app closes the stale review and older Core remains readable and retains exact Stop; it cannot receive a legacy Pause or Enable from this new client. Existing legacy clients keep their protocol. Source-linked ASP.NET TestServer and temporary schedule store: 10/10 focused; exact old Core compatibility proof: 8/8; Kotlin policy/controller/Compose sources: 52/52 JVM tests with synthetic transport. Native Windows, paired Android hardware, and live LAN or tunnel behavior are NOT RUN.

Integration parent 99db2901.

## 2026-12-22 — Reject ambiguous local retrieval response slots

The llama.cpp embedding and reranking decoders reject repeated request slots and duplicate index members instead of silently substituting another response. Supported unique out-of-order responses retain request order, incomplete scores stay unknown, and short embedding batches are still refused. Source-linked managed decoder tests passed 11/11 versus 4/11 on the exact previous implementation. Live llama.cpp inference, RAG fallback against a running provider, native Windows, and physical GPU are NOT RUN.

Integration parent f7e29f61.

## 2026-12-22 — Bind new exact workspace document pins to committed body projections

10/10 source-linked real SQLite and Open XML controls passed versus 7/10 exact prior. New pin retires on a same-byte controlled Word rescan, independent recreated database with reused numeric identities, or in-place middle body text/citation change; unrelated file updates, metadata/vector-only/no-op and rolled-back operations preserve it. Stable per-database epoch and bounded indexed observations do not require reading original files or backfilling existing content. Legacy v1 and ordinary basename behavior stay unchanged. No native Office/WinUI or real corpus was used.

Integration parent 4daaf615.

## 2026-12-22 — Keep an acknowledged phone Stop through transient manual reconciliation failures

49/49 linked Kotlin/JUnit and compiled Compose/Retrofit DTO controls passed versus 47/49 exact prior. After one inert 202 receipt HTTP 503 and IOException preserve the original reviewed pending state and no duplicate Stop; a later independently exact interrupted response settles it. 401/403/404 remain access loss. No live request, phone, Core or Windows test was run.

Integration parent 3338676a.

## 2026-12-22 — Preserve exact Chat history when saving a copy of an existing video attachment

84/84 focused linked controls passed, including 14 actual SQLite video scenarios, two attachment/picker source guard checks and 68 image regressions. Independent exact prior shared-publisher controls reproduced displacement and deleted-row recreation. The reviewed final patch preserves the separate legacy picker adapter and cleanup; attached unconfirmed WinRT output is not removed by path, and attachment frames use their held stage. No Windows encoder, native caret/UI, real user file or network was exercised.

Integration parent 4f9bddb3.

## 2026-12-22 — Recheck the same reviewed signed update pair after Desktop exits

12/12 focused controls passed versus 2/12 on exact prior. Linked pre-dispatch source and inert callbacks covered unchanged, retired, replaced or unavailable pair after the wait; no altered candidate reached dispatch. The bounded envelope read uses one read handle and strict UTF-8. Managed source compilation only supports syntax/interop linkage; no real signatures, trust anchor exercise, MSI launch, UAC, Windows Installer or release was performed.

Integration parent 330c20e6.

## 2026-12-22 — Append image edit copies without replacing newer Chat history

68/68 focused linked controls passed: 11 real SQLite, two source custody/ordering, and 55 image regressions. Extracted prior unconditional publication displaced newer active history and recreated a deleted conversation in the synthetic tests. New review path leaves original media and other branches intact. Generic video/picked publishing is unchanged. No native Windows stage, WinUI, codec or paired sync was exercised.

Integration parent 75c5bb7e.

## 2026-12-22 — Bind paired Incognito observations to exact local .NET stack artifacts

40/40 focused controls passed: 15 assessor, 19 actual guided CLI/observation cases and six synthetic SQLite/ZIP controls. The v4 observer checks canonical Desktop/Core apphost siblings and exact APK, refuses missing, linked, oversized, changed or replaced artifacts, and does not erase an observed privacy failure. Prior receipt schemas remain historically readable and explicitly weaker. No actual paired hardware, native process, installed version, private chat or physical acceptance was observed.

Integration parent 6e01635c.

## 2026-12-22 — Undo the exact backup model label changes after failed restore

10/10 source-linked actual restore/rollback controls passed with real synthetic ZIP and SQLite stores versus 4/10 exact prior. Covers absent, empty and nonempty original maps, protected later changes with different bytes or identical bytes at a changed observed stamp, and later removal. A preserved competing write reports rollback unconfirmed. No actual user file, Windows ACL, signing or native restore was exercised.

Integration parent 72dc6d38.

## 2026-12-22 — Give paired Android Stop priority over one exact status read

47/47 focused Kotlin/JUnit and linked Compose checks passed versus 46/47 on exact prior. A cancellation-ignoring old read cannot clear the new busy state or repaint the exact reviewed run, and a changed persisted pairing cannot send Stop or receive stale UI state. Existing response contract and pending-Stop handling are unchanged. No live network, phone, Windows, or actual run was used.

Integration parent 0b492aaa.

## 2026-12-22 — Refuse contradictory text-only benchmark prompt audio evidence

335/335 exact source-linked clock and paired evaluator controls passed versus 320/335 on exact prior. Additional 68/68 in-memory transport checks passed after the final guard, and the unchanged saved counterbalance/schedule replays passed 31 and 162 cases. The negative matched pair has identical scalar counts and visible output but cannot award a winner when prompt audio contradicts the request. No provider, network listener, real inference, Windows, hardware or measured competitive claim.

Integration parent 6f0ddb6a.

## 2026-12-22 — Refuse contradicted selected Vulkan fit in Guided setup

295/295 source-linked estimator and actual setup coordinator controls passed versus 285/295 exact prior. AMD and Intel fixtures cover a stable adapter, genuine missing inventory, measured zero, removal/replacement, capacity disagreement and competing name; contradictory final checks admit no operation, assignment or setup. Native DXGI/RTX/AMD/Intel, physical VRAM, WinUI and runtime installation were not executed.

Integration parent eae265a8.

## 2026-12-22 — Index typed saved Word table controls in order

29/29 source-linked controls passed: seven direct real Open XML/SQLite cases versus 4/7 on exact prior, five inherited Word visibility and 17 PDF recipe checks. Covered physical control order, guarded row budgets, suppressed placeholders/admin metadata, explicit unchanged-document refresh, and preserved old searchable rows when re-observation failed. No live Office, external binding resolution, WinUI, Windows handle acceptance or user corpus was exercised.

Integration parent c73f45e2.

## 2026-12-22 — Exclude hidden C and C++ text from saved declaration navigation

89/89 source-linked controls passed versus 85/89 on exact prior. Three supported C-family fixtures and real iterative SQLite indexing cover false textual matches, genuine multiline/spliced declarations, removal after an edit, unaffected saved node IDs and manual relations. No compiler, preprocessor, real workspace, LSP, 50,000-file, Windows or WinUI test was run.

Integration parent ea884d71.

## 2026-12-22 — Review an exact executable-bit-only change without inventing hunks

198/198 actual source-linked saved review, persisted exact inline diff and view wiring controls passed versus 194/198 exact prior. Ordinary inverse/mixed positive cases now preserve graph and original bytes; malformed, extra, aliased or wrong-scope inputs remain refused. No workspace access, native editor, Git command, permissions change or Apply was exercised.

Integration parent 54e07a45.

## 2026-12-22 — Check only exact packaged startup payload in a staged Corporate root

112/112 portable archive/CLI checks passed versus 106/106 prior, with exact separately staged known files, locked non-package settings and an unlisted ordinary model, same-length replaced runtime and starter bytes, stale or absent seed files, and invalid archive refusal before inspecting the staged path. Active documentation no longer describes an unverified whole-data transplant. No existing workspace, migration, account, startup, clean Windows or real upgrade acceptance was exercised.

Integration parent e1b5446e.

## 2026-12-22 — Keep delimiter-aware citations accurate after file moves

82/82 source-linked KnowledgeIndex and actual temporary SQLite controls passed versus 80/82 exact prior. Two prior failures covered the equivalent tab alias losing IDs and a changed destination losing previous-citation protection. Successful distinct delimiter extraction and independent copies also passed on prior. No user corpus, Windows file custody or WinUI was executed.

Integration parent 1c61e2b0.

## 2026-12-22 — Project only exact retained Desktop history during local recovery

52/52 source-linked SQLite and guard controls passed versus 46/52 on exact prior. Mixed synthetic source kept exact ordinary JSON, an accepted local comic BLOB and a bound completed receipt, excluded private/orphan/unscoped/deleted-page markers, and refused unresolved ordinary work or an unknown table. The committed WAL test passed and source DB/WAL bytes stayed unchanged. Active quarantine ordering and rollback are unchanged. No real user backup, Windows handle behavior, desktop promotion or paired device was exercised.

Integration parent f1dfe215.

## 2026-12-22 — Keep a known unreadable saved controller layout from falling back

15/15 focused controls with real temporary RawPadMappingStore and extracted production navigator scan passed versus 10/15 on prior. Covers custom precedence, malformed and error-marked mapping, ordinary missing fallback, sibling device selection and unchanged files. Store cases that appear indistinguishable from absence, Windows HID, Playnite, TV output and physical controller remain NOT RUN.

Integration parent 5ed3a86b.

## 2026-12-22 — Respect exact ownership and limits during selected video playback

135/135 source-linked video policy and UI wiring controls passed, with 129 inherited controls also passing on exact prior. Six new cases cover deferred first position, lower exit after confirmed entry, retired in-range ownership and no premature end clamp. A backward seek before the first positive in-range sample remains indistinguishable from seek lag; no claim to cover it. Native WinRT/WinUI, real audio/video playback and renderer/export were not run.

Integration parent 8aabc83b.

## 2026-12-22 — Preview the exact adopted video starting image from normal Chat

171/171 source-linked app policy/composer, existing adoption and bounded real PNG controls passed; 148/148 inherited checks passed on exact prior. Covered changed source/destination and adoption pin, retired or crossed conversation/fork/private scope, changed/corrupt PNG, local held custody and no fallback. Six touched files parsed; no media generation, upload, native decoder, WinUI, or rendered character consistency was tested.

Integration parent 0619d8d2.

## 2026-12-22 — Corroborate the exact stack across the three DPI captures

144/144 portable parser checks and 25/25 inert wrapper checks passed, compared with 122 and 24 inherited checks, respectively. Mixed builds, stale cutoff, wrong TRX or Desktop inventory, missing or linked receipt and unsupported attestation fail the strict review. Already measured artifact hashes are recorded; no new native actions or claims. Real Windows interaction, physical DPI capture and owner-only acceptance remain NOT RUN.

Integration parent 96e598b5.

## 2026-12-22 — Let reviewed research Stop preempt a single status read

83/83 focused source-linked presenter and wiring controls passed, including six new gated read/Stop/peer cases; 77/77 inherited controls also passed on exact prior. Three files parsed; existing Stop route and receipt, no-retry behavior, publication policy and schedules are unchanged. No native WinUI, active research job, Gaming, external request or real Stop was executed.

Integration parent 3a1bd547.

## 2026-12-22 — Check exact MSI registration during opt-in lifecycle evidence

37/37 source-extracted synthetic checks passed, including compiling the read-only Windows interop without invoking it. The 46/46 lifecycle pin/scope and 66/66 payload checks remained green on prior and candidate; existing MSI/repair evidence scripts also passed. ProductCodes are read from the exact held inputs, and reports keep fixed stage observations without those identifiers. No MSI install, upgrade, repair, removal, registry write, UAC, actual native Installer query, signature or release was performed.

Integration parent 6cc78244.

## 2026-12-22 — Page dense saved symbol line windows without losing declarations

74/74 production source-linked SQLite and application wiring checks passed versus 70/74 on the prior behavior. Tested a 25-declaration cap crossed on one physical line, ASCII case and exact UTF-8 ties, next/previous, following line, wrong or removed anchor, and the unchanged saved database. All eight touched files parsed. No workspace source was reopened and Windows/WinUI or LSP was not run.

Integration parent c8fee3f7.

## 2026-12-22 — Derive test counts and digest from one held TRX

39/39 focused portable PowerShell checks passed versus 37/39 on exact prior; 12/12 Corporate case selection/bounds/no-skip assertions and the inherited standalone TRX parser also passed. Documentation now states four required Corporate cases and two separately environment-conditional cases. No native Windows test execution, actual worker, signed artifact, or Corporate acceptance was attempted.

Integration parent 1dac4b55.

## 2026-12-22 — Do not present filtered MCP output as a precise completion count

411/411 source-linked focused and regression controls passed versus 409/411 on exact prior behavior. The two previous failures were a filtered single response and a filtered final round after one successfully interpreted synthetic tool call. Normal stop/length and native tool receipts retain exact independently observed usage. No live provider, billing, Windows or UI evidence.

Integration parent 77549241.

## 2026-12-22 — Bind story continuation to the exact preceding clip

Compiled managed Core and replayed 216/216 exact source-linked media, recovery and framing controls. The real restarted job store and local fake Comfy endpoint refused a same-size replacement and an old unverified receipt before any decode, upload or second POST; a matching saved clip and a newly finished exact clip produced one continuation each. Two supplementary Linux FFmpeg checks decoded the expected red and blue final frames from verified private copies. Added the explicit global namespace for an existing recovery-test channel declaration; not a skipped assertion. No native Windows handles, live Comfy/GPU, generation, media identity or resident runtime evidence.

Integration parent 6bc7f1f3.

## 2026-12-22 — Retire the exact local named session after confirmed revocation

10/10 source-linked presenter controls passed versus 4/10 on exact prior behavior, with sibling, replaced, cancelled and ambiguous operations retaining their prior behavior. The exact already existing same-peer status response alone can retire the reviewed asset session; no extra status, end, audit or data request. WinUI, DPAPI, Windows named-account sign-in and Corporate acceptance remain NOT RUN.

Integration parent b68896e2.

## 2026-12-22 — Distinguish broad model discovery from a single repository refresh

295/295 source-linked focused and regression controls passed versus 284/295 on exact prior behavior with the additive DTO seam, including production discovery/advisor/presenters and inert publisher metadata responses. A single-repository lookup stayed browseable without certifying broad freshness; existing explicit cooldown and later four feed checks remained unchanged. No live publisher, weights, AUTO authority, Windows UI or RTX 5080 inference.

Integration parent 61d787fb.

## 2026-12-22 — Respect explicit blank Excel formatting in structured indexing

Compiled managed Core and replayed the production structured extractor/index with real Open XML workbook fixtures and SQLite: 23/23 focused and existing regression checks passed, including retention and fresh replacement of the v4 projection and an unaffected neighboring file. The six new direct-format assertions passed versus 3/6 on exact previous extractor. No real user files, native Excel, Windows, or equivalent classic/archived formatting proof.

Integration parent 3f18a339.

## 2026-12-22 — Preserve shared conversation data when appending phone text

18/18 focused Core controls passed: five real ASP.NET TestServer/SQLite HTTP scenarios and 13 store regressions. 29/29 focused Kotlin controls passed with real DTO serialization and eight linked application callbacks. Checked old Core refusing the append body, exact successor receipts, two consecutive appends, a stale Desktop revision, one winner across concurrent requests, and private or wrong-ID refusal. No real paired Android, Windows or live tunnel run; normal media and regeneration writes are not part of this acceptance.

Integration parent 16516a6e.

## 2026-12-22 — Do not count uncertain Playnite observations toward return

Source-linked Playnite watcher and tracker: 147/147 focused controls passed versus 144/147 on exact prior source, including a plausible successor that disappears, one that resolves to the current session, and a fresh complete exit window with no early restore. Playnite, real game processes, Windows, TV and controller remain NOT RUN.

Integration parent 26ce424e.

## 2026-12-22 — Keep scheduled workflow slots during Gaming

Source-linked automation engine and real temporary SQLite: 8/8 focused controls passed versus 5/8 on the prior implementation with the inert constructor seam. Covers active Gaming, a late transition, a start-and-return pulse, Universal Stop, one next eligible dispatch and no immediate duplicate. Windows, actual games, and pause/resume of already admitted work remain NOT RUN.

Integration parent 2c0f1fe7.

## 2026-12-22 — Bound complete-source SQLite prune without changing its transactional authority

Actual linked SQLite tests passed 10/10 versus 7/10 exact prior. Source, retained documents/chunks/provider vectors, minimum/maximum rowid, retained-only page progression and rollback after partial deletion all matched. EXPLAIN reused the existing source index without an extra sort. Native Windows, 8 GB profile, measured memory and full suite were NOT RUN. BIC-08 stays PARTIAL.

Integration parent 2d6ddbed.

## 2026-12-22 — Require independent same-adapter observations around native test samples

Actual linked test source passed 31/31 (21 inherited, 10 new), versus 21/31 at the comparable exact prior single-read seam. Test-only change brackets each sample without changing its observation window or measuring power. Native Windows DXGI/PDH and real detach/reconnect/eGPU remained NOT RUN. BIC-04 remains PARTIAL.

Integration parent 30d33506.

## 2026-12-22 — Keep unsent workflow input in the exact retained paired Android review

Linked Kotlin passed 18/18 pure receipt/draft controls and 15/15 exact extracted ViewModel with inert transport. Exact Compose binder/dialog compiled. The preceding source stored the review and text solely in composition memory; no prior physical rotation was run. APK, physical Android/paired Windows, real workflow and full suite were NOT RUN. PRX-AUTO-005 stays PARTIAL.

Integration parent 6c3e208d.

## 2026-12-22 — Keep pinned upgrade properties bound to the exact held MSI pair

Actual linked PowerShell synthetic preflight passed 7/7 versus 4/7 exact prior, plus 46/46 permanent lifecycle guard, 18 existing portable pair and 66/66 payload checks. Three read-only command output/exit comparisons matched exact prior. No native MSI property read, Windows, installation, elevation, signing or full suite was run. BIC-07 stays PARTIAL.

Integration parent 0b0aa4fb.

## 2026-12-22 — Do not let the already disposed old media timer block new authorized work

Actual extracted scheduling/readiness and linked coordinator checks passed 21/21 versus 15/17 comparable exact prior. Both older boundary cases threw before progression; new owner, elapsed window, unchanged lifecycle/lease and real callback exceptions remained distinct. Two sources parsed. No native Windows, real model, Comfy, GPU or full suite was run.

Integration parent 8734e17c.

## 2026-12-22 — Keep an unsent ordinary message edit on its exact live visit

Actual linked coordinator passed 5/5, and 17/17 inherited Chat privacy source checks passed on both versions. Existing extracted modal callback passed 7/7, including 3/3 comparable cases versus 1/3 exact prior. WinUI, actual model, real user history and full suite were NOT RUN. BIC-06 stays PARTIAL.

Integration parent a2d7fc8b.

## 2026-12-22 — Keep the existing HDR setter on the exact journal monitor

Actual linked controller, rollback, journal, managed ABI and inert target fixtures passed 72/72 versus 51/53 comparable exact prior, plus 19 new inert target controls. Previous boundary fixtures wrote the replacement on apply and restore. Nine C-sharp sources parsed. No native Windows call, HDR write, driver, television, actual rollback or full suite was run.

Integration parent 3ec84f07.

## 2026-12-22 — Leave a passive route from completed Speech packages to existing local file checks

Actual linked presenter/Core typed guided receipts passed 63/63 versus 61/63 exact prior, plus 9/9 exact extracted navigation callbacks. Other Ready lanes stay hidden; wrong, replaced, cancelled or retired receipts cannot navigate. Native WinUI, actual speech/runtime, local model verification and full suite were NOT RUN. BIC-13 stays PARTIAL.

Integration parent 1d9453c5.

## 2026-12-22 — Retire an obsolete D-pad axis only after exact opposing-button calibration

Actual linked raw sample, mapper, JSON store and extracted existing panel callbacks passed 86/86 versus 80/86 exact prior. The old exact synthetic Up case also emitted Down. Other plane, duplicate/skip/mixed/reset and unrelated stick hat were covered; three sources parsed. No physical controller, WinUI, Playnite, TV, native Windows or full suite was run.

Integration parent 0527002a.

## 2026-12-22 — Batch existing retained portable media projections without changing row eligibility

Actual linked real SQLite projection passed 38/38 versus 36/38 exact prior; 259 synthetic media links used 3 statements instead of 259, preserving exact retained order and IDs. Binary parent filtering, off-scope and malformed rows, and rollback were covered. All 33 included inherited controls passed; one unrelated migration was not included. Native Windows, real backup, elapsed performance and full suite were NOT RUN. BIC-15 stays PARTIAL.

Integration parent 426803d1.

## 2026-12-22 — Stop portable restore staging at the next bounded cancellation boundary

Actual linked ZIP and SQLite fixture passed 5/5 versus 2/5 exact former extractor. Stored and deflated interruption stopped at the existing stage without opening the second store; a clean rerun retained exact bytes and SQLite quick_check. All 14 staged paths were checked before the unchanged commit/rollback boundary. Native Windows, live backup, packaging and full workflow suite were NOT RUN. BIC-15 stays PARTIAL.

Integration parent d5941f05.

## 2026-12-22 — Keep local speech partial-stage cleanup on the exact held file

Actual linked core, staging and synthetic disk/failure controls passed 43/43 versus 33/35 comparable exact prior. Both prior cancellation/failure cases left incomplete bytes; new controls covered collision, explicit cleanup failure, Gaming and valid/failing worker outcomes. Native Windows disposition, mic/audio, actual inference and full suite were NOT RUN. BIC-13 stays PARTIAL.

Integration parent 6381bb42.

## 2026-12-22 — Assert the existing exact adapter timestamp contract before negative cases

Actual linked hardware suite passed 150/150 versus 144/148 exact prior. The four former precondition failures were outdated null expectations on already documented DXGI-bound NVIDIA rows; no rejection was weakened, production behavior was not changed, and two new standalone timestamp negative controls passed. Native Windows, GPUs and full suite were NOT RUN. BIC-04 remains PARTIAL.

Integration parent ce077cc3.

## 2026-12-22 — Keep exact saved text diff review across an executable-bit change

Actual linked saved diff replays passed 184/184 versus 181/184 exact prior, plus 2/2 extracted read-only display callbacks. Three synthetic Git-produced diff fixtures verified identical raw bytes, exact supported mode change and source/hunk behavior. Native WinUI, actual editor integration, real workspace and full suite were NOT RUN. BIC-09 stays PARTIAL.

Integration parent 58caa419.

## 2026-12-22 — Verify exact prepared Wan image-to-video assets without a runtime launch

Actual linked replay passed 96/96 versus 84/85 comparable exact prior, with 11 extra missing, reordered or mismatched package controls. Existing speech/legacy controls stayed unchanged. Exact CLI compiled; Linux returned NOT RUN before input reads. Native handles, real model-file hashing, GPU fit, rendering, Windows and production Wan 14B I2V/S2V are NOT RUN or not implemented. BIC-13 stays PARTIAL.

Integration parent c6b8c743.

## 2026-12-22 — Batch exact semantic manifest writes without moving transaction boundaries

Actual linked typed C-sharp/SQLite tests passed 36/36 versus 35/36 exact prior. Synthetic full 335-row and incremental 130-row projections used 3 and 2 actual UPSERT statements versus 335 and 130, with no-op zero. Exact hashes, times, IDs, manual links and pending retry remained unchanged; late cancellation rolled back all manifest rows. Native editor, LSP, 50000-file run and full suite were NOT RUN. BIC-10 stays PARTIAL.

Integration parent ce638d32.

## 2026-12-22 — Bind the dedicated-memory sample to the fresh exact inventory

Actual linked sampler/binding/Core new attach, replacement, detach and mismatch tests passed 6/6 versus 0/6 exact prior. Focused broader run was 144/148 versus 138/148; the same four inherited NVIDIA control assertions failed on both. A separate disposable negative-case replay after correcting the preliminary assertion passed 148/148 versus 142/148. Existing tests were not changed solely for green. Five sources parsed. Native AMD/Intel/eGPU, DXGI/PDH/Windows and full suite were NOT RUN. BIC-04 stays PARTIAL.

Integration parent 7b4bf855.

## 2026-12-22 — Yield online model-set review to existing foreground work

Actual linked exact online and local review tests passed 56/56 versus 52/56 exact prior using small held shards and inert publisher HTTP. Four previous cases continued or published evidence despite transfer/generation, including a generation that already ended. Existing Internet permission revocation and valid whole-set controls passed. No live publisher, GPU, Windows, installation, inference or full suite was run. BIC-16 stays P0 PARTIAL.

Integration parent 85ad03bb.

## 2026-12-22 — Stop future paged PDF embedding batches without publishing unfinished pages

Actual linked PdfPig and SQLite tests passed 49/49 versus 47/49 exact prior, plus 2/2 separate repeated-cancellation replay on the same sealed source. Both normal returning and throwing provider cases retained the exact hidden 16-page prefix; only unfinished pages were later processed and published atomically. No native Windows, live ONNX, 8 GB/large-corpus validation or full suite ran. BIC-08 stays PARTIAL.

Integration parent b896711b.

## 2026-12-22 — Admit only modern Ollama text shapes before resolving the embedding engine

Actual linked mapped ASP.NET RequestDelegate and existing unloaded embedding service checks passed 130/130 versus 122/130 exact prior. Literal empty, nonempty ordered input, malformed cases, cancellation, truncation and legacy controls were verified. No live listener, external SDK, actual model, Windows or full suite was run. BIC-05 stays PARTIAL.

Integration parent 27488ec6.

## 2026-12-22 — Do not suppress corrected recent research that changes an explicit English negation

Actual linked research collection and draft pipeline with inert search/page callbacks passed 125/125 versus 123/125 exact prior. The two chronological reversal cases remain visible with exact recent quotations, and normalized apostrophe/punctuation-only reprints are still deduplicated. No live search, external publishing, Windows or full suite was run.

Integration parent 7975d672.

## 2026-12-22 — Keep ordinary follow-up animation on the exact current storyboard still

Actual linked fixture using real local synthetic PNG and serialized/reopened conversations passed 361/361 versus 354/361 exact prior. Seven stale or incomplete storyboard cases refuse; the prior valid direct, current and motion-only cases remain allowed. Native WinUI, synthesis/renderer, visual identity, model inference and full suite were NOT RUN. BIC-13 stays PARTIAL.

Integration parent 27d7db2f.

## 2026-12-22 — Require the shipped app-local managed Core assembly in Corporate Portable

Actual linked startup/controller and xUnit source checks passed 26/26 versus 23/26 exact prior, plus 8/8 inert PowerShell archive/stage controls. Missing or wrong-type System.Private.CoreLib.dll can no longer reach default packaged dispatch. No archive build, process load, Windows clean PC, EDR, install or full suite was run.

Integration parent 331e6609.

## 2026-12-22 — Keep physical FPS evidence on the originally selected manifest path

Actual linked Python CLI suite passed 60/60 versus 59/60 exact prior; the one prior red fixture covered four strict redirected input subcases across physical and prepare modes. Ordinary relative/canonical captures and legacy diagnostics remained green. Native Windows, real game, hardware and PresentMon were NOT RUN.

Integration parent e4ed2752.

## 2026-12-22 — Keep a confirmed phone workflow receipt independent of unrelated refresh failures

Kotlin linked actual refresh/fence and receipt logic with inert API passed 25/25 versus 19/23 comparable exact prior. Four prior errors discarded or withheld valid statuses after independent failures; the candidate kept only bounded IDs, statuses and exact dependencies. Exact WorkflowSection linked Compose compilation passed. Physical Android, paired Windows, device network, workflow execution and full suite were NOT RUN. PRX-AUTO-005 remains PARTIAL.

Integration parent 8ff68dae.

## 2026-12-22 — Add optional host capacity observation to the exact shortlist check

Actual linked inert PowerShell tests passed 492/492 including all 305 exact prior inherited controls. Existing same-Core fixed status reads, independent inventory/CUDA agreement, shared memory rejection, stable observations and redacted results were covered. Native Windows, installed GPU, WinUI, inference, fresh publisher data and actual benchmark were NOT RUN. BIC-16 stays P0 PARTIAL.

Integration parent 3d36120b.

## 2026-12-22 — Do not qualify ambiguous SSE representation as equivalent benchmark evidence

Actual linked transport observer passed 68/68 versus 60/68 exact prior; all 56 inherited controls remained green. Independent cell-evidence regression 314/314 and fresh Add-Type compilation passed. Live APIs, actual models, GPU, Windows and matched competitor performance were NOT RUN. BIC-03 stays PARTIAL.

Integration parent f604da27.

## 2026-12-22 — Keep existing Character Studio actions reachable at narrow widths

Source-linked actual C-sharp layout logic with inert WinUI measurement and arrange passed 13/13, including 5/5 comparable checks versus 3/5 exact prior. Modeled 560-pixel windows, wide inline, localized labels, collapsed busy and unchanged child identity/order were covered. Three sources parsed. Native popup, WinUI, DPI, FlaUI, trainer/model action and full suite were NOT RUN. BIC-06 stays PARTIAL.

Integration parent e2bd2766.

## 2026-12-22 — Keep NoWinner clear without stale speed evidence

Actual linked publication guards passed 24/24 versus 18/24 exact prior; exact service/endpoint branch callbacks with inert evidence passed 6/6 versus 2/6. Valid current measured NoWinner and negative without speed remain unchanged. No live model, Windows, RTX, socket, benchmark or full suite was run. BIC-16 stays P0 PARTIAL.

Integration parent 42867ca3.

## 2026-12-22 — Do not infer a live visual offer against an explicit publisher declaration

Actual linked media discovery and Hugging Face adapter/store tests passed 318/318 versus 314/318 exact prior with inert transport. Four incompatible declared modalities each changed from four asset GETs and one persisted visual offer to zero. Declared supported and missing/blank fallback controls remained green. Live Hugging Face, downloads, native Windows, renderer and full suite were NOT RUN.

Integration parent 8a1cfdf4.

## 2026-12-22 — Bind optional SBOM validation and manifest evidence to the same bytes

Actual linked PowerShell optional SBOM/final guard passed 9/9 versus 3/9 exact prior on synthetic files; 13 inherited existing-manifest checks and 21 inert signed byte-join checks passed. Optional absent, unchanged and BOM cases stayed green, while definite removal or replacement failed. Native Windows, MSI launch, signing and full suite were NOT RUN. BIC-07 stays PARTIAL.

Integration parent 62eb3974.

## 2026-12-22 — Require a positively retained row before automatic local history recovery

Actual linked HistoryBackupSafety and Microsoft.Data.Sqlite passed 3/3 focused cases versus 1/3 exact prior, plus 29/29 inherited controls on both. Ordinary false and old missing-marker copies remain recoverable, ambiguous or private-only snapshots neither rank nor stage, and original files remain unchanged. Mixed backups are not sanitized by this slice. Native Windows, paired Android/PC, live history and full suite were NOT RUN.

Integration parent 3c5d0f9a.

## 2026-12-22 — Include authored local Word block controls in visible extraction

Actual linked WordExtractor and WordCurrentText with real synthetic OpenXML DOCX passed 4/4 versus 1/4 exact prior. Ordered nested/table references, malformed and placeholder exclusion, hidden/deleted text, stored bound-control content and existing budgets were covered. Native Office/UI, SQL indexing runtime and full suite were NOT RUN.

Integration parent d349e065.

## 2026-12-22 — Keep selected-TV boot and hot-plug claim on the same attested Core

Actual linked shell/client/custody and source contracts passed 166/166 versus 152/166 exact prior. Nineteen inert shell cases include witnessed boot carry, replacement during boot or before dispatch, single admitted cold start, and fresh reconnect. Native Windows, TV/HDMI/eGPU, Playnite, launcher/power/Game Bar/helper effects, UAC, games and full suite were NOT RUN.

Integration parent 95943cfa.

## 2026-12-22 — Allow exact read-only receipt checks during pending independent review

Actual linked SQLite, TestServer owner route and App parser/state/wiring checks passed 78/78 versus 71/78 exact prior. Replaced attempts and changed receipt, Core or verdict retire the check. The verifier delegate was inert; no signing, key access, Computer Use action, native Windows, CNG, WinUI or whole suite ran. UAI-07 remains PARTIAL.

Integration parent 41b5c25d.

## 2026-12-21 — Preserve existing phone stand through holes during exact width edits

Two actual synthetic binary STL geometry and linked same-Chat cases passed versus 0/2 exact prior, plus 14/14 related inherited controls. On one raised stand, both exact 5 mm openings retained original positions, independent probes checked closed triangles and bed contact, and the inverse returned byte-identical prior STL. Four sources parsed. Native WinUI, natural-language inference, installed-app file publication, slicer, printer and physical fit were NOT RUN.

Integration parent 98788d07.

## 2026-12-21 — Keep contradictory direct-provider reply totals out of exact token accounting

Actual linked direct HTTP/SSE dispatcher, downstream bridge and reader passed 269/269 versus 263/269 exact prior with a real synthetic loopback listener; all 257 inherited cases passed, including existing vLLM exact render/generation byte equality. Verified exact serialized cap, matched terminal model/response identity and unchanged output. No live provider, model inference, Windows or full suite was run. BIC-11 stays PARTIAL.

Integration parent e67d7c1d.

## 2026-12-21 — Index exact Roslyn C-sharp script declaration lines for Saved Symbols

Actual linked pinned Roslyn and SQLite registered, ordinary, detached and saved-line checks passed 113/113 versus 110/113 exact prior. Physical line mapping, stale anchor rejection, unchanged neighboring aliases and .cs identity/manual links were covered. Six sources parsed. Native Editor/WinUI, LSP, 50000-file benchmark and complete solution were NOT RUN. BIC-10 stays PARTIAL.

Integration parent 698f1400.

## 2026-12-21 — Give the same 4B launch one fresh idle interval after foreground work

Actual linked idle service, coordinator and passive stop tests passed 171/171 versus 163/171 exact prior; all 160 inherited cases passed. Writer drain and queued cancellation, fresh stamps, unchanged native consent/Gaming/shutdown fences and no duplicate cache request or attempted stop were covered. Native Windows process/descendant exit, live ComfyUI/4B, GPU/VRAM/watcher/WinUI and full suite were NOT RUN.

Integration parent 4c66a0ca.

## 2026-12-21 — Keep new story output compatible with its exact reviewed plan through recovery

Actual linked candidate passed 130/130; all 114 normal comparable cases passed versus 105/114 exact prior, plus 16 candidate recovery/durable controls. Linked exact normal and recovered paths used small real FFmpeg artifacts, persisted and reopened job receipts, and did not publish definite observed mismatches. Eight sources parsed. Native Windows, WinUI, Comfy rendering, real GPU, playback and full suite were NOT RUN. BIC-13 stays PARTIAL.

Integration parent 69995963.

## 2026-12-21 — Cancel only exact still-queued workflow steps after owner review

Actual linked TaskStore, ASP.NET endpoint/delegates and App session/source controls passed 87/87 including 14 new cases; all 73 comparable exact-prior regressions passed. Tested exact durable receipt, concurrent claim, held SQLite writer, transaction rollback, scope/identity failure, unchanged mixed statuses on reopen and no implicit retry. Seven sources parsed. Native sockets, WinUI, a real task or game and full suite were NOT RUN. PRX-AUTO remains PARTIAL.

Integration parent b898efa8.

## 2026-12-21 — Use unanimous held managed package family evidence for starter advice

Source-linked Advisor, Start, Onboarding and package scanner replay passed 207/207 versus 200/202 comparable exact prior. Both dual and triple managed configurations lacked the positive exact-family advice on the prior, and all 185 inherited cases passed. Scope, custody, bounds and withdrawal were covered using synthetic local binaries and injected object identity. Six sources parsed. Native Windows custody, load, signed-binary membership, RTX fit, speed, Vision and full suite were NOT RUN. BIC-16 remains P0 PARTIAL.

Integration parent 428dd0a6.

## 2026-12-21 — Keep oversized task results out of workflow status checks

Actual linked SQLite TaskStore, ASP.NET JSON results and Desktop receipt reader passed 68/68 versus 47/68 exact prior. One synthetic result produced 307846 ordinary response bytes and 62 negotiated status bytes; the old review could not read beyond its 256 KiB cap. Headerless body parity, owner restrictions, cancellation, strict framing and privacy omission were covered. Six sources parsed. Native WinUI, sockets, workflow execution and full suite were NOT RUN. PRX-AUTO remains PARTIAL.

Integration parent 9b830327.

## 2026-12-21 — Refuse incompatible explicit Wan start-image canvases before submission

The full isolated managed source compiled and the actual linked plan, existing HTTP response, queue, direct runner and recovery controls passed 121/121 versus 115/121 exact prior. Compatible 640x352, 1280x720 and 352x640 reached the original graph unchanged; historical outputs and the text-only preset remain unchanged. Actual ComfyUI, model rendering, native Windows, GPU and full suite were NOT RUN. BIC-13 stays PARTIAL.

Integration parent d58863ad.

## 2026-12-21 — Preserve the exact revocation receipt across a definite refusal

Actual linked SQLite and existing route delegates passed 7/7 versus 5/7 exact prior and three C# sources parsed. Positive historical recovery, expiry, failure nonce, ambiguous SQL abort and existing supersession/retirement behavior were covered. Native sockets, WinUI, Windows vault and full suite were NOT RUN.

Integration parent 38f40a47.

## 2026-12-21 — Overlap bounded broad publisher metadata without changing authority

The actual Start refresh state machine, publisher adapter, Core discovery and persisted catalogue passed 160/160 with linked inert transport versus 156/160 exact prior; all 153 inherited controls remained green. On the same eight details and four feed calls, three versus one held requests overlapped. Multiple rate limits use the largest observed Retry-After, and cancellation never publishes partial rows. Two sources parsed. Live Hugging Face latency, WinUI, downloads, model use, hardware fit and full suite were NOT RUN. BIC-16 remains P0 PARTIAL.

Integration parent c3dcd057.

## 2026-12-21 — Bind Advanced manual promotion to the exact measured pair

The actual linked Advanced click/dialog replay passed 9/9 versus 2/9 exact prior. Helper and Contracts checks passed 13/13, and actual proof-bound ASP.NET endpoint/delegate checks passed 29/29 with inert runtime. Stale ledger/reference cannot reach the writer; exact fresh proof reaches it once. Eight C# sources were parsed. Windows/WinUI, RTX, real inference/promotion and full suite were NOT RUN. BIC-16 remains P0 PARTIAL.

Integration parent 4ebd02ce.

## 2026-12-21 — Attribute fixed offline checks in named Corporate security history

Actual linked SQLite/session/endpoint-delegate replay passed 233/233 before exact affected-row tightening; the final patch passed 7/7 focused cases. The comparable exact-prior route group passed 50/56, failing all six new route cases. Cross-account/role history, session and vault retirement, SQL failure and retention were covered. Twelve sources parsed. Native Windows, WinUI, ACL/DPAPI, real model use, backup/restore, HTTP socket and the whole solution were NOT RUN. Corporate access and audit stays PARTIAL.

Integration parent a66ab62d.

## 2026-12-21 — Bound Stop for known Create image jobs without asserting cancellation

Actual linked MediaJobClient and cancellation sender on inert HTTP plus English and Italian view callbacks passed 15/15 versus 8/15 exact prior. A single existing request uses a two-second deadline and headers only, with no request for an already observed terminal cancellation. Full suite, native Core, WinUI and rendering were NOT RUN. BIC-13 stays PARTIAL.

Integration parent 7f77b1f0.

## 2026-12-21 — Compare a saved storyboard clip with its recorded start image

125/125 linked candidate tests, 112/112 inherited exact-prior controls, and 12/12 source-wiring checks versus 1/12 exact prior. Real synthetic SQLite, held PNGs and a three-frame FFmpeg MP4 exercised the read-only path. Native Windows, WinUI, playback, inference and character continuity were NOT RUN. BIC-13 stays PARTIAL.

Integration parent 54bea9c8.

## 2026-12-21 — Batch the existing saved history staging writes

Actual linked SQLite and typed repository history replay passed 21/21 on candidate and exact prior. One synthetic 257-observation reconciliation executed 3 staging INSERTs versus 257, preserving scoped results, saved identities and ordinary topology. Syntax checks passed for two sources. Git invocation, elapsed benchmark, live LSP, native Windows and 50000-file acceptance were NOT RUN. BIC-10 stays PARTIAL.

Integration parent 1cbe4f05.

## 2026-12-21 — Reuse immutable saved diff search coordinates across pages

Portable semantics passed 157/157 on both candidate and exact prior. One deterministic synthetic search of 1000 matches followed by seven jumps scanned 1000 instead of 8000 records with identical results. A 1025-match case goes through the normal scan. Two sources parsed. No source reopening, actual editor execution, Windows, WinUI or elapsed benchmark ran; BIC-09 stays PARTIAL.

Integration parent cb8368ac.

## 2026-12-21 — Explain a definite staged release envelope mismatch without recovering it

Portable verification passed 40/40 vs 36/40 on the exact prior, plus 24/24 linked existing staged-review xUnit cases including unchanged installer-side rejection on synthetic bytes. No native Windows, MSI launch, UAC, actual certificate, signing, release or live network ran. BIC-07 stays PARTIAL.

Integration parent f47cbe39.

## 2026-12-21 — Read complete visible PPTX slides from the existing authorized local Office source

Portable verification passed 55/55 versus 32/33 exact-prior comparable controls using real synthetic held PPTX and the existing owner Settings and local search renderers. The exact predecessor did not admit the held synthetic deck. Eight sources parsed. No user/production contents, native Windows path custody, Office process, WinUI, API account or full suite was run.

Integration parent f61447db.

## 2026-12-21 — Leave guided setup polling when an exact landed set awaits owner verification

Portable linked state-machine and presenter/view fixtures passed 12/12 versus 8/12 exact prior, plus one permanent xUnit case. Existing job IDs and the exact reviewed reference are kept. No network, runtime start, activation, real downloads, native WinUI or full suite were run.

Integration parent 50f64042.

## 2026-12-21 — Reserve the actual direct reply budget for WinML and ExLlama

Portable verification passed 40/40 vs 30/40 on the exact prior using the actual linked builder, fitter and both worker serializers. The previous direct wire could carry 4224 tokens for an explicit cap of 24. Exact boundary, normalization, cancellation and original fallback headroom were covered. Three C# files parsed; workers, real tokenization/model inference and native Windows were NOT RUN. BIC-11 stays PARTIAL.

Integration parent 61ee80a9.

## 2026-12-21 — Show exact missing parts of an owned split set without offering repair

Portable verification passed 25/25 vs 21/25 exact prior using actual synthetic managed files, typed route and App output, plus 7/7 permanent controls. The existing single no-store owner GET gains a conjunctive opt-in; no live request, hash of model bytes, runtime, activation, install, Windows or full suite was run. BIC-16 stays P0 PARTIAL.

Integration parent e0603087.

## 2026-12-21 — Keep automatic-TV post-attempt observation passive

Portable verification passed 121/121 vs 114/121 on exact prior extracted queue and probe with inert transport. Accepted and failed attempts, stopped or replaced Core, retirement during reads, incomplete observations and a fresh OS connection were covered. Two C# sources parsed. No Core, Playnite, native Windows, TV or controller was run.

Integration parent 1024843e.

## 2026-12-21 — Check the exact Corporate MiniLM leaf on approved removable installations

Portable verification passed 17/17 vs 12/17 exact prior with actual linked role/root/held admission and inert native boundaries, plus 11/11 xUnit. No model contents, launch, credentials, data root changes, real Windows/removable volume or native ACL and DPAPI tests ran.

Integration parent 3a048939.

## 2026-12-21 — Review and save a local dataset from selected physical PDF pages

Portable verification passed 18/18 using real PdfPig synthetic PDFs, exact preview and stored JSONL plus actual owner filter and inert Core receipt, versus 5/5 exact prior legacy checks with no selected-page route. Source or range changes, browser and paired clients refuse. Six C# sources parsed. No user file, training, native Windows handles, WinUI or live Core was run.

Integration parent a52cb63c.

## 2026-12-21 — Distinguish verified Vision projector evidence from a filename hint

Portable checks passed 13/13 versus 8/13 on the exact prior, plus 12/12 projector xUnit, using actual source-linked manifest association, managed inventory and advice JSON, Core tier and maintenance criteria and App predicates. Existing manual selections remain. No host, file download, runtime, native Windows or GPU was run. BIC-16 stays P0 PARTIAL.

Integration parent 56ced78a.

## 2026-12-21 — Refit the exact supported same-chat phone stand width

Portable geometry and ordinary Chat checks passed 40/40. Actual raised and thickness-refitted synthetic stands at 72 to 55 and 72 to 72.1 mm retained exact other recipe parameters, bilateral material and opening evidence, and exact inverse STL bytes. The exact predecessor refused both new intents and the old actual Core responded with thickness-only guidance. The boundary fixture admits a 0.149 mm serialized difference and refuses 0.151 mm; 100 mm in the tested held recipe remains refused. Seven source and isolation checks passed. No native Windows, slicer, printer, physical fit or whole-range guarantee.

Integration parent f1ea812c.

## 2026-12-21 — Skip cache reclamation when media admission is not RAM-only

Portable checks passed 11/11 vs 5/11 with actual ExecutionResourceGuard and extracted reclaim flow using inert runtime operations. The exact predecessor could perform an unnecessary cache release and settle and then readmit a thermally refused request; the candidate performs neither. No process, actual GPU temperature, Comfy, model or native Windows run. BIC-04 remains PARTIAL.

Integration parent 95c26c0c.

## 2026-12-21 — Keep the inspected Android image region during live resize

Portable K2 and Compose-linked verification passed 13/13, including actual tap and resize callbacks. The exact baseline passed 5/6 and reset a 3x zoom to 1x. Native Android, real Coil device lifecycle, physical foldable and paired Windows were NOT RUN. No API, new request, persisted state or media permission changed.

Integration parent 61208794.

## 2026-12-21 — Retire stale receipt verdicts during task-list refresh

Portable checks passed 8/8 versus 5/8 on exact prior extracted Settings callbacks, and 3/3 versus 2/3 on permanent source contracts. No key, certificate, actual signature operation, native verification, live transport or full suite was run.

Integration parent 4b3085d2.

## 2026-12-21 — Show offline runtime components when the bundled executable is unconfirmed

Portable verification passed 16/16 versus 5/16 on the exact prior, plus three permanent xUnit cases with the actual bundled-CPU evidence helper, contract and App presenter. The existing Setup focus-only callback does not initialize Runtime Manager. No publisher request, runtime start, activation, calibration, Windows or full suite was run.

Integration parent 927842d2.

## 2026-12-21 — Review exact current workflow prerequisites from the confirming Android phone

Portable Kotlin and extracted Compose/VM checks passed 16/16, with 11/12 on the exact baseline where the Italian Workflows chip showed the wrong section. The current read-only review uses exact step ordinals and statuses; stale or unknown state refuses. No API additions, physical phone, Windows pair, workflow dispatch or native lifecycle was run.

Integration parent f7f8fa54.

## 2026-12-21 — Refuse a definitely unrelated ZIP before requesting backup restore

Portable verification passed 35/35 using held synthetic ZIP and digest plus extracted EN/IT Settings callbacks. The exact predecessor passed 27/29 and reached restore confirmation for the same unrelated ZIP. Four sources parsed. No restore, extraction, upload, real user file or Windows was run; BIC-15 stays PARTIAL.

Integration parent daed65f8.

## 2026-12-21 — Review temporary transparent margins on a picked video start PNG

Portable verification passed 23/23 including real decoded synthetic PNG alpha and pixel placement, plus 41/41 linked xUnit versus 40/41 exact old comparator (new wiring absent). Five C# sources parsed. No file save, sync, actual WinUI/WinRT decode, GPU, runtime model or Wan/LTX render ran.

Integration parent 81b4a305.

## 2026-12-21 — Change requested roles across a reviewed unsent workflow range

Portable checks passed 153/153, including 136 inherited baseline cases, 15 new typed authoring cases and two exact extracted EN/IT callbacks. Three C# files parsed. Stale or unsupported scope refuses without changes; no workflow save, model dispatch, authorization or native WinUI action ran.

Integration parent ba47170e.

## 2026-12-21 — Recheck CUDA upgrade advice against the actual observed driver

Portable checks passed 17/17 versus 3/17 on the exact prior. Two permanent source-linked xUnit cases show that revisiting the same cached options selects the earlier compatible offer or none, with exactly one existing catalogue fetch. No extra Blackwell policy, downloads, installation, AWS or native Windows and GPU checks were run. BIC-16 stays P0 PARTIAL.

Integration parent 713b52dd.

## 2026-12-21 — Preserve recent trend evidence that differs by explicit negation

Portable checks passed 122/122 versus 117/122 on the exact prior. Five former NoEvidence cases now retain the admissible recent source through the actual linked batch and draft pipeline with inert collection and stages. Same-polarity duplicate, numeric and recency controls stayed green. No live websites, provider, model or Windows was run.

Integration parent 8c49cb7a.

## 2026-12-21 — Reuse a verified same-chat still across reviewed storyboard scenes

Portable verification passed 167/167, including ten actual SQLite cases with held valid synthetic PNG and three reopened scenes resolving the original bytes and existing animation input stage. Exact prior passed 145/145 existing cases; wiring 5/5 vs 1/5; six C# sources parsed. Invalid, stale, narrated, duplicate, changed or retired selections refuse without partial application. No native Windows, WinUI, hardware, models or animation execution was run.

Integration parent 39bf54bb.

## 2026-12-21 — Find ordinary JavaScript binding declarations without inventing calls

Portable source-linked pinned Acornima and SQLite verification passed 125/126 versus 120/126 on the exact prior, with all five new cold/no-op/incremental navigation and function-shadow cases green. The single inherited unchanged failure is JavaScriptDestructuredRequireNavigationTests.Top_level_const_destructuring_appends_exact_literal_edges_without_suppressing_earlier_hints: existing utility.js/legacy.cjs order differs from its expectation in both runs. Five C# sources parsed. No LSP, WinUI, actual project indexing, full suite or 50000-file benchmark ran. BIC-10 stays PARTIAL.

Integration parent dd115b81.

## 2026-12-21 — Keep the controller Playnite switch with one exact Core

Portable checks passed 18/18 versus 6/18 on the exact prior using actual extracted controller action and typed DTO, reviewed and bootstrap logic with inert transport. The previous positive flow entered EnsureRunning twice; no actual launches were made. Five C# sources parsed. Playnite, native Core startup, TV, Windows and physical controller were NOT RUN.

Integration parent 74037090.

## 2026-12-21 — Keep the primary Model Hub search usable at narrow widths

Portable checks passed 21/22 versus 16/22 on the same extracted builder, measured panel and Enter fixtures. Five narrow/accessibility/wiring cases turn green. One unrelated pre-existing failure remains unchanged on both: Media_search_reuses_the_measured_layout_without_changing_the_action still expects refreshLine, while the actual media action uses its existing separate receiptLine. Two C# sources parsed. No Windows, DPI, FlaUI or live online search was run; BIC-06 stays PARTIAL.

Integration parent b859929e.

## 2026-12-21 — Export ordinary Standard storyboards with fixed fade-to-black joins

Portable verification passed 34/34 including actual linked owner endpoint, assembler and jobs, and 17/17 inherited exact-base controls. Wiring 6/6 vs 1/6 and nine parsed sources. Installed Linux FFmpeg decoded the original 36 frames at 24 fps and 1.5 s, the same scene sequence and silence, and exact four-frame-per-side join effects. Source bytes were unchanged and invalid or changed clips were refused. No Windows, model, GPU or actual WinUI run; BIC-13 stays PARTIAL.

Integration parent 772139d9.

## 2026-12-21 — Do not recommend hardware fit from contradictory Hugging Face metadata

Portable verification passed 22/22 versus 16/22 on the exact prior, using extracted SearchAsync with frozen publisher replies, actual split planning and product footprint/fit estimators. Inert calls verified identical listing and existing detail request counts. Two C# files parsed. Live Hugging Face/Windows/native hardware and model execution were NOT RUN; BIC-16 stays P0 PARTIAL.

Integration parent 93d1b59d.

## 2026-12-21 — Recover verification of an already-created release manifest

Thirteen portable confirmation controls and 21 signed-byte receipt and joining regressions passed, alongside inherited create-only and no-replace checks. The exact predecessor threw destination already exists for the identical verified bytes. No network, signing, extraction, installer, native Windows or update-policy action was run; BIC-07 stays PARTIAL.

Integration parent 0ca86785.

## 2026-12-21 — Batch exact semantic SQLite result loading without changing rank

Actual local SQLite verification passed 7/7 vs 6/7 on the exact prior. The exact predecessor returned the same 131 rows but executed 131 hydration SELECTs against three on the candidate. Tests preserve ranking ties, citations, named roots, file revision, bounded cancellation and provider freshness. Two C# files parsed. Native and real corpus were NOT RUN; BIC-08 stays PARTIAL.

Integration parent 5cc65d27.

## 2026-12-21 — Keep a saved Standard story scene on screen through the end of narration

Portable verification passed 21/21 vs 16/16 exact-base existing cases, plus actual owner/App/route checks 7/7 vs 1/7. Installed Linux FFmpeg decoded exactly eight necessary held frames, retained the late synthetic narration and left the next scene unchanged. Shipped Wan 5B and LTX conditioned graph/job/store source paths produced the positive Standard witness with inert media; excluded lanes refused. Nine sources parsed. Windows, WinUI and GPU inference were NOT RUN. BIC-13 stays PARTIAL.

Integration parent a1e1081a.

## 2026-12-21 — Check the layered Corporate Portable Core before desktop dispatch

Portable verification passed 13/13 versus 7/13 with actual extracted startup and inert dispatch, plus 10/10 source-linked package checks. Three C# files parsed. Existing explicit override, running Core, packaged and legacy behavior are unchanged. Windows, AppLocker, EDR, install-free runtime and corporate launch were NOT RUN.

Integration parent 4997daec.

## 2026-12-21 — Measure actual successful Ollama handler duration

Portable verification passed 340/340 including 23 new controlled-clock cases and 12 real ASP.NET callbacks with inert upstream. The exact predecessor passed 313/317 and lacked four measured successful terminal fields. Ollama JS 0.6.4 consumed all twelve exact route bodies through inert fetch. Four C# sources parsed. Native Ollama process, Windows and live provider or inference were NOT RUN; BIC-05 remains PARTIAL.

Integration parent f6f13f09.

## 2026-12-21 — Reject same-listener pairs as independent benchmark evidence

Portable checks passed 8/8 focused (4/8 exact prior), 314/314 inert producer (312/314 prior), 31/31 saved pair and 162/162 preview. The exact predecessor wrongly classified the same-listener saved pair and preview. No DNS, sockets, external providers, GPU, actual benchmarks or Windows were run; BIC-03 remains PARTIAL.

Integration parent 05422248.

## 2026-12-21 — Keep the exact saved diff search hit visible during comparison

Portable checks passed 171/171 vs 168/171 on the exact prior in the actual extracted review and search controls and saved-diff planner. Covers immediate and delayed search hits, removed-only rows and retirement across hunks, files and modes. Two C# files parsed. Native WinUI, actual file mutation and full suite were NOT RUN.

Integration parent e722b0dd.

## 2026-12-21 — Retire a measured shortlist request across a Gaming transition

Portable checks passed 9/9 versus 3/9 on the exact prior. The actual extracted HTTP admission, publication and canonical runtime epoch paths use inert results with no listener. Coverage includes brief Gaming pulses, held reads, final marker transition, caller cancellation and legacy busy handling. Two C# files parsed. The 30-second budget wiring was checked but not elapsed live; native Windows, model and GPU were NOT RUN.

Integration parent e08e3656.

## 2026-12-21 — Keep incomplete owned-video history observations pending

Portable verification passed 52/52: 29 new and 23 inherited using the complete changed runner, output validator and inert HTTP. Exact prior passed 23/23 existing controls; wiring passed 5/5 vs 3/5. Three C# files parsed. Bounded content and deadline are distinguished from caller cancellation. Windows, actual Comfy, rendering, GPU and complete Server suite were NOT RUN. BIC-13 stays PARTIAL.

Integration parent 0dfdb636.

## 2026-12-21 — Continue long Android Incognito chats within the private request limit

Portable verification passed 22 Kotlin JUnit tests, five actual extracted Send checks and six cross-wire checks against unchanged Core admission. The exact predecessor had 17 inherited Kotlin controls; its oversized count and byte requests are rejected as 400 and 413. Current exact limits forward once to inert Core; unpaired still refuses. Five Kotlin syntax and two resource XML checks passed. No APK, Compose platform lifecycle, real device, paired Windows, model or live request was run.

Integration parent 561ade36.

## 2026-12-21 — Defer passive media-assistant release when foreground work arrives

Portable checks passed 137/137, versus 133/137 on the exact prior, using the actual coordinator and idle service with inert hooks. Four regressions cover queued or cancelled foreground arrival during cache release, arrival at the final retained-handle gate, and a writer completing during the retry interval. Native Windows, Gaming, process stop and VRAM measurements were NOT RUN.

Integration parent 0ffffe41.

## 2026-12-21 — Keep an exact historical workflow restore edit in memory

Portable checks passed 49/49 vs 40/49 on the exact prior, with the actual graph/history and extracted editor callback plus existing SQLite draft regressions. Three C# files parsed. Wrong source, head, peer and ambiguous history refuse without replacing the prior slot. Native WinUI, actual save and workflow execution were NOT RUN.

Integration parent 6a4ca097.

## 2026-12-21 — Reorder every existing text storyboard scene in one Chat save

Portable coverage passed 104/104, including nine actual SQLite SaveCore cases, four current Chat publication cases, and nine EN/IT parser and inverse cases. The exact predecessor passed 82/82 existing controls without the new command. Five C# sources parsed. No rendering, private or paired processing, media operations or native Windows run.

Integration parent 5bf50727.

## 2026-12-21 — Issue a named desktop session before replacing its predecessor

Portable verification passed 182/182 vs 173/182 on the exact prior, including deterministic synthetic SQLite vault and reviewed ownership cases for cancellation, sign-out, role/credential/disable changes, writer contention and competing issuance. Existing limiter, cooldown and private/redacted responses pass. Seven C# files parsed. The configured one-second SQLite busy limit is not an end-to-end timing guarantee. Windows ACL, DPAPI, actual named accounts and native WinUI were NOT RUN.

Integration parent aa1a1db8.

## 2026-12-21 — Withhold disputed AMD and Intel Vulkan capacity in Model Hub

Portable verification passed 202/202. The exact predecessor passed 196 inherited controls and failed both extracted UI comparators by presenting RunsFast on an empty complete inventory. Five source syntax checks passed. Native DXGI, WinUI, dedicated budget on hardware and the complete server suite were NOT RUN. BIC-04 remains PARTIAL.

Integration parent 241209f6.

## 2026-12-21 — Bind Standard single-clip Comfy catalogue validation to its owned runtime

Portable checks passed 28/28 and product wiring 5/5 vs 0/5 on the exact baseline. Full cached managed Contracts, Intelligence and Server compiled offline; the final bounded Server update was recompiled with zero errors and inherited reference and FirstModelAdvisor nullable warnings. No process, endpoint, live inference, GPU, actual Windows or full test suite was run. BIC-13 stays PARTIAL.

Integration parent 9057a68c.

## 2026-12-21 — Recheck the exact two-challenger recommendation before handoff

Portable coverage passed 131/131, including 11 new intent scenarios and the exact extracted UI fence compiled with inert dependencies. The preceding implementation passed 119/120 and lacks the new UI gate. Three C# sources parsed. No real model load, provider, GPU inference, Windows UI or full native suite was run. BIC-16 stays P0 PARTIAL.

Integration parent fe65919d.

## 2026-12-21 — Keep MCP token totals tied to interpreted completion

Portable checks passed 407/407 across the in-memory MCP loop and direct-provider parser and route regressions versus 397/407 on the exact prior. Ten new cases distinguish recognized opaque output in either completed round from ordinary modern tool calls, preserving attributable prompt and cache evidence. Three source syntax checks passed. No live provider, model loading, credentials or native Windows suite was run.

Integration parent 19cf3251.

## 2026-12-21 — Navigate exact declarations in already indexed Kotlin scripts

Focused portable verification: 79/79 across the existing V2 index and real SQLite Saved Symbols, including cold, no-change and changed scans, old-name removal and unaffected-file identities. The exact prior passed 77/79 and failed both new cases. Two source syntax checks passed. Native Windows, 50000 files, AST/LSP and the complete server suite were NOT RUN.

Integration parent 32f05f73.

## 2026-12-21 — Review a single independent GLB part quarter-turn

Portable checks passed 189/189: 173 inherited geometry cases and 16 new cases, plus 9/9 with the actual extracted command and inert WinUI. The exact prior lacks the new command contract (0/1 versus 1/1). Native WinUI, actual file saving, collision/physical validation and the full Windows suite were NOT RUN.

Integration parent 555e1137.

## 2026-12-21 — Verify exact duplicate document pins in the local workspace

Portable verification passed 47/47: 40 comparable cases with real SQLite and mapped in-memory Core routes plus seven picker and downgrade controls. Exact prior passed 28/40, with the twelve new cases absent. No user corpus, live listener, Windows picker, paired phone, or physical acceptance was run. BIC-08 stays PARTIAL.

Integration parent efdda946.

## 2026-12-21 — Check the layered Portable Desktop prerequisites before launch

The current app-shell root launcher checks the exact produced Desktop companion names alongside app/PaRuX.exe before existing dispatch. Missing/directory reports the fixed missing relative leaf; offline/redirected retains prior unavailable behavior, launcher args and origin unchanged. Same metadata-only product seam, no trust/loaded code claim. Actual linked producer and inert LauncherCore 51/51 vs exact old 44/51, two syntax. No actual child or native Windows/first launch/build/full suite.

Integration parent 96102ed8.

## 2026-12-21 — Stop only the exact saved narration when its control retires

Observe whole and range saved narration through the exact initiating button and attempt. Windowed/full visual reset retires just that attempt before discarding its Stop control; exact unload handlers detach and stale callbacks cannot stop a successor. Source-linked projected playback callbacks 12/12 versus 6/12 exact prior, inherited and wiring 21/21 versus 20/21, four syntax. Actual native Windows/WinUI/audio and full suite NOT RUN.

Integration parent b42141c4.

## 2026-12-21 — Keep selected workspace pins within one reviewed source scope

The existing ordinary pin context batches its already authorized indexed reads under one observed enabled registry scope. Retirement before a later pin, during planning or before release excludes all selected pin text, stops later reads and gives an explicit localized unconfirmed result, not a no-content claim. Template and ordinary retrieval stay unchanged. Actual linked registry, workspace composition and local SQLite 28/28 vs exact prior 23/28, five sources parse. Native Windows, real documents, inference and full suite NOT RUN.

Integration parent 423d4477.

## 2026-12-21 — Reconfirm exact paired acceptance artifacts before writing a receipt

Reobserve only the exact previously reviewed ordinary APK/Desktop/Core file bytes at the end of the existing local guided test. If their digests changed or observation failed, create no receipt; preserve a redacted reported privacy FAIL, otherwise NOT RUN. No difference to the receipt format, no installed build claims or archive access behavior. Actual portable 18 guided, 14 assessor, 6 synthetic archive cases; exact prior writes stale qualifying receipts, first candidate loses reported FAIL. Native Windows/phone/test observations and actual exports NOT RUN.

Integration parent 66ce72ba.

## 2026-12-21 — Save the complete exact reviewed storyboard narration as a separate WAV

The new explicit local folder action only copies the exact current ordinary root scene's held canonical WAV with confirmed byte length, digest, frames, rate and channels, reserving current durable history at publish and replacing nothing. No synth, trim, resample, story/history mutation or PaRuX sync. Actual linked PCM/current scope and SQLite 31/31, extracted modal 12/12, semantic Session/source and seven syntax checks green. Wider 90/91 vs 59/60 inherited with the same prior unrelated literal. Windows picker/handles/playback and full suite NOT RUN.

Integration parent 94188075.

## 2026-12-21 — Bind Trending recommendations to the exact discovered publisher revision

Same existing discovery calls and repository detail admission; current Trending rank and comparison/projection use a canonical listing SHA only when it matches the exact reviewed immutable revision. Old and missing-SHA rows remain browseable but are not current positive evidence; no candidate authority, automatic promotion or download added. Actual linked provider/store/Core and existing advice paths 660/660 vs exact 644/660 with the same final fixtures. Source checks parse 23 linked files. Actual live HTTP, Windows, model runtime and full suite NOT RUN.

Integration parent c77b36b6.

## 2026-12-21 — Keep an exact unsent imported workflow draft for the current session

The existing Keep/Resume uses the same volatile one-slot scope, current exact Core, source review and prior changes for the editable no-predecessor v1 import. It preserves untrusted template provenance and no-starter state without retaining raw pasted JSON or authorizing Save/Run. Also disambiguate sender vs discard in that exact button callback: exact old projected semantic compile CS1503. Actual linked graph, kept store, SQLite and extracted callback 39/39; sender-normalized prior comparable 36/37. Three sources parse; Windows UI/full build and native workflows NOT RUN.

Integration parent 9bd93667.

## 2026-12-21 — Fix the stale narration helper scope for the existing sample action

Move the byte-identical EN/IT stale narration helper from the playback method's local scope to private view scope. Both existing call sites bind in an extracted production semantic compile; the exact prior sample method reports CS0103. No behavior, copy, renderer, or authority change. Full Windows App build, native playback and full suite NOT RUN.

Integration parent e01607aa.

## 2026-12-21 — Refit a reviewed canonical phone stand to a requested thickness

An explicit EN/IT ordinary current same-chat command uses the exact receipt-bound stock tilted stand and just the front lip, preserving known base/back, width, title and prior height scale. Separate validated mesh, no private/fork, mixed extra geometry or fresh generic model fallback. Actual portable geometry/routing 30/30 incl 5-to-18 disjoint and byte-identical inverse; exact prior comparable 4/8 and nine C# sources parse. Sampling does not prove continuous clearance or printability. Native WinUI/Windows, slicer/printing and physical fit NOT RUN.

Integration parent 5d6b9212.

## 2026-12-21 — Keep the exact admitted Sunshine task through a wait interruption

Keep the original already-admitted host start task after caller timeout/cancel. Until settlement, no new start or recovery can reuse that ownership; failed or cancelled tasks expose no invented process. Existing rollback or exact reviewed Stop consumes only the eventual returned owned handle, preserving refused stop and stale-recovery boundaries. Actual linked service/journal/contracts 38/38; exact old 34/38 with four new failures. No application, display, driver or native Windows run; full suite NOT RUN.

Integration parent 61dc5e74.

## 2026-12-21 — Add a passive non-target display control for Playnite startup

The existing observer gains an opt-in case for the exact reviewed different display alias only, with one addition, no removals, same PaRuX instance, bracketed topology and fifteen seconds of coherent samples. A witnessed contradiction fails and gaps or ambiguous observation remain NOT RUN. Existing positive paths and the physical device attribution boundary are unchanged. Actual linked policy/wrapper and inherited portable controls 190/190; exact old inherited 141/141 but lacks the new wiring. No application, display or driver operations, and no native Windows/Playnite run.

Integration parent c30dca07.

## 2026-12-21 — Keep Playnite Locate and display restore reachable at narrow sizes

Use the existing measured action panel for streaming start/stop and let Locate follow its width-constrained path field vertically, preserving existing identities, event handlers, tab order and settings. Actual source-linked layout/card and inert callback tests 42/42 versus 24/42 prior; four contracts and two syntax passes. No launch, streaming or system changes made; Windows/WinUI/DPI and actual Playnite/display remain NOT RUN.

Integration parent 12e95663.

## 2026-12-21 — Give exact recently updated visual models a bounded inspection opportunity

The existing Hugging Face visual refresh adds bounded same-provider lastModified observations inside current policy, retains established capability reservations and same 40 inspected repositories, and deduplicates common popular/trending/recent candidates. Only positively UTC-dated recent exact supported Standard revision/digest offers from this path can be published; scoped narrower cache cannot certify ordinary browsing. Actual source-linked refresh/parser/graph/cache 181/181 versus exact 174/181. Four C# sources parse. No network download, notebook or native inference tests; live Hugging Face/Windows/GPU NOT RUN.

Integration parent ee165ccc.

## 2026-12-21 — Add native Chat acceptance for printable STL references and revisions

The existing opt-in FlaUI isolated host now exercises the current ordinary cable-clip and phone-stand routes, then checks separately saved continuing revisions and original-byte custody. Portable geometry checks measure topology, extents, bed contact and sampled channel/bore boundaries without claiming physical clearance or printing. Actual linked geometry 19/19, one exact new source-wiring comparator versus 0/1 prior, three changed C# sources parse. Actual FlaUI/Windows, printer and fit NOT RUN.

Integration parent ae9853f4.

## 2026-12-21 — Join Windows release observations to the exact verifier receipt

The existing local Windows verifier's exit result now requires its exact bounded JSON receipt, and the separately observed selected MSI size/digest and envelope digest must agree with the receipt and matching provenance. The existing extraction boundary rechecks metadata, then exact byte identity is re-observed before any pass or manifest; no atomic extraction/loaded code claim, no signing or native execution here. Actual inert receipt boundary 21/21, provenance 53/53 vs prior 52/53 and inherited manifest and 17 Android parser checks green. Native verifier/extraction/UAC/full suite NOT RUN.

Integration parent 8ec585ef.

## 2026-12-21 — Withhold reviewed Standard measurements after observed AC loss

The existing publisher-pinned Standard General Chat run reuses its established power observation before/after each repetition and inside the positive ledger publication fence. Observed battery/unknown or changed scope withholds positive output; no uninterrupted intersample claim, new launch, retry, promotion or previous-ledger mutation. Actual linked runner and disposable durable ledger 31/31; exact prior comparable 20/21 and writes the stale positive record. Six C# sources parse. Native power/hardware, model runtime and full suite NOT RUN.

Integration parent 8c13280c.

## 2026-12-21 — Use the exact reviewed source for ordinary image Edit and Variation

The ordinary Edit/Variation action admits one ticket before a bounded held read, requires the already-previewed source length/digest plus exact current mode, revision and controls, and holds the original review through consent, retry, transport and output admission. No substitute source or successor project link; native and other paths remain outside the change. Actual synthetic PNG/read 7/7, extracted UI 12/12 vs exact prior 0/12 new requirements, actual staged transport 12/12; three C# sources parse. Same inherited five failures in 21/26 exact prior comparison; Windows renderer, selected drive and full suite NOT RUN.

Integration parent 2b4867ee.

## 2026-12-21 — Keep Performance Engine cancellation reachable in narrow layouts

The two existing Performance Engine control rows use the established measured action panel to keep the same Cancel command and other buttons reachable under constrained width, with wrapped visible labels and stable automation names and callbacks. No performance job or wider UI behavior changed. Exact portable panel/card/callback 10/10; comparable old 2/5, with all three narrow cases failing. Two C# files parse. Native WinUI, FlaUI, DPI and actual job NOT RUN.

Integration parent 21142b6d.

## 2026-12-21 — Require the exact unpackaged Core companion files for native DPI evidence

The existing scale runner refuses missing, changed or nonordinary adjacent Core DLL/deps/runtimeconfig at preflight or evidence review. It does not scan dependencies, invoke new processes, alter privileges or claim evidence of loaded code. Actual extracted portable admission and result checks 24/24; prior 12/12 inherited, with apphost-only reaching host admission. Native Windows/FlaUI/DPI and full suite NOT RUN.

Integration parent 2d275fc9.

## 2026-12-21 — Keep Create image work on the exact reviewed input and project visit

The existing image request freezes prompt, negative prompt, dimensions, seed, ordered LoRA and enhancement plus current app-local selection/visit before awaiting enhancement. Ownership is rechecked through consent/retry, exact send and existing output admission. Project identity generations fence A-to-B-to-A; an already admitted local file is retained, no successor link or stale result is published. There is no new Core runtime pin or capability. Actual portable focused 14 recipe, 14 extracted UI, 8 transport/retry and 3 link controls passed; pre-amend exact comparison reproduces the project ABA issue. Wider 77/81 with the same four inherited video assertions; thirteen C# sources parse. Native WinUI/ComfyUI/actual rendering models NOT RUN.

Integration parent 67f17432.

## 2026-12-21 — Request cancellation only for the exact in-flight MiniLM item

The existing cancellable single/batch MiniLM route allocates private per-item RunOptions and asks only that in-flight native operation to terminate, without releasing admission early or returning partial/cancelled output. Noncancellable runs and other sessions/providers retain prior behavior. Real linked prompt/inference helper paths over inert controls 24/24 versus exact prior comparable 16/17, pinned managed assembly API via reflection and three C# sources parse. Native ONNX/model, Windows and actual cancellation latency/full suite NOT RUN.

Integration parent db8af3ba.

## 2026-12-21 — Withhold unconfirmed selected NVIDIA advisory data

Runtime Advisor, Managed Models and Desktop Diagnostics share one conservative read-only selected NVIDIA check for explicit DXGI CUDA/Vulkan profiles using the existing complete current inventory. Missing, detached, ambiguous or contradictory rows withhold selected metrics and tuning without hiding other inventory. AMD/Intel and implicit legacy semantics unchanged. Actual linked replay 187/187 vs 179/187 exact baseline; four changed sources parse. Windows driver, real eGPU attach/detach, hardware and full suite NOT RUN.

Integration parent 5ae9e226.

## 2026-12-21 — Preserve the exact saved diff match when narrowing its file

The existing Narrow action repositions only the same frozen saved diff/literal search and exact scoped file, verifying the same private hunk and raw record offset at the destination before preserving open context. Different or unverifiable target retains the existing clean first-match view. No source, Git, code execution or apply. Actual source-linked parser and extracted UI callbacks 170/170 including page boundary; exact prior comparable 168/169, with the old first-match behavior reproduced and different-file behavior unchanged. Native WinUI/Windows/full suite NOT RUN.

Integration parent ad0c2441.

## 2026-12-21 — Refresh exactly watched documents when file metadata is unchanged

The existing debounced monitored refresh carries at most 64 exact eligible path hints for the unchanged selected registration and current burst. The normal scanner handles membership, custody and digest; an unmentioned sibling stays on the metadata fast path. Old hints retire on reset/re-registration, preserving only the existing exact-scoped metadata refresh where admissible. Actual linked watcher, admission and SQLite/index 129/129; exact prior comparable 118/119 with stale unchanged-metadata text. Eight C# sources parse. Native Windows watcher, actual corpus, performance/50k and full suite NOT RUN.

Integration parent de3ff83c.

## 2026-12-21 — Append only missing inputs to an existing unsent workflow draft

The existing combine editor can explicitly preview and append missing selected predecessors while keeping existing input priority and order. The default replacement behavior is unchanged; stale selection, option, graph or card cannot apply the old preview. No run, persistence, results access or outbound action was added. Source-linked actual graph 136/136 and callback 13/13; exact prior preserves 128/128 inherited controls and lacks the new mode. Three C# files parse. Native WinUI/actual workflow and full suite NOT RUN.

Integration parent 6a65f0f1.

## 2026-12-21 — Require uninterrupted idle from the first matched media interval

The exact current matched media/assistant/Gaming cycle reuses existing event-driven drain and atomic interval admission from the beginning, so short foreground work cannot escape two instantaneous observations. Unproved/explicit paths preserve the legacy bounded fallback, and retired or replaced identities still refuse using the original strict admission paths. Source-linked actual coordinator and service 130/130 versus 129/130 exact baseline with reproduced early cache/assistant calls. Native Windows/GPU/recovered VRAM/actual runtimes and games NOT RUN.

Integration parent 7a048c4c.

## 2026-12-21 — Save a separate excerpt from the current storyboard scene

The scoped current ordinary story-only action cuts one verified interval from the reviewed held MP4, verifies bounded complete output plus audio/dimensions/duration, and publishes create-only to the explicitly selected folder under the exact unchanged local conversation reservation. Original/story/history/network and sync remain untouched; retired or replaced cases refuse and discard only owned staging. Focused linked logic 29/29, actual extracted UI dispatch 9/9 vs prior 8/9, and extracted publication callback 6/6 in disposable controls. Five sources parse. Wider inherited class 44/47 with the same three prior failures; Windows file/codec/actual WinUI and renderer NOT RUN.

Integration parent 80773046.

## 2026-12-21 — Support explicit smaller vectors on modern Ollama Embed

The same authorized modern endpoint validates every native component and batch index before computing the explicitly requested normalized prefix. Omitted, null, zero and native width keep the unchanged full wire; malformed and too-large requests refuse, and an eligible empty batch still requires no embedding service. Native embedding calculation, stored RAG, legacy and OpenAI routes unchanged. Actual linked endpoint 47/47, including six pinned JavaScript client request shapes over inert routing; exact prior comparable 32/36. Native Windows, real runtime and deployed client NOT RUN.

Integration parent 57c8451c.

## 2026-12-21 — Read supported PDF and RTF text in reviewed local Office folders

The advertised offline connector reads PDF text layers and complete RTF framing through its existing scope, from one ordinary fixed local held ancestor chain and exact checked single-link leaf. Partial PDF page samples are labeled, classic documents and RAG behavior are not broadened, and pause/reselect/cancellation withhold stale results. Actual portable parser, connector, owner route, model tool and custody 52/52, one separate native-wiring source check, exact no-feature prior 18/20. Eight C# sources parse. Native Windows same-handle/external Office/user data or provider tests NOT RUN.

Integration parent 9056f419.

## 2026-12-21 — Require the canonical workload for saved benchmark comparisons

The offline reviewer recomputes expected synthetic prompt identity from the same existing bounded deterministic workload as the producer. Self-consistent receipts for a different workload now refuse; legitimate prior v17 receipts keep their prompt bytes, schema and metrics. Producer/reviewer focused 29/29; exact prior accepts the noncanonical fixture; 16 historical fingerprints unchanged; inherited cell, schedule and inert transport replays passed. No provider, hardware, real timing or Windows run was performed.

Integration parent 4bbd2284.

## 2026-12-21 — Report observed video route labels for one exact saved scene

The existing ordinary one-scene check can separately show the exact recorded submitted graph checkpoint basenames and runtime build label through the same active attested Core, after confirming the saved byte receipt. Missing, stale, malformed, contradictory or insufficient attribution leaves a byte-only receipt. No new runtime or job, private/fork attribution, or proof of loaded model bytes or inference. Actual portable 30/30 across mapped owner/store/file, parser and request callbacks; 14/15 prior comparable subset, 5 inherited source checks and 6 changed sources parse. Windows/Core GPU/ComfyUI/renderer NOT RUN.

Integration parent 7db85ed1.

## 2026-12-21 — Check 50k parser prerequisites before throttled work

The existing throttled TypeScript and MixedAst Release cohorts require their explicit ordinary local parser inputs before leasing or building, with repeat same-selection/metadata observations under the lease and before dispatch. The opt-in read-only preflight reports metadata-only NOT RUN; it never starts a parser or modifies state. Ordinary and other benchmark lanes are unchanged. Portable PowerShell/inert wrapper 24/24 and 94/94 inherited proof/source/CPU/lease checks; exact previous reaches the lease without those prerequisites. Native Windows, real parser, 50k, throughput, LSP and full suite NOT RUN.

Integration parent b838f59a.

## 2026-12-21 — Review bounded local Corporate owner account activity

The explicit Settings action reads a bounded chronological cross-account window from the same installation, registry revision and SQLite vault transaction. The response protects the existing owner/same-Core scope, shows only current account labels and fixed local desktop owner provenance, and refuses changed ownership, stale review or unsupported responses without mutating or exporting history. Actual isolated SQLite 33/33; mapped ASP.NET route 1/1 vs 0/1 prior; exact UI callback 9/9; eleven C# files parse. Reconciled stale missing-persistence wording without closing wider named-human authorization or native gates. Windows WinUI, DPAPI, actual user vault and full suite NOT RUN.

Integration parent 61bf0726.

## 2026-12-21 — Count only the WinML sequence actually admitted and appended

The shipped WinML GenAI worker reuses the same encoded prompt, verifies initial generator sequence equality and advances accounting only with an actual new single token. A no-growth terminal adds no token or duplicate visible text; appended EOS/empty-decode can still count. Unexpected no-progress or invalid sequence uses the existing typed error path. Real worker method and JSON/protocol source, inert pinned-API sequence controls 76/76 versus 65/76 baseline; two sources parse. Native WinML/ORT, GPU, actual inference and full suite NOT RUN.

Integration parent 236ffee5.

## 2026-12-21 — Separate discovered text fit from Vision recommendations

Core and Discover omit discovered text-only cards from Vision tiers while ordinary browsing and explicit text-weight review remain. Onboarding shows localized text-only estimate and omits the role handoff for that exact panel row. Existing Chat, installed/curated choices and capabilities are unchanged. Actual portable Core and Discover 562/562 versus 558/562 exact baseline; actual extracted UI callback 7/7 versus 4/7; six changed C# sources parse. Native WinUI, downloads, projector/runtime and actual inference NOT RUN.

Integration parent 25c8a126.

## 2026-12-21 — Keep a controller sample on its exact Playnite interaction surface

Existing Raw and XInput dispatch binds one sample to the exact launcher, page visit, XamlRoot and foremost control root/popup. Once that surface changes, remaining same-sample events are discarded, not retargeted. Re-prime only under the current visit, without extra polling or new native actions. Source-linked dispatch and real translator focused 62/62 versus 50/62 baseline, four files parse. WinUI, physical controller, game and Playnite NOT RUN.

Integration parent d14a251c.

## 2026-12-21 — Dismiss only one exact reviewed managed model update offer

The separate default-cancel owner dialog applies only to its reviewed available single-GGUF managed update, same attested Core, exact revision/file/SHA and internal durable generation. Independent UTC contradiction and monotonic timeout checks also run at the durable metadata compare-and-set. Unknown receipts, changed or repeated offers, other ownership and split sets refuse; no file, provider, install or routing action. Final linked 112/112; exact UTC-only intermediate fails three elapsed cases; inherited prior 47/47. Native WinUI, live HTTP owner authorization and model use NOT RUN.

Integration parent e082886c.

## 2026-12-21 — Separate before and after restart paired privacy controls

The existing owner-guided paired acceptance shows separate fresh ordinary controls after verified restarts and same-pair confirmation. If the restart was not confirmed it withholds fresh markers, records those two positive controls blocked and still allows reported private visibility failures. Eight ephemeral markers remain absent from metadata; archive inspection retains the exact original six. Portable tests 17/17 guided and 14/14 assessor against synthetic evidence; exact prior runner fails the new cases. No paired phone/Windows, live route, or actual export was exercised.

Integration parent 86fad54b.

## 2026-12-21 — Use elapsed time for existing media recovery watches

Existing reattach timeout and poll now follow TimeProvider monotonic elapsed time; the final exact status probe still decides completion before timeout settlement. No new cancellation targets or calls. Six source-linked reattach/real recovery logic cases passed over controlled HTTP; exact prior failed the new injected elapsed-clock cases. Added two repository controlled-clock cases; both changed C# files parsed, full Windows test class and real ComfyUI/video NOT RUN.

Integration parent 02005e65.

## 2026-12-21 — Require the named Corporate offline Chat check in native acceptance

Added one mandatory exact case in the existing throttled Corporate synthetic lane, not another runner. Its native fixture exercises the product route and real held-file observer, refuses Viewer and a MiniLM review receipt, distinguishes missing and incomplete from the synthetic header, and refuses a revoked session. Portable PowerShell selection and exact no-skip TRX proof 12/12; exact earlier runner refuses the sixth required case; Roslyn syntax zero errors. Native Windows case, actual model load and live Corporate acceptance NOT RUN.

Integration parent 8fc689be.

## 2026-12-21 — Verify one exact reviewed first-party PE and embedded publisher without signing

The separate opt-in VerifyOnly pinned one-PE path requires a reviewed file length and SHA-256 plus a reviewed public signing certificate DER SHA-256. It refuses missing or mixed pins, wrong or catalog signers and changing paths/bytes; ordinary verification and signing are not relaxed. Portable inert PowerShell: 24/24 focused checks, 5/5 release source contracts; exact prior script rejects the new opt-in. Native Windows trust provider, package/signing, installation and publication NOT RUN.

Integration parent 81287819.

## 2026-12-21 — Keep each Android Gallery video attempt within its foreground visit

The existing ordinary video open retains its first foreground behavior. Background cancels and releases only this player's stream; foreground alone does not reopen. Explicit Resume uses bounded in-memory offset and matching decoder duration or requires restart at zero. Exact current Gallery row, paired owner and route epoch gate app/wire follow-ups, without asserting original bytes. Actual Kotlin/OkHttp/route and inherited controls: 25/25, zero DNS/socket; extracted Compose/OkHttp type and locale checks pass. Existing stills/save/share and private chat unchanged. Physical Android, paired Windows and native player/codec: NOT RUN.

Integration parent 8eb6defa.

## 2026-12-21 — Keep Windows validation evidence in an ordinary local results root

The read-only preflight refuses redirected, network, invalid, offline or non-directory report roots before the lease/SDK/build. The existing default missing ordinary suffix remains accepted and the unique report child is rechecked at existing handoff and writes; no guarantee against external sync or atomic namespace races. Actual PowerShell lexical/tree 29/29 and extracted wrapper/source/inert operations 13/13, prior unsafe root reached the lease. Windows/NTFS, test suite, MSI/UAC/sign or release: NOT RUN.

Integration parent 2ba9d72e.

## 2026-12-21 — Paint or erase one exact inpaint mask stamp from the keyboard

The existing current mask editor offers explicit X/Y pixel coordinates, maps pixel centers to the current mask grid with its existing brush and one undoable operation, and keeps prior pointer behavior. Busy, Gaming, pointer or retired/replaced state cannot change a different mask; no source write, render/job/network/extra read. Actual extracted controls and real mask logic plus inherited contracts: 31/31 vs 8/31 exact prior, five sources parse. Native WinUI/Windows keyboard, DPI, screen reader and media: NOT RUN.

Integration parent 1744f616.

## 2026-12-21 — Use exact AMD and Intel adapter budget for current Standard model advice

The existing single runtime status observation can contribute its exact selected DXGI/driver-scoped admitted budget only for fresh Standard discovered text quant choices, including a real zero and a final expiry recheck. Capacity, storage, licenses, whole pins/floor and explicit operations are not relaxed. No new sample or Nvidia/UMA/current performance claim. Actual linked Advisor/provider/binder 205/205 vs 185/185 inherited; prior adapter without this evidence differs on 20 exact targeted cases. Three sources parse; full Core, live Hugging Face, native Windows/GPU/inference: NOT RUN.

Integration parent 4ef3a961.

## 2026-12-21 — Keep the exact MCP terminal prompt count with nullable output counters

A fully dispatched terminal scoped event requires exact previous ID/model and finish plus one positive bounded prompt, absent/null completion and total, and recognized DONE. Malformed, duplicate, foreign, premature or trailing evidence does not establish exact usage. Complete and prior absent-leaf behavior stays; no partial cache/timing/total/output fallback. Actual linked Streaming MCP and inert SSE 137/137 vs prior 134/137, two syntax checks. Live providers, actual tools, full suite and Windows: NOT RUN.

Integration parent 0bb6de60.

## 2026-12-21 — Join two reviewed short silent clips from the same saved Chat

The narrow owner flow accepts only two distinct current completed ordinary local AVC clips with self-contained exact samples and matching fixed supported canvas and 16 fps. It requires separate natural playback of each from the exact held inputs in the chosen order and default-cancel confirmation. The existing WinRT surface is used with a fixed-capacity stream, readback and no-replace publication while the exact durable same-Chat review remains current. No audio is omitted from a non-silent input, no regeneration, history rewrite, or original-generation provenance assertion. Actual linked/SQLite/MP4 controls 46/46, Linux FFmpeg synthetic 29 frame order fixture; seven sources parse. Native WinRT encoder/playback, Windows and release: NOT RUN.

Integration parent ffbd6d86.

## 2026-12-21 — Import the exact supported Cutout model from a local file

The existing Cutout setup offers a separate owner-current picker and default-cancel confirmation only for the known empty managed slot. It pins the same fixed official length/hash as Core, uses existing no-recall held source/directory/copy and exact readback with exclusive no-replace publication; any refusal deletes only its owned staging. No network, probe, Core operation, load, or unrelated managed/unmanaged change. Full portable Contracts/Intelligence/Server built; ten C# syntax. 44 new controls, exact raw 200 pass plus the same 10 inherited fixture failures versus 156 pass plus the same 10; with separately fixed reflection fixture 210/210 and prior 166/166. Native Windows picker/NTFS, model/ONNX execution and GPU: NOT RUN.

Integration parent ca2ec4fb.

## 2026-12-21 — Repair inherited media setup recovery fixture arity

Test-only: the same ten reflection invocations passed eight parameters to an already-existing nine-parameter signature, failing identically old and new. The fixture supplies the existing null optional image receipt; no production logic or coverage is removed. Exact isolated prior suite 166/166 and candidate 210/210 with the fixture change; native NOT RUN.

Integration parent 4eafb954.

## 2026-12-21 — Index unambiguous exact qualified C++ method definitions

The additive bounded textual index admits only supported conventional explicitly qualified single-line definitions with exact body opener and actual existing lexical observation; previous leaves and special members remain. Ambiguous overloads withhold the alias rather than choosing a row. Changed-file reindex and exact saved lookup were exercised with real SQLite, stable unaffected links and synthetic ordinary code. 90/90 vs 88/90 exact baseline. No migration of old unchanged indexes, compiler/LSP or executed code. Native Windows and 50k test: NOT RUN.

Integration parent 06c419be.

## 2026-12-21 — Disable automatic text assistance in Windows private editors

Existing private WinUI fields receive only supported per-control input assistance flags at exact binder admission. Private buffer and Undo retire before restoring the ordinary object's captured values; Paste, explicit reviewed no-history Copy, current routes and settings are unchanged. No OS, IME or screen-capture claim. 10/10 actual extracted callbacks vs prior 2/10, 17/17 inherited privacy source contracts and two parsed files. Native WinUI/Windows, IME/clipboard, paired devices and full tests: NOT RUN.

Integration parent ded8ba91.

## 2026-12-21 — Guide Standard Media to exact supported image-to-video offers

The existing current Standard Media catalogue can be narrowed to a start-image task and separate exact read-only bundled graph review. Absent/incomplete/stale or contradictory catalogue/hardware evidence, ambiguous and text-only choices are withheld. All and manually requested search remain distinct; no weights, new network access, runtime start, activation or model dispatch. Actual bundled graph controls and extracted App callbacks: 183/183 vs 143/143 unchanged, 40 new tests; six sources parse. Native WinUI, live publisher, actual Comfy/GPU and generation: NOT RUN.

Integration parent 5f5e7b10.

## 2026-12-21 — Guard the Android Incognito window before drawing private text

The existing exact Incognito view requires the scoped applied Activity flag and an acknowledged protected blank draw before private UI or composer actions. Replaced views cannot grant or clear a successor flag, and ordinary content replacement is awaited before clearing a flag owned here. Scope is Android capture/task preview/nonsecure display, not protection against external photography or a physical validation result. 19/19 source-linked Kotlin, Android API 35 driver and extracted Compose 1.7.2 admission compile, six sources and locale XML checked. Exact prior isolated wiring 6/7. Physical phone/screenshots/screen projection, APK/emulator, actual pairing and Windows: NOT RUN.

Integration parent ac7921a0.

## 2026-12-21 — Check exact Windows validation source before expensive work

Early read-only source admission refuses missing/dirty/mismatched exact source before the lease, evidence directories and expensive SDK/build, then rechecks through normal full-run/child/end. Default dirty diagnostic behavior remains. Actual extracted PowerShell prefix and disposable Git: 10/10; prior wrong SHA reached the lease. Linked inherited wrapper-only plus 36 smoke facts passed; the broader pre-existing test-msi lexical guard assertion fails identically before and after and was not altered. Native Windows/UAC/MSI/FlaUI/full suite/sign/release: NOT RUN.

Integration parent 8a301791.

## 2026-12-21 — Restore an exact missing direct storyboard PNG without rerendering

The numbered command verifies one current durable ordinary direct receipt, original canonical managed leaf and independent attachment identity. An explicit local bounded PNG review checks exact CRC/framing/size/SHA and default-cancel consent. A held no-replace managed write runs only under the exact SQLite publication reservation with no pending render; no history/pointer modification, source switching, model or renderer. Linked validation and actual SQLite: 43/43 including nine SQLite race/legacy controls with byte-identical history. Seven sources parse. Windows native file handles, picker/WinUI and renderer: NOT RUN.

Integration parent de9cfc63.

## 2026-12-21 — Open the exact task profile from a specialist model card

The specialist trigger binds the same visible installed complete reviewed card, current attested peer and available existing mounted task row. A narrow tab switch does not start Core or refresh models; no role write/implicit choice, HTTP, load/download or activation. The separately and positively eligible General Chat action remains. Focused actual linked and extracted controls 457/457 vs prior 426/445 with 19 intended failures; five sources parse. Native WinUI, actual Core/model/hardware and release: NOT RUN.

Integration parent c1ffdec4.

## 2026-12-21 — Commit existing narration edits only against the exact saved scene

The four existing pure PCM edit paths capture the exact saved scene and retained source receipt, use the existing create-only held output and then an exact SQLite compare-and-save with no pending render. A stale/retired edit does not write a fallback notice to history or sync anything. Existing ordinary opt-in paired sync runs only after a positively committed and still-current immutable snapshot; restore, generation and picker unchanged. 63/63 portable including 11 actual SQLite controls and seven actual sync dispatch checks with inert transport; current snapshot is rechecked before attachment preparation, after the await and immediately before the existing send; unguarded prior generic save reproduces replacement of the active history containing the newer turn, without establishing permanent deletion. Five sources parse. Native Windows file/dialog, paired sync and playback/export: NOT RUN.

Integration parent 2c20047a.

## 2026-12-21 — Review literal line differences between two returned document excerpts

The bounded local action deterministically aligns literal lines from the exact selected returned excerpts, scopes line numbers to A/B, discloses newline normalization, and limits displayed changes with remaining count. Clipped/invalid/over-limit inputs refuse; changed selection retires the result. Actual ordinary synthetic file indexing and SQLite-to-returned passages are covered, including after originals removed. 83/83 linked after separate inherited fixture alignment; actual extracted UI 11/11 vs 2/11 prior, four syntax clean. Native WinUI/Office/RAG inference/full test suite: NOT RUN.

Integration parent 17b82951.

## 2026-12-21 — Align an inherited citation display contract without changing source opening

The exact citation opening contract retains its original ownership/source route assertions, and now confirms the existing source citation is carried through the display alias. This stale single source assertion failed on both earlier/current view before alignment and passed on both after; no production behavior or access change. Native Windows: NOT RUN.

Integration parent 5696b47b.

## 2026-12-21 — Show admitted dedicated VRAM information in Managed Models

The existing read-only Runtime Manager status now carries its strict selected-adapter hardware matches into Settings. Measured whole-adapter use is distinct from capacity, and shared/unknown/conflicting signals do not imply free or dedicated bytes. Old or retired async responses cannot affect a new Models view; existing actions/role/Gaming diagnostics are unchanged. Actual linked presenter/mapper/fit 177/177, eight extracted Settings callbacks vs prior 1/8, three syntax. Native Windows/driver/GPU probes and benchmarks: NOT RUN.

Integration parent 43e4865e.

## 2026-12-21 — Explain a positively confirmed Guided Text quota refusal

The authoritative existing sample raises only the pre-dispatch shared quota refusal. The exact existing route can return a bounded nonce/revision/current Internet witness; the whole attested response and same live review must agree. Legacy/unknown/stale replies remain unconfirmed, existing physical/per-file policy, permissions and queue behavior stay, and no new scan, download, or assertion about another job. Actual extracted server decision/routes and strict client: 41/41 vs 32/41 exact old. Ten sources parse; full Core suite, live provider, native WinUI and RTX: NOT RUN.

Integration parent 1490a16e.

## 2026-12-21 — Open exact connected cards from an unsent workflow draft

The local connected-step inspector shows typed existing input/consumer entries from the exact current ordered graph and can focus the already rendered current card only on explicit request. Changes, save or retirement revoke previous choices. No model or server operation/goal sampling, dispatch, permissions or mutation. Source-linked graph/controls 136/136 plus actual extracted priority/focus callbacks 14/14 versus prior 2/14; four sources parse. WinUI/FlaUI/native/live automation: NOT RUN.

Integration parent 1bb24a3c.

## 2026-12-21 — Do not double-charge exact retained guided model partials against quota

Aggregate quota charges remaining bytes only for a matching held file and exact repository, revision, URL, destination, length and SHA-256 metadata, explicitly counted once during the same managed quota scan. Unknown/unreadable/placeholder, changed or replaced files receive zero credit. Existing physical disk, final hashes, consent, network epoch, per-member and publication rules stay. Full portable Core built; real local quota + scoped inert transfer regression 69/69 vs unchanged 52/52, including same-sized post-sample replacement and exact 16 already counted out of 64. Native Windows custody/WinUI and actual download/GPU/release: NOT RUN.

Integration parent 3ae3fa39.

## 2026-12-21 — Use an exact saved Chat WAV as storyboard scene narration

The existing ordinary audio card opens an exact preview and separate default-cancel target review. The same held input is reverified, the new private scoped file uses create-only and held-byte digest/no-replace custody, and the current source, exact vacant target and no pending write are checked through SQLite. A failed operation discards only its own held copy. No Incognito/fork, overwrite, generation or export. Actual PCM/source/SQLite/narrated regression: 45/45, including ten SQLite fixtures, and exact old/new control wiring differential. Six sources parse. Windows native file handles/dialog/playback, renderer and release: NOT RUN.

Integration parent 73152cd6.

## 2026-12-21 — Index exact qualified C++ constructors and destructors

The bounded textual observer recognizes only supported qualified owner/member definitions with an exact same-line body opener and current C++ file extension; current comment/raw-string guards apply. No inference, external parser/execution, migration, general modern C++ grammar or call edges. Actual RepoIndex and Saved Symbols with managed SQLite: 88/88 vs 84/88 exact prior, including changed files/rename and untouched manual-link IDs. Native WinUI/compiler/LSP/Windows/50k: NOT RUN.

Integration parent 407f40e9.

## 2026-12-21 — Support the owned Ollama typical sampling option

The pinned Ollama and bundled llama-server behavior share a strictly positive single-precision probability through 1, with 1 neutral. Only that representable domain is forwarded; no default or routing change, unsupported options still refuse. Actual managed endpoint, inert owned provider and pinned JavaScript serialization: 153/153 vs 131/153 prior. Added full-factory tests not run. Native Windows, real SDK socket, sampler output and inference: NOT RUN.

Integration parent 5c635dea.

## 2026-12-21 — Preserve the exact adopted storyboard still through motion-only edits

The existing same-target motion lineage retains only the original direct-source association and rechecks the exact immutable provenance and durable scoped save. Two lawful revisions preserve identical job/path/hash on reopen. SQLite and production source replay: 27/27; forged ancestry, visual change, stale or retired review and pending work refuse without altering saved history. No new job or route; native WinUI, Windows handles and renderer: NOT RUN.

Integration parent 7e588865.

## 2026-12-21 — Show matched historical first-token and completion wait in the model shortlist

The shortlist reuses exact already admitted timing values from its current pinned, host/runtime/workload/ledger comparison, with no reread or fresh launch. Optional historical means appear only if the entire received set is validated; older or incomplete/contradictory replies keep existing decode and decisions without timings. Actual Core/App portable controls 580/580, prior relevant exact source-compatible replay 569/580 with eleven targeted missing-timing failures. Uneven synthetic reps verified arithmetic means. Portable whole build and seven source syntax checks passed. Native WinUI, current performance/GPU, inference, and release: NOT RUN.

Integration parent c2b871dd.

## 2026-12-21 — Support the exact authenticated Ollama SDK heartbeat

Only exact bodyless, queryless HEAD at the root may use an existing single authorized local desktop or provider carrier. No anonymous, dual, cookie or device credential admission, other method, redirect, remote route or model state. Actual portable ASP.NET auth/mapping, persistence and rate/in-flight fixture: 17/17 vs 14/17 exact prior across three lost accepted carriers. Full factory test added but NOT RUN; real SDK, native Windows/runtime and release: NOT RUN.

Integration parent 7eacc010.

## 2026-12-21 — Export a saved whole storyboard as a narrated portrait video

The explicit narrated portrait command uses a distinct current desktop-owner route and cannot fall back to silent or landscape. It binds the same exact saved board and scoped already attached narration, with at least one positively confirmed voice. The output validation keeps the fixed 720 by 1280 single AVC video and exact expected AAC audio framed together. Linux FFmpeg decoded three ordered scene colors and 660 Hz, true vacancy, then 440 Hz, with no crop or rewritten originals. Complete Core owner/decoder 33/33 and App routing/narration 23/23, whole portable build 0 errors/12 existing warnings; eight sources parse. Native WinUI, Windows encoder, recording, models/GPU and release: NOT RUN.

Integration parent 9d799a2a.

## 2026-12-21 — Preserve exact prompt-only usage from selected external Chat

Only the existing fully framed, same exact compatible terminal reply can publish a positive provider-measured prompt count and independently valid cache subset, with absent/null aggregate and completion or details, without estimating missing metrics or cost. Strict full Responses and prior text/routing retain their behavior. Actual selected reply and scoped owned loopback SSE: 235/235; same seven exact old controls 5/7, both new positives absent. Existing buffered regressions 49/49 and four syntax-clean. Real provider/credentials/inference/native Windows: NOT RUN.

Integration parent 91cdf3c9.

## 2026-12-21 — Review newly discovered recommended files without a generic search fallback

Model Hub derives a strict immutable reviewed roster from the already displayed discovery recommendation, validating license, revision, full normalized paths, canonical GGUF structure and every exact size and hash. Generic search/details fallback was removed only for this explicit guided path; same peer, source, terms, independent plan, drift refusal and owner consent still apply. Raw focused replay 123 PASS plus two inherited stale checks vs prior 94 PASS/9 FAIL; the seven targeted actual callback failures are fixed, 22 new policy/planner and all eight new callback controls pass; the separate updated inherited contracts are 15/15 exact old and new. Three sources parse. Live HF, downloads, native WinUI/runtime and RTX: NOT RUN.

Integration parent dc0015ac.

## 2026-12-21 — Align stale Model Hub search contracts with existing ownership checks

Test-only change. The two stale assertions fail on both exact previously published and proposed production sources; the independently adapted suite is 15/15 against each, asserting actual current nullable-online/same-query, selected Media generation/lifetime and unchanged selector/consent guards. No product behavior changed; native test: NOT RUN.

Integration parent bad4ab8d.

## 2026-12-21 — Reuse one exact saved storyboard still in another scene

The exact numbered command only opens a default-cancel image review. Confirmation persists one attachment-free source association with the same original pin/board/lifecycle and direct completed source plus unused target revision, no chain or generic pin fallback. SQLite refuses stale/replaced/different pins, competing work and newer target; later explicit Animate alone can revalidate exact PNG and initiate the existing path. Portable actual-source replay: 145/145, including eight actual SQLite controls. Native WinUI, Windows file handles, image/video inference and rendering: NOT RUN.

Integration parent f3b6b096.

## 2026-12-21 — Keep Python fallback saved declarations out of docstrings and literals

The local fallback reuses the already bounded lexical observer, folds only admitted declarations using code-only parentheses and retains the actual saved physical line. Real source-linked RepoIndex/Saved Symbols and managed SQLite fixtures: 83/83 vs 78/83 on the exact previous implementation, including changed-file incremental update, .pyi, exact lookup and preservation of unaffected saved identities/links. No Git/Python worker, live source execution or destructive unchanged legacy rebuild. Native WinUI/LSP/Windows/50k benchmark: NOT RUN.

Integration parent d54895d9.

## 2026-12-21 — Rank exact publisher quant sets with the final conservative fit

Guided advice applies the same final runtime/RAM/shared-memory classifier to admitted whole quant sets rather than trusting a less conservative preliminary ladder. Synthetic dedicated 16 GiB profile, real exact two-part identity, incomplete/below-floor/zero-RAM/storage controls and presenter/AutoSetup were exercised. 159/159 focused vs 154/159 exact prior; all 151 inherited pass. No model download, activation, policy/AUTO, actual VRAM or RTX speed claim. Native Windows and live publisher: NOT RUN.

Integration parent cfb8f2e6.

## 2026-12-21 — Export a saved whole storyboard as a silent portrait video

The explicit portrait command uses the same exact saved board, clip order, ordinary current Chat and desktop-owner Core, with distinct fixed route and no landscape fallback. Existing landscape and narrated paths are unchanged. Actual Linux FFmpeg synthetic output decoded the ordered blue portrait scene full height then centered landscape scene padded on the vertical canvas, 720 by 1280 with no audio and untouched original bytes. Focused exact built Core replay 19/19; old implementation 14/19 with genuine decoded landscape and expected portrait failures. Full portable Core built with 12 existing warnings and zero errors; ten sources parse. Native WinUI/Windows encoder, GPU, resident video and release: NOT RUN.

Integration parent 29a23031.

## 2026-12-21 — Filter the exact reviewed Corporate owner history by action

The existing owner dialog freezes the exact selected response, retains order, and distinguishes an empty reviewed window from a category with no matches. Reset shows the same captured rows; a retired or replaced view removes only that dialog data. No extra reads/export/grants. Actual extracted dialog/contract controls: 10/10 vs 0/10 prior; whole sources parse. Native WinUI/Windows: NOT RUN.

Integration parent 16614c2f.

## 2026-12-21 — Verify an exact installed Chat model from Discover

The exact current Standard Discover card reuses the bounded attested Core file check from Advanced, with same reviewed file/inventory/peer and serialized evidence operations. Split, user-managed or unconfirmed items are not offered. 432/432 focused checks including real linked file verification and 10 extracted controls, vs inherited 408/408; four sources parse. No download, model start, selection, benchmark, promotion or native byte-at-child-open claim. WinUI, real HF and hardware: NOT RUN.

Integration parent e96d31c9.

## 2026-12-21 — Show existing Corporate Operator controls after confirmed sign-in

The optional two-second own-role read uses only the exact existing live capability, same attested peer and current visible visit. Only confirmed Operator reveals already authorized offline/history controls; explicit Role check supersedes pending presentation, and an unavailable role retains the confirmed login. Existing keyboard focus, Viewer authority and permissions remain. Actual source-linked role/visit callbacks with inert peer: 15/15 vs 1/15. Whole sources syntax pass. Actual Windows named-account sign-in, WinUI and DPAPI: NOT RUN.

Integration parent 09670880.

## 2026-12-21 — Confirm the exact stored proof after a successful manual model recommendation

The actual confirmation requires both the normal matching response and an exact read of the same captured challenger/reference/dispatch witness used for explicit ambiguous-outcome review. A failed, stale, unavailable or changed proof stays unconfirmed. There is no replay, activation claim, download, routing or new authority. Managed source-linked and existing persisted observer tests: 104/104; prior inherited 98/98 and six adapted exact-old false-commit controls reproduced. Three sources parse; native WinUI, Windows socket, model and GPU: NOT RUN.

Integration parent 4747a8cd.

## 2026-12-21 — Keep Chat video export on the held reviewed MP4

Preview uses the seekable held source. Explicit ordinary clip/frame export uses the documented on-demand Windows StorageFile with a bounded single-use transfer from the same held handle and checks complete input/current visit before copying, with no path fallback. Managed fixtures and wired regressions: 359/359; prior view with the new checks: 353 pass and six expected targeted failures. Five sources parse. Real WinUI, streamed StorageFile in MediaClip, Windows codecs, native seek/cancellation and export remain NOT RUN.

Integration parent ada0f93a.

## 2026-12-21 — Compare saved measurements for installed Chat models outside Trending

The existing Simple Start exposes a distinct bounded non-Trending installed picker. Fresh exact publisher identities, installed pins and same attested Core are required throughout. The ordinary measured comparison returns its existing reviewed outcome or NoWinner; Trending continues independently. No default selection, unsolicited Core start, benchmark, download, activation, recommendation or AUTO change. Focused source-linked checks: 661/661 versus exact inherited 637/637; unchanged Core measured shortlist fixtures 76/76. Native WinUI, live publisher, actual GPU timings and release: NOT RUN.

Integration parent 42cc1bc7.

## 2026-12-21 — Open the exact containing saved hunk from a Coding search result

The bounded in-memory snapshot joins the selected owned match to its original hunk and page and preserves the current before/after display choice. Unscoped multi-file, stale/foreign or retired results cannot dispatch; no live source read, Apply, Git or source scope change. Actual focused managed and extracted review callbacks 167/167, same matrix 160/167 on the earlier code. Five sources parse. Native WinUI, accessibility and Windows acceptance: NOT RUN.

Integration parent 01e69168.

## 2026-12-21 — Move an independent selected GLB part in a separately reviewed copy

The explicit selected-part preview uses only XYZ offsets for a unique static scene-root leaf with one primitive. It re-decodes candidate bytes and proves the selected referenced vertices moved within 0.05 mm while unaffected vertices and geometry data remain unchanged. Ambiguous/shared/parented, non-supported animated or extended and rounded-away requests refuse; separate-copy review remains required. Managed geometry and saved-view contracts: 173/173. Exact former source with the new save-scope wiring test: 164 pass and the expected targeted failure. Two whole sources parse; native WinUI, actual save and slicer: NOT RUN.

Integration parent e035950e.

## 2026-12-21 — Keep Document Search controls readable at narrow widths

The existing measured adaptive action panel reflows the same localized controls vertically when they do not fit. Automation names, mode tags, keyboard dispatch, selected folder and query scope remain unchanged. Actual managed layout and extracted constructor/request replay: 8/8 versus 5/8 on the exact former view; one separately reproduced stale profile contract now verifies the same existing typed pending-ownership guards. Whole changed sources parse. Native WinUI, keyboard, FlaUI and DPI 100/125/150 percent: NOT RUN.

Integration parent 50b2c17f.

## 2026-12-21 — Keep proven incompatible installed split sets out of Standard setup advice

The same existing managed inventory can preserve a private recorded complete split roster for advisory only, with every immutable repo/path/pin/length and publisher lane/pipeline checked under the whole fresh observation. No new payload, disk or network call, positive model readiness, routing, activation or manual-choice change. Actual Core portable replay: 224/224, with 221/224 on the exact earlier Core; three targeted failures reproduce the old misleading Standard advice. Native Windows, real HF, runtime/inference and RTX: NOT RUN.

Integration parent 97b42f5b.

## 2026-12-21 — Stage an exact saved Chat image into an existing Create Video draft

The ordinary saved-image viewer offers an explicit verified preview and separate confirm for the existing idle, hidden and empty Create Video start slot. No Incognito handoff, workspace startup, navigation, export, previous draft overwrite or generation; explicit Generate preserves exact original SQLite receipt and held-byte digest custody. 85/85 actual managed, SQLite and extracted admission checks; six changed whole sources pass Roslyn syntax. Native WinUI, held file/WIC behavior, media/runtime/RTX and release remain NOT RUN.

Integration parent 5569c52b.

## 2026-12-21 — Repair the inherited Create dimension callback contract

The test now covers the already existing exact callbacks, including their draft revision advance. Both old assertions failed on unmodified source at 6484ce7 and both pass with the corrected assertions. No production code change; native tests: NOT RUN.

Integration parent 4b511a07.

## 2026-12-21 — Require the exact reviewed MSI pair in opted-in lifecycle acceptance

The new explicit PinLifecycleInputs switch compares held observations with independent reviewed pins before upgrade metadata or lifecycle state, then carries the exact expected bytes into the existing install, downgrade, repair, uninstall and final input rechecks. Existing inspect-only behavior, guarded native entrypoints and evidence schema are unchanged. Focused source/CLI/PSI: 35 checks; inherited evidence, repair and 18 pair checks passed; payload: 66/66. No production installer, WinUI, elevated/native lifecycle, signing or publishing was run.

Integration parent 7aa2511d.

## 2026-12-21 — Prepare the draft Windows candidate plan from producer receipts

The local read-only planner requires an explicit reviewed commit and exactly selected MSI and Corporate ZIP. It checks adjacent receipt identity, type, basename, source and current size, then emits only the existing draft plan schema. No payload read or hash, signing, install, new artifact, default report write or release qualification. Real CLI collector fixtures: 77/77; inherited inventory: 29/29. Existing receipt writer and inventory exercised on inert explicit fixtures; same-size payload changes still fail at canonical validation, and an absent Android artifact still blocks the full inventory. Native Windows builds, MSI lifecycle, Corporate launch, signing and publication: NOT RUN.

Integration parent 3af7cab3.

## 2026-12-21 — Discover exact GGUF sets in larger mixed-format publisher repositories

The existing Hugging Face metadata route now distinguishes the bounded full inventory from the runnable GGUF budget. A rejected or ambiguous repo does not publish a partial set; independently pinned browsing results do not turn contradictory detail into clean current Trending evidence. Existing historical cache, route, license, download consent and AUTO remain unchanged. Actual provider and persisted catalogue replay passed 84/84; the identical matrix on the exact earlier provider passed 78/84 with six targeted failures. Native Windows, live Hugging Face, actual download/model inference and RTX measurement: NOT RUN.

Integration parent 7e7dfdd3.

## 2026-12-21 — Keep Playnite process details within their captured observation

The existing process table and later detailed process query share no handle. Details newer than the existing capture start are unknown until a fresh coherent snapshot, and a wall-clock regression across capture refuses that observation; monotonic debounces and exact tracked owners remain. No extra process queries or controls are introduced. Actual managed watcher and tracker replay: 144/144; the same fixtures on the exact prior implementation passed 135/144. Native Toolhelp, Playnite, controllers, Gaming restoration and Windows: NOT RUN.

Integration parent 6484ce7e.

## 2026-12-21 — Recheck the exact staged Wan speech package without rendering

The explicit --verify-speech-package mode requires the preserved full-preparation receipt, exact canonical graph, image and PCM and all four existing pinned file lengths and digests. Native opens refuse redirected or deferred files; the cooperative bounded check writes nothing and its report explicitly excludes renderer/native execution. Focused source-linked checks: 84/84, including four simultaneously held fixture streams, same-size role swaps and malformed/legacy receipt refusals. The actual CLI built; Linux correctly returns BLOCKED/2 before reading inputs. Windows handle behavior, actual package, GPU, ComfyUI and produced video: NOT RUN.

Integration parent 73f87012.

## 2026-12-21 — Stop the exact hands-free voice visit when Gaming starts

An observed Gaming entry latches and cancels only the captured controller before delayed UI dispatch; late adapter completions cannot authorize another stage or affect a successor. Focused managed and inert wiring replay: 56/56; the old event fails the interrupted-engine excursion fixture. Native WinUI, microphone, audio, Windows runtime and actual game: NOT RUN.

Integration parent 4fcc23a8.

## 2026-12-21 — Check the exact stored recommendation without replaying submission

The explicit check binds the same displayed review and attested Core, requires the existing exact committed generation, both publisher identities and complete comparison proof, and reports only the point-in-time stored state. No retry or authority change. Focused managed replay: 138/138, including 103/103 on the exact baseline; three entire changed App files parse. Native WinUI, Windows socket ownership, actual promotion, model load, inference and GPU: NOT RUN.

Integration parent 087962b5.

## 2026-12-21 — Restore a positively missing exact saved storyboard clip without rendering

The explicit ordinary scene command binds the original completed same-chat receipt and confirmed missing managed local copy to the same already-attested Core retained-output route. The returned size and digest must equal the recorded clip before opening a destination, and the same new held stage verifies, publishes without replacement or discards only itself. An exact durable row update changes only the original attachment pointer, never the missing path or source history. Replayed 196 linked checks with actual Linux FFmpeg synthetic MP4, retained response framing and disposable SQLite. Native Windows handle operations, WinUI, live Core transport, inference and playback: NOT RUN.

Integration parent b0fe7d07.

## 2026-12-21 — Keep queued Playnite Launcher focus in the exact current input surface

Queued focus from initial opening, ordinary navigation or lost-focus rescue now stays bound to the exact foreground launcher, page and root, and respects a valid new selection on the destination. Stale, hidden, disabled, replaced or nested foreground conditions do not retarget focus. Existing legitimate default and Back anchors remain, and no activation or tile invocation is added. Replayed 25 linked focus and source cases and 16 exact extracted inert callback checks (eight before). Native WinUI, foreground/input effects, physical controller and Playnite: NOT RUN.

Integration parent 98fa6990.

## 2026-12-21 — Keep the current chosen-TV boot evidence across an early connection event

An actual first connection event that supersedes the initial probe before a topology baseline can retain only that same fresh, exact watcher and committed-selection boot-absence observation. A missing, expired, changed, removal-only, ambiguous or conflicting observation cannot authorize a launch. The existing two topology checks and final owner admission remain. Replayed 114 linked binding and gate checks and eight extracted shell cases with inert dispatch (seven before). Windows Native WinUI, HDMI/TV, Playnite and games: NOT RUN.

Integration parent 5eadf217.

## 2026-12-21 — Prepare exact Windows shortlist expectations from an existing review

An existing current positive whole-pair review can expose only a bounded selectable local JSON input for the native checker. It contains the exact expected public model and publisher identity and an expiration, not credentials, host, free-form paths, ranking, outcome or authority. The explicit local-file option rejects mixed manual inputs and requires the unchanged fresh native checks. Replayed 75 linked App and 305 actual PowerShell fixture checks; non-Windows correctly remains NOT RUN. Native Windows, real socket, model, GPU and actual admission: NOT RUN.

Integration parent 741757a5.

## 2026-12-21 — Create a separate character storyboard from the exact saved text draft

The ordinary Chat handoff shows the exact ordered titles, still prompts and motion in a local Cancel-default review. Explicit consent creates a separate guarded character board using the already-reviewed same-chat pin, with a durable scoped witness for later storyboard commands. The original saved text plan is preserved and has explicit whole-plan and per-scene read commands; unrelated routing is unchanged. Stale or ambiguous draft, reference, visit, previous board or activity refuses. Replayed 126 source-linked production policy and disposable real SQLite fixtures. Windows WinUI, rendered media, live files and inference: NOT RUN.

Integration parent ae1405d3.

## 2026-12-21 — Keep the Gaming marker until the existing process closure is confirmed

The currently owned Gaming hard-off marker remains through the existing targeted StopAll attempt and is only released after confirmed stop and matching point-in-time marker evidence. A new in-process entry can retire a late leave; an unavailable marker does not pretend success. It does not establish a held native cross-process guarantee or change stop targets. Replayed eleven linked lifecycle fixtures and two extracted actual GameStart and GameStop switch cases with inert process operations. Native Windows, real process control, Playnite and hardware: NOT RUN.

Integration parent f6338283.

## 2026-12-21 — Separate landed-file verification from resuming a download

The existing Downloads action now sends explicit verify-only intent on the same attested Core for the exact paused fully-landed whole-set job and monotonic verification attempt. The current lock and plan admission must confirm that intent before dispatch; old Core or an unconfirmed reply cannot resume generic download. Local queued, checking, paused and observed verification statuses are separate from transfer bytes or speed. Replayed 75 actual linked Core and App cases (40 exact inherited) with disposable bytes and inert UI/transport. Native Windows, real socket, publisher/download and full-size file timing: NOT RUN.

Integration parent b92349de.

## 2026-12-21 — Keep automatic Gaming recovery on the reviewed always-on state

The existing automatic always-on recovery now waits until the exact job registry and runtime epoch reopen, then rechecks the remembered model and current ON mode through the queued process gate. Auto, Off, later Gaming transitions and model replacement cannot inherit that review. The explicit restore is never queued a second time. Replayed 19 actual managed policy and process gate cases and 11 legacy scenarios. Native Windows, games, launch, unloading and measurements: NOT RUN.

Integration parent 390363d4.

## 2026-12-21 — Restore the intended first-stop refusal in the inherited Gaming fixture

The inherited prior-stop-removed-marker case now actually reports the first required refusal after marker deletion and retains the existing no-repeat provider and confirmed retry assertions. The exact prior and current production replay both pass the same eleven tests after this fixture-only correction. Native no new results.

Integration parent 14c21960.

## 2026-12-21 — Keep the existing Diffusers resident benchmark explicitly image-only

The private embedded Diffusers image worker and host now require a matching text-to-image PNG protocol at ready, request and terminal boundaries. Ambiguous, mismatched, legacy or cross-workload frames do not certify its result. The existing benchmark lease, verified model scope and routing are unchanged. Replayed 58 actual managed cases and consumed typed readiness and terminal output from the actual embedded Python under inert library fixtures with a tiny synthetic PNG. An image dialect does not qualify a video worker. Native Windows, CUDA, renderer and resident video: NOT RUN.

Integration parent 16a0ef90.

## 2026-12-21 — Export a narrated montage in an explicit scene order

A localized ordinary Chat command selects the current exact scene clips and previously saved voice tracks in a requested unique order. Verified vacant slots can remain silent, while stale, orphaned, ambiguous or corrupt claimed voice evidence refuses. The existing guarded assembly and history commit leave the storyboard, clips and tracks unchanged. Replayed 194 actual source-linked cases including real Linux FFmpeg decoded color and separately detected 704 Hz, silence and 432 Hz placement, and disposable SQLite exact save and refusal. Native Windows, WinUI, live Core transport, voice/video generation and GPU: NOT RUN.

Integration parent d251bc9b.

## 2026-12-21 — Keep the existing read-only clip range source assertion exact

The read-only range-report source assertion now delimits its own method, so the adjacent explicit silent export does not count as an action of the report. The genuine no-assembly and no-Core-receipt assertions remain. The isolated check failed previously and passes against identical production code with the corrected extraction. Native Windows reporting: NOT RUN.

Integration parent 577d3a91.

## 2026-12-21 — Keep queued pad events on the exact forwarding visit

Each current virtual-pad forwarding visit has its own existing WinRT subscription callbacks with immutable ownership. A queued add or remove from an earlier visit is refused inside the service’s operation gate and cannot redraw a newer UI visit. Current unplug, explicit rearm, neutralization and failed stop handling remain. Replayed 58 actual source-linked service cases and six extracted App host scenarios with inert WinRT/input. Native Windows, real controller, HidHide, ViGEm and Playnite: NOT RUN.

Integration parent 068453f5.

## 2026-12-21 — Prepare exact Standard Media companion requirements without downloading

The existing current Standard Media workflow dialog now labels each connected packaged loader target, distinguishing canonical reviewed publisher revision and digest and known recorded bytes from unapproved or manual companion requirements. It reports a declared model-file total only when the exact complete set has known sizes, no host paths, local inventory, download or activation. The unchanged legacy review still works without preparation evidence. Replayed 143 actual linked graph, catalogue and inert modal checks, including all 117 inherited cases. Native Windows, installed assets, provider downloads or rendering and GPU: NOT RUN.

Integration parent bf8bbcf1.

## 2026-12-21 — Retire the exact passive 4B wait when Gaming interrupts it

The existing passive 4B initial and retry waits now stop when their captured Gaming epoch retires. Unrelated or later cycles cannot inherit the cancelled continuation, and native cache or assistant actions already in progress keep their prior independent custody. An earlier confirmed cache acknowledgement stays distinct from assistant unloading. Replayed 128 linked service, coordinator and passive release cases with managed synthetic timers (124 before, four new reds). Native Windows, real process exit and VRAM recovery: NOT RUN.

Integration parent 5f5a7abd.

## 2026-12-21 — Compare an exact numbered reference with a saved scene still

A localized ordinary Chat command selects one exact numbered existing reference and one exact saved scene still for side-by-side review. The same ordinary durable chat row and selected file evidence must be verified before and after bounded reads, and stale, changed, private or replaced evidence refuses. It does not re-pin, edit, render or infer a causal link. Replayed 194 actual linked and synthetic PNG and SQLite fixtures; exact differential 178 after versus 175 plus three targeted refusals before. Native Windows, WinUI/WIC and inference: NOT RUN.

Integration parent c1029cbf.

## 2026-12-21 — Verify installed model shards against their existing pin without Internet

The explicit local Update Manager check uses the exact current bound owner connection and held local split-set roster. All ordinary shards must match the recorded reviewed immutable pin and retain that identity through the check. It shares the existing serialized review gate, is cancellable and yields to observed Gaming, generation and transfer activity. No provider, repair, write, model start or AUTO is granted. Replayed 80 actual-source cases with disposable tiny fixture bytes and inert view transport, including all 41 exact inherited cases. Native Windows, production held-file paths, live weights, full-size responsiveness and GPU: NOT RUN.

Integration parent 0a7cbe31.

## 2026-12-21 — Bind the 4B busy VRAM window to the retained assistant

The existing passive native observer now joins each qualifying busy whole-adapter sample to the same already-held assistant PID and start instant at both existing endpoint reads. A later or replaced assistant cannot establish the earlier busy observation. No probes, stop logic, scheduling or runtime authority were added. Replayed 158 actual extracted PowerShell loop checks (149 prior, nine new red previously). Native Windows, real GPU readings and assistant retirement: NOT RUN.

Integration parent 794ec0d7.

## 2026-12-21 — Export a silent montage in an explicit scene order

A localized ordinary Chat command selects two to twelve distinct ordinals in the user’s specified order from the exact current ordinary storyboard. The existing attested assembly and guarded history write bind the selected clip receipts, bytes and current board; no fallback, board mutation or narration change. Replayed 152 source-linked checks from the exact patched checkout, including real disposable SQLite and Linux FFmpeg synthetic 4, 2, 6 decoded color order across 72 frames. Native Windows, WinUI, live Core transport, renderer and GPU: NOT RUN.

Integration parent f8573107.

## 2026-12-21 — Validate the exact offline Corporate marker and launcher templates

Fresh strict held archives require the current canonical marker and three existing launcher templates, allowing exact whole-script LF or CRLF representations. The producer emits deterministic ASCII CRLF without changing the existing default, CPU and explicitly separate download behavior. The verifier never executes commands, and historical identity-only paths remain unchanged. Replayed 106 actual held archive and CLI cases and 12 source-linked producer and shell guard checks. Native Windows, launcher execution, clean first boot and signing: NOT RUN.

Integration parent e7460eaa.

## 2026-12-21 — Review exact bundled Media requirements before download

An exact current Standard publisher listing can preview the verified embedded task graph requirements and declared companion roles from its existing bounded snapshot. The bundled graph must actually connect the admitted inputs and loaders to its output, with no cycle or unsupported variant. Read-only card review joins the immutable candidate and inclusive 24-hour snapshot age without starting Core, transfer, installs or reading local weights. Declared sizes are not download totals or proof of readiness. Replayed 117 source-linked embedded graph and inert view cases, including all 70 exact inherited cases. Native Windows, live publisher, weights, renderer and GPU: NOT RUN.

Integration parent e1faec4f.

## 2026-12-21 — Check the app-local runtime roster before Corporate clean-machine acceptance

The strict fresh archive check now validates the same seven app-local CRT files that the existing producer stages beside Desktop, Core, bundled CPU and canonical Vulkan runtimes. Required canonical members must have nonempty matched content and the same per-name digest. Identity-only historical checks remain unchanged. Replayed 93 actual PowerShell and inert ZIP cases and 25 producer guards with no real runtime load. Native clean Windows first boot, dependency ABI, signatures and release: NOT RUN.

Integration parent 1f9d04e2.

## 2026-12-21 — Animate one exact numbered reference without repinning the character

A localized ordinary Chat command can use one explicitly numbered image in the exact existing same-chat pin set for one video attempt. A bounded current receipt ties its chosen ordinal, pin set witness, source, prompt and exact request and reply to the existing scoped guarded history transition; ordinary active-reference behavior remains unchanged. Retry and result cannot silently change the original reference or adopt a competing job. Replayed 82 actual linked policy, selected-handoff callbacks, synthetic PNG and SQLite start, acceptance, result and retry cases. Native Windows, real restart, production renderer, WinUI and GPU: NOT RUN.

Integration parent 74b78b04.

## 2026-12-21 — Keep the existing pinned video source witness current

The stale source-only pinned-video assertion now identifies its real retained transport and exact Core guard, preserving the cancellation and verified immediately-before-first-POST requirements without a production change. The isolated assertion failed on the old literal and passed with the correction against identical production source. Windows dispatch and live rendering: NOT RUN.

Integration parent 080933d9.

## 2026-12-21 — Require the captured native dedicated memory sample rows

The Windows AMD/Intel acceptance report now needs the exact passed no-skip result and both existing emitted sample rows from one bounded TRX read that also supplies the report digest. It rejects missing or ambiguous rows and inconsistent times, capacities or use, retaining valid zero. No probe, test producer or runtime telemetry was changed. Replayed 55 actual PowerShell reader cases and the existing throttled runner proof fixtures. Native Windows DXGI/PDH, AMD, Intel, eGPU and memory measurements: NOT RUN.

Integration parent b7c287d9.

## 2026-12-21 — Inspect the exact previous and candidate MSI pair before installation tests

The existing Windows MSI harness now offers a separate pinned read-only pair inspection. It rejects mixed installer or repair options, requires exact independent file lengths and digests on two distinct materialized local files, and holds both inputs while checking known metadata. Windows may reuse the existing read-only Property-table reader; portable pins-only does not infer a Windows upgrade decision. Replayed 18 new portable CLI and inert property checks plus existing install and repair evidence guards. Native Property-table read, installation, repair, UAC, signing and deployment: NOT RUN.

Integration parent b8906efe.

## 2026-12-21 — Explain why an exact measured Model Hub comparison remains NoWinner

Existing confirmed launch provenance can explain an exact NoWinner using only bounded labels for settings, hardware profile, runtime, dependency bytes or unavailable verification. This response exposes no identifiers, metrics, scopes or approval. Both reviewed files, current launch, host reobservation, current visit, policy and evidence ledger must survive the existing bounds. Replayed 624 actual Core and linked view-policy cases, including all 594 exact inherited outcomes, plus 30 added diagnostic and stale-view cases. Native Windows, CUDA/Vulkan, actual inference and matched performance: NOT RUN.

Integration parent a04cfb2e.

## 2026-12-21 — Keep machine-local identity and account state out of Corporate distributions

The Corporate staged producer and exact held archive verification now share the same bounded canonical name policy for known machine-local state, named account vaults, anchors, locks, sidecars and observed staging forms. Reserved member bytes are not opened for member verification; ordinary neighboring assets remain supported. An otherwise correctly bound synthetic archive with a reserved fixture was accepted before and is refused now. Replayed 80 real PowerShell package assertions and five producer/process guard checks. No real account data, signed package, native Windows install or release: NOT RUN.

Integration parent 4062543c.

## 2026-12-21 — Choose an exact optional seed for ordinary Create Video

The advanced optional first-clip seed preserves positive Int64 precision, reserves room for the existing 128-clip range and is bound by the existing draft and consent checks. Blank keeps automatic seeding. An unchanged owned successful result displays only the exact returned positive first seed, not a local fallback. Replayed 59 cases with actual Core seed allocation and extracted authoring and receipt callbacks. Native WinUI, Core transport, resident Diffusers video, ComfyUI, GPU and deterministic render validation: NOT RUN.

Integration parent f9e5ce61.

## 2026-12-21 — Update the existing Create dispatch source witness

The source-only Create draft assertion now recognizes its existing retained transport boundary. It still requires a successful ownership check immediately before the first POST and no intervening await. The isolated assertion failed against the older literal and passed with the correction against identical production code. No dispatch or runtime behavior changed. Native Windows and real Create remain NOT RUN.

Integration parent 7992cc6a.

## 2026-12-21 — Inspect the exact Corporate offline package without running it

The existing Corporate measurement harness now has an explicit archive-only mode. It requires a plain local ZIP, independently reviewed expected digest and full commit and reuses the held-archive member and strict offline startup validation. Mixed runtime and report options are refused before opening the artifact. Output is redacted stdout only; no extraction, application launch, install, signature or native package acceptance. Replayed 59 actual command and package-binding checks and 99 wrapper planner and receipt checks with inert fixture archives. Real Windows candidate, signing and native lifecycle: NOT RUN.

Integration parent 76f62b3f.

## 2026-12-21 — Review two independent saved model preparation observations

The explicit Advanced Text chooser binds two distinct eligible installed Standard files to the existing prepared-evidence read on the same attested Core. No passive byte reads, candidate load, download, evaluation, recommendation or adoption are added. The cancellable joined view preserves separate time-bound historical observations and cannot infer a winner; the approved combined input is bounded to 16 GiB and 32 seconds. Replayed 77 actual-source checks with two durable synthetic records and inert view transport, including 48 exact inherited regressions. Native Windows, real model weights, Core transport, large-file responsiveness and GPU: NOT RUN.

Integration parent 891b68a8.

## 2026-12-21 — Retry an exact Create video result only before the destination is touched

The existing same-visit Check and Save path for a completed original inline video can retry an attested transient read only before destination admission. An exclusive attempt is permanently spent at the first possible path, quota or stage access, including a failed open; the unchanged held-file and publication checks still apply. Changed peer, retirement or ordinary save cannot re-enable it. Replayed 65 actual-source callbacks and saver checks using inert transport and disposable Linux fixture files (59 of 63 on the prior compatible replay). Native Windows handles, WinUI, live Core and GPU: NOT RUN.

Integration parent 634c1360.

## 2026-12-21 — Read current Corporate setup after an unconfirmed submission

The same live owner card now offers a read-only observation after a previous explicitly confirmed first-run setup request has an unconfirmed result. It uses the existing bounded no-store owner read on that same attested Core. Verified current setup is distinct from a receipt that the lost request created it. No retry, automatic poll, Core start or alternate authority is added. Replayed eleven actual extracted workflow callback scenarios (three before) and ten linked route/parser/lifecycle checks. Windows, WinUI, native protected storage and deployed accounts: NOT RUN.

Integration parent 32d500c9.

## 2026-12-21 — Validate the sample mapping of owned silent video assemblies

In the existing exact planned-count silent AVC lane, one local data reference and one supported sample-to-chunk and offset mapping account for every planned sample inside disjoint media payload ranges. Headers, gaps and overlapping bytes do not count. Other media paths are unchanged. Replayed 85 actual-source cases (64 on the exact prior source), including actual Linux FFmpeg assembly of two synthetic sequences into 72 frames and recovery of the unchanged MP4 artifact. Native Windows, WinRT decode/playback, ComfyUI, GPU and performance: NOT RUN.

Integration parent 2a107f52.

## 2026-12-21 — Expand the reviewed native Corporate account lifecycle scenario

The portable and opt-in native lifecycle scenarios now share coverage for Operator-to-Viewer downgrade, revoked Operator-only access, disable across a fresh Core mapping, stable identity after rename, explicit re-enable and unchanged sibling authority. The isolated fixture checks ten exact confidential-safe audit records. A portable actual ASP.NET and SQLite suite focused on these paths passed 14 cases; its native acceptance runner contract passed ten fixtures. No production authorization changed. Native DPAPI, Windows ACL, WinUI and deployed-account acceptance: NOT RUN.

Integration parent f85c7ebe.

## 2026-12-21 — Ignored current publisher evidence cannot resurrect a stale recommendation

Current canonical ignored Hugging Face rows now participate only as negative exact-revision or flat-destination evidence. Ignored rows cannot enter the active recommended roster, an older or untrustworthy ignored row does not block distinct fresh choices, and installed-model handling stays unchanged. Replayed 220 of 220 real Core and linked desktop policy tests using disposable catalogue metadata (215 on the exact prior advisor). Native Windows, live Hugging Face, GPU, downloads, inference and AUTO: NOT RUN.

Integration parent b213d316.

## 2026-12-21 — Open the exact saved hunk containing a reviewed source line

From a confirmed saved source location, the existing Coding Editor hunk review can open the same immutable file, hunk and row page and show the exact highlighted record. Stale input visits, retired controls and mismatched snapshots cannot hand off. Normal expand and navigation are unchanged; no Git, working-tree reads, clipboard or Apply is used. Replayed 159 focused policy and extracted inert callback checks, including old and new sides and multi-file saved diffs. Native WinUI, Windows and Apply: NOT RUN.

Integration parent e7e0d5d4.

## 2026-12-21 — Pinned Ollama JavaScript acceptance observes exact reply identity

The existing opt-in pinned SDK now checks buffered Chat plus the returned logical alias and boolean lifecycle on each yielded Generate and cancellable Chat frame. Natural early termination does not certify cancellation; unobserved trailers and server work are not inferred. Metadata-only stays the default. Replayed 21 of 21 tests with the genuine locked JavaScript SDK on an owned synthetic IPv4 localhost (four before). No real Core, provider, inference or Windows acceptance was exercised.

Integration parent 95b84b6e.

## 2026-12-21 — Compare two verified revisions of one ordinary storyboard still

The localized ordinary Chat command compares the current and immediately previous saved image for one scene, using existing read-only review and exact scoped revision receipts. Both held PNGs are checked and the same ordinary saved conversation is reobserved before reads and display. No protected files, fixed Chat button, generation or modification. Replayed 181 source-linked checks: 98 linked still policies, 77 existing clip cases and six real read-only SQLite checks. View sequencing is a source contract, not native UI proof. Windows held-file adapter, WIC, WinUI and GPU rendering: NOT RUN.

Integration parent 66f0a2ba.

## 2026-12-21 — Workflow draft Undo stays on the loaded editing visit

Undo for copy, input priority, input replacement, splice and single-step move now requires the existing current editor visit, available control and idle save state. Retired, unloaded or saving callbacks cannot mutate the draft or redraw a stale editor. Valid current behavior and range controls are unchanged. Replayed 262 actual-source editor and inert callback checks (252 before). Native WinUI, FlaUI and real save timing: NOT RUN.

Integration parent 1f7b7028.

## 2026-12-21 — Playnite shortcut preview follows the taskbar menu destination

Toggling the existing taskbar-menu destination now updates the read-only preview and Create state from one exact action selection. Empty actions do not advertise a taskbar update, and an unavailable executable retires old plans before planning. No shortcut is written and no game is launched. Replayed 9 of 9 extracted actual builder and preview events against inert boundaries (3 of 9 on the exact prior source); both changed files passed syntax parsing. The new toggle-only FlaUI case, WinUI, Windows shell and physical controller: NOT RUN.

Integration parent 0706d170.

## 2026-12-21 — Document citations recognize supported standalone Setext headings

The bounded Markdown reader now recognizes complete standalone single-line Setext headings, while opaque HTML, lists, quotes, fences, thematic breaks and unsupported fragments do not become citation evidence. Existing same-path standalone projections refresh only in the normal source scan; incomplete rebuilds keep the prior text, marked previous only when different bytes were observed. Replayed 191 actual SQLite and extraction tests including existing RTF coverage. Native Windows, WinUI and a real user corpus: NOT RUN.

Integration parent 55810cf5.

## 2026-12-21 — AMD and Intel dedicated status checks existing driver continuity

Matching AMD or Intel adapter identifiers cannot carry an old observed budget across conflicting driver inventory. The same known driver and both-unknown legacy case preserve genuine zero; a changed or one-sided version clears root and nested usage and the typed headroom without changing capacity or runtime selection. Replayed 81 linked Core status and lifecycle cases (four of ten on the scope-identical prior code, ten of ten after). Physical Windows, AMD/Intel, NVIDIA and eGPU telemetry: NOT RUN.

Integration parent 6a5d9708.

## 2026-12-21 — Exact inference receipts keep their own diagnostics

A verified visible-output receipt now provides its own timing and token diagnostics, instead of being overwritten by unrelated response extensions. Legacy-only counters retain in-range complete integer evidence without a winner receipt. Replayed the real embedded transport using inert HTTP: 56 of 56 versus 51 of 56 previously, with 311 of 311 pairing and cell checks and 156 of 156 schedule checks. Competitive thresholds, strict receipt parsing and gating remain unchanged. Actual providers, inference and Windows: NOT RUN.

Integration parent f4d2a1e5.

## 2026-12-21 — Verified Standard model alternatives honor storage limits

The ordinary Standard hardware advisor now ranks pin-admitted GGUF alternatives from a single publisher revision within observed storage capacity. All held shard names, sizes and digests, existing format and policy gates, quality floor and independent hardware fit stay required. If no eligible alternate fits, the previous blocked advisory remains. Storage or publisher changes cannot replace a previously reviewed artifact. Replayed 226 of 226 actual Core and linked desktop policy tests using inert publisher metadata, including a synthetic RTX 5080 hardware status; exact prior advisor passed 219. Physical Windows, real RTX 5080 inference, live publisher, download and AUTO: NOT RUN.

Integration parent cb606ef9.

## 2026-12-21 — Buffered Responses only projects attributable token accounting

Buffered Responses now keeps visible text, emitted tool items and continuation independent of usage. Exact projection requires one canonical assistant reply, positive prompt input and compatible accounting for the visible output in the same frame; uncertain usage is null, not zero. Replayed 113 of 113 focused actual Core Responses, Anthropic and gateway regression cases. All 21 tightened negative cases previously emitted counts. External clients, actual inference and native Windows: NOT RUN.

Integration parent 7d549eef.

## 2026-12-21 — Saved Symbols navigates exact grouped Go type declarations

The bounded Go projector now gives a supported unambiguous grouped type its exact physical declaration line without executing the repository or resolving types. The Go-only append refresh keeps existing links and IDs, while actual subsequent edits can withdraw stale declarations. Replayed 25 of 25 exported Core/SQLite navigation tests; the four new cases failed against the equivalent prior language/index source. Native Windows, LSP and the 50,000-file acceptance benchmark: NOT RUN.

Integration parent 9d940a7e.

## 2026-12-21 — Android retained media review stays on the displayed visit

Saved-media Previous and Next, metadata receipt polling and dismissal require the exact reviewed visit and peer. Reopening an identical chat or job retires previous preview consent even if Compose skips rendering the intermediate cleared state. Existing polling and explicit preview behavior remain. Replayed 17 Kotlin tests with actual extracted callbacks and inert dependencies (14 of 17 on the exact comparison baseline); all three production Kotlin files passed syntax parsing. Native Compose, physical paired Android and Windows: NOT RUN.

Integration parent 5cef394e.

## 2026-12-21 — UAI-06 truthful browser navigation evidence

A canonical bounded CDP acknowledgement is distinct from a completed page load. Invalid or ambiguous replies, browser errors, downloads and an observed local guard rejection cannot masquerade as success. Existing guard cleanup remains an attempted action. Replayed 31 source-linked parser cases and eight inert flow scenarios. Native Windows browser, WinUI and independent OS egress isolation: NOT RUN.

Integration parent 97e5323b.

## 2026-12-21 — BIC-03 saved counterbalanced inference campaign review

Added a read-only reviewer for an explicit saved v17 report pair and their exact digest-bound request rows. A matching receipt is not a new experiment or a winner. Replayed 27 checks using the actual saved artifact writer and synthetic records; prior schedule, evidence and transport-target regressions were 156, 311 and 49 respectively. Actual provider, model, GPU and native Windows campaigns: NOT RUN.

Integration parent d5fa68b9.

## 2026-12-21 — Keep essential Update Manager actions reachable in narrow layouts

The existing App staged-check, recovery, release and install actions, the managed runtime update and rollback pair, and saved-offer Previous and Next controls now use the same measured action panel already used by the Gallery. Localized labels wrap with stable accessible names and reachability without horizontal scrolling. Layout never dispatches, transfers focus or changes existing ownership and update/install gates. 20 actual linked layout/source regression checks passed, including eight new (five of eight on the comparable base), plus eight extracted actual panel and control-label checks with inert WinUI geometry. Native WinUI, screen-reader focus, 100/125/150 percent DPI and any real MSI/UAC: NOT RUN.

Integration parent c6201a00.

## 2026-12-21 — Repair the inherited Document Search control layout assertion

The source-only regression still required removed legacy pause/cancel calls. Its test-only correction checks the same visible button ordering, actual exact reviewed Core/registration/run control and before/after ownership, with no legacy path. Exact clean original 1/2 versus 2/2 on the same production tree after the fixture correction. No native Windows UI run.

Integration parent 679c5095.

## 2026-12-21 — Move and resize the last verified phone-stand through hole in a single STL copy

Normal Chat accepts an explicit English or Italian combined request, and the existing selected-hole review can apply the same bound operation to the exact supported saved phone stand. Current chat/source receipt and identical stock and height pass before generating a new separate STL. Exact geometry bounds and sampled old/new/earlier openings are rechecked with disjoint clearance and verified restored material, preserving earlier bores and the old source. Refusal cannot fall through to a different revision or model. Actual linked parser/policy/entry guards: 8 passed (4/8 original); exact synthetic Core geometry and refusal scenarios: three passed; three inherited standalone move/resize checks passed. Native WinUI, Windows, slicer, printer and physical fit: NOT RUN.

Integration parent 82853215.

## 2026-12-21 — Read only the exact current receipt identity during signature review

The existing defensive signature-review action now requests a bounded six-field, owner-only no-store terminal receipt observation instead of retrieving the general task. The Core selects only the needed exact retained receipt state; the fixed-domain digest compares transport equality with the same frozen local displayed result and is not a signature or proof of effects. Before and after checks require the exact same already-attested Core and receipt; older, incomplete and replaced observations refuse without fallback. Signing, producer, verifier, export and action behavior are unchanged. Actual Core/Contracts/Intelligence compiled; 153 linked TestServer/SQLite and existing synthetic verification regressions and seven extracted inert Settings/runtime callbacks passed. Native Windows CNG/TCP/WinUI and any real action effects: NOT RUN.

Integration parent 503a0f00.

## 2026-12-21 — Discard NVIDIA status when the selected DXGI adapter changes

The status-only projection now requires the existing original telemetry time and exact selected compatible NVIDIA DXGI identity across both existing observations, including backend, vendor/device/LUID, dedicated capacity, unique name and optional driver agreement. Replacement or contradiction drops both scoped root and nested measurements; true zero stays zero. The change does not attest a shared CLI/DXGI physical identifier, create a Vulkan budget, alter AMD/Intel production or legacy behavior, or add polling/activation. Actual linked Core checks: 71 passed. The original reproduced a stale 8,192 MiB read on same-name replacement. Two inherited Intel fixture errors were exact-anchor reproduced and repaired with the same-time case plus distinct future-row refusal; no production Intel change. Physical DXGI/RTX/eGPU/driver/Windows: NOT RUN.

Integration parent 04081641.

## 2026-12-21 — Distinguish the last confirmed Trending sample from a newer partial or targeted check

Only a bounded official-provider broad observation with a positive pinned Standard Trending result and no known Trending gap or local clipping renews the independent historical date. Incomplete, failed, targeted, offline and revoked-epoch reads do not borrow newer dates; legacy, contradictory and future observations fail closed. Model Hub clearly labels the historical scope and shows current authorized full-refresh guidance only when needed. No new publisher request, data source, model activation, ranking or eligibility change. 118 actual linked Core, publisher-parser/inert HTTP/catalogue and App presenter checks passed (16 new); two App files parsed. Live Hugging Face, real models, native WinUI and Windows acceptance: NOT RUN.

Integration parent 5cccf631.

## 2026-12-21 — Cancel only the reviewed whole-index re-embedding generation

The existing Settings cancellation workflow now requires the same already-running socket-attested Core, exact visible category/launch and an owner-reviewed active re-embedding generation. The separate reviewed command rechecks it inside the existing lock before applying the existing stop and automatic-retry suppression effects. Changed, duplicate, retired or legacy-unconfirmed attempts never fall back or wake Core. A current empty no-store acknowledgment does not certify completion; the passive plan remains authoritative. Genuine semantic Core/Contracts/Intelligence plus 48 actual SQLite/TestServer/transport/regression and 12 extracted inert Settings tests passed. Native WinUI, OS socket attestation and Windows execution: NOT RUN.

Integration parent cf18d6fa.

## 2026-12-21 — Scope fresh media suggestions to the installed managed ComfyUI package

The existing catalogue and discovery views now bound a recognized managed ComfyUI marker observation around the existing inventory read and use only a single compatible vendor's dedicated capacity estimate for fresh Standard media suggestions. Ambiguous, changed or unverified inputs withhold that claim; a larger unrelated GPU never supplies the estimate. The observer does not attest package binaries, active/free memory, runtime compatibility, speed or rendering quality. Cold-bootstrap, curated/manual and existing transfer and automatic lanes stay unchanged. Actual Core/Contracts/Intelligence and 65 linked Core/App tests including 22 new passed; two App sources parsed. Native WinUI, RTX, ComfyUI, actual media download and rendering: NOT RUN.

Integration parent f4cb6ca9.

## 2026-12-21 — Bind Document Search controls to the exact current indexed folder and run

The visible Pause, Resume and Stop actions require the same already-running socket-attested Core and owner-only proof of the exact current registration, reset and live job generation. The reviewed command rechecks these under the existing registry-to-job order and refuses stale or legacy-unconfirmed actions without waking or switching peers. A current whole empty 204 no-store reply acknowledges receipt, not terminal completion; the existing polling cadence remains and a pending stop is not presented as completed. Legacy consumers and unrelated operations are unchanged. Actual Core/Contracts/Intelligence compiled. 119 linked SQLite/TestServer/transport and regression checks plus ten exact extracted inert App cases passed. Native Windows transport and WinUI indexing behavior: NOT RUN.

Integration parent d5f04142.

## 2026-12-21 — Compare the exact original photo and pending ordinary Chat edit side by side

The ordinary image editor now optionally shows labeled original and current-edit previews together. The same bounded decoded source and exact latest edited bitmap are reused, without resampling on comparison or touching the original. Existing Show original and undo are preserved; the exact scope and edited preview must still be current for the existing separate-copy save. Storyboard controls are not expanded. Actual linked BGRA/cache/provenance checks and five extracted inert WinUI action cases: 83 passed with the separate fixture repair, versus 78/82 comparable on the repaired original. Native WinUI, screen-reader/keyboard behavior, WIC and actual Windows save: NOT RUN.

Integration parent 5deb0299.

## 2026-12-21 — Repair inherited image-copy scope assertions without changing production

The inherited source fixtures still expected the old single cancellation token and inline save predicate. The revised checks require the actual linked scope/storyboard tokens and cancellation registration, the exact save options and a direct final review guard before the ordinary copy branch. No production behavior changed. Exact original 73/77, with only the test correction 77/77. Native Windows and real save: NOT RUN.

Integration parent 9e0e32ab.

## 2026-12-21 — Add one-edit and per-language stable-ID witnesses to the synthetic index benchmark

The current 50k test harness adds a separately timed same-byte-length rename of an exact synthetic C# declaration, requires exactly one changed file and checks the old/new saved declaration. It samples one unchanged registered file and symbol identity and its saved manifest per represented language across bulk, no-op and one-edit checkpoints; this is not a claim about all assigned IDs. Existing final independent cold parity includes that edit. The v5 verifier requires all seven disjoint timed phases and exact witness counts; historical v4 artifacts remain unchanged but cannot certify v5. Actual linked Core and disposable SQLite: 28 passed (six new); strict receipt fixtures: 94 passed, versus 88 on the original. Full 50,000-file run, Windows worker/LSP and competitor performance: NOT RUN.

Integration parent 1902f489.

## 2026-12-21 — Recover missing Playnite launcher focus without activating a control

The raw accept and directional paths now recover only to the exact loaded foreground launcher Back/Close control when WinUI exposes no interactive popup or keyboard and focus is no longer owned. Exact root, dialog, visibility and focus are rechecked; absent, replaced, foreign or unwilling controls refuse without falling through. The recovery press never invokes; the existing translator keeps held input from becoming a fresh press. Normal nested and already-owned input remain unchanged. Actual source-linked translator and extracted inert desktop callbacks: 97 passed, against 93/96 comparable on the original. Native WinUI template/focus, physical controller, Playnite and TV: NOT RUN.

Integration parent 22963233.

## 2026-12-21 — Report verified buffered Anthropic-compatible cache reads without inferring tokens

The buffered Anthropic-compatible Messages path derives only the canonical cache-read subset of the exact already-returned, whole bounded ordinary text response for the actual dispatched model. When its counts match, uncached input is the reported input minus the observed subset; unavailable creation, pricing and savings are never inferred. Malformed, ambiguous or different-model evidence leaves existing accounting and text unchanged. Streaming Anthropic, other APIs and routing are unchanged. The mapping follows the official usage distinction: https://platform.claude.com/docs/en/build-with-claude/prompt-caching. Actual semantic Core/Contracts/Intelligence and 163 focused checks passed, including 25 new scenarios with inert provider transport. Native Windows, real provider/SDK and Anthropic streaming cache accounting: NOT RUN.

Integration parent 0e722699.

## 2026-12-21 — Preview the exact competitive inference schedule without making any requests

The existing benchmark now accepts an explicit ScheduleOnly query. It reports the planned order, bounded public synthetic workload digests and phase/count matrix plus conservative endpoint pairing without exposing endpoints, model names, credentials or paths. It returns before transport compilation, requests, handoff, launch or evidence output. The same schedule drives the actual dispatch loops, without weakening any qualification. 156 new offline preview/actual-dispatch-slot tests with inert transport, 311 inference evidence regressions and 49 inert target/transport checks passed. The transport C# was compiled offline; real benchmarking on Windows, GPU and providers: NOT RUN.

Integration parent 0f0f6a89.

## 2026-12-21 — Check the exact saved pinned image before requesting a new video

The existing ordinary reference card offers a read-only active-image input check. It binds the same current pin and persisted exact selected slot (including after a same-chat reopen), verifies the held managed bytes, checks the supported video start-image header/size/dimensions and validates full PNG framing/checksums. Inactive, private, forked or replaced references do not lend approval. No image decoding/routing load, job submission, resume, draft/clipboard or original-file change. The existing localized explicit new-video request is described separately. Real temporary file and saved-data roundtrip checks plus extracted inert App callbacks: 37 passed; 19 inherited on the original. Actual Windows handles/WinUI, RTX and rendering: NOT RUN.

Integration parent 83d12daf.

## 2026-12-21 — Read recorded repetitions from an exact completed Model Hub evaluation

The active Core seals only the exact existing completed actual-launch General Chat evaluation and independently rejoins its unique saved quality/performance records and current candidate metadata before returning optional historical details. Both execution paths must identify the exact model and runtime scope. The dated view displays actual time-to-first-token and decode ranges, positively observed zero/positive versus unknown cache reuse and capped output notes, never a current speed, fit, comparison win or activation. The opt-in same-Core status read refuses incomplete, ambiguous or stale optional detail without changing default status, persisted job format or scoring. Actual semantic Core/Contracts/Intelligence with genuine Acornima and 97 linked checks including 17 new passed; three App files parsed. Physical Windows, real inference, model recommendation and native UI acceptance: NOT RUN.

Integration parent 0c127577.

## 2026-12-21 — Distinguish confirmed cached MSI byte mismatch without changing update authorization

The existing cache reviews now show a fixed result only when the exact held local MSI positively differs from the already confirmed signed length or SHA-256. Missing, inaccessible, altered during observation or unconfirmed signature/metadata and retired scopes retain their separate refusal outcomes. The underlying package verifier still refuses mismatches, and the independent installer, repair admission, authority and download behavior are unchanged. Actual linked tests with disposable files and inert trust fixtures: 112 passed plus seven extracted localized card and scope cases. Native Windows Authenticode, installer, UAC, actual package repair and Windows acceptance: NOT RUN.

Integration parent 3bfefc2f.

## 2026-12-21 — Copy an exact reviewed workflow range beside the original

The existing Copy Range review now optionally inserts clones immediately after the source rather than at the end. Exact live graph and source fields must still match. Only affected ordinals are translated: internal copied inputs refer to copies, external prerequisites stay on the original cards and existing consumers keep their input order. Exact Undo preserves unrelated draft edits and refuses edited copies or a new consumer of them. No save, workflow run, provider call or external publication. With the separate inherited fixture correction, 234 exact linked graph, disposable SQLite regressions and extracted inert desktop callbacks passed. Native WinUI and actual workflow execution: NOT RUN.

Integration parent 6c5f7c08.

## 2026-12-21 — Repair the inherited workflow draft invalidation assertion

The former linked test required an obsolete source adjacency between the input notice and its epoch update. It now verifies the production handler's actual ObserveJoinedInputDraftEdit call, exact epoch advance and subsequent review invalidation. The exact original suite reproduced one inherited fixture failure (225/226); the test-only correction kept the same production code and passed 226/226. Native WinUI: NOT RUN.

Integration parent 21f5a9db.

## 2026-12-21 — Bind the passive Model Hub cleanup card to the current exact Core

The cleanup card passively reads one bounded whole response from the same already-running socket-attested Core, with no older/replacement peer fallback or process startup. A changed, cached, partial or retired observation stays unavailable; only an existing later poll can observe a replacement. No change to operation authorization, ten-minute scheduler, adapter observation or VRAM claims. Actual source-linked coverage: 43 checks, plus four extracted inert callback cadence and retirement cases. Native Windows transport, WinUI and physical VRAM recovery: NOT RUN.

Integration parent 43340254.

## 2026-12-21 — Show an exact read-only file overview in the saved coding diff

File change overview counts actual canonical saved hunk records in the existing picker order, with additions and removals, and does not infer a total from an incomplete, ambiguous or unsupported diff. Selecting a file uses the same exact current picker and receipt; no project file, Git process, clipboard, Apply or patch execution is involved. 131 focused production parser/source and extracted inert UI checks passed, versus 120 inherited on the original. WinUI/FlaUI/native editor acceptance: NOT RUN.

Integration parent 6db42c24.

## 2026-12-21 — Recover verification for an exact already-landed guided GGUF set

Only a live Guided Standard last-landed multi-shard job that positively entered final proof can explicitly recheck its exact original roster, source pins, licensing and held bytes through Model Hub. No content is fetched or moved, and Gaming, current Internet epoch, cancellation, duplicate and stale scope refusals remain. The distinct terminal verified-existing result is read-only and cannot trigger the existing benchmark or onboarding role/verification work, including older completion-only observers. The initial successful download remains unchanged. Actual compiled Contracts/Intelligence/Core with genuine Acornima and 237 focused transfer/onboarding cases (eight new) passed. Live model download, Windows WinUI/RTX, native inference and actual split-set staging and installation: NOT RUN.

Integration parent d9c61406.

## 2026-12-21 — Review exact completed folder indexing issues in Document Search

The same already-attested Core and current exact source row can explicitly return a bounded indexing issue sample. The SQLite issue rows and registration/reset/run witness are published in one transaction. The exact terminal job and registration are checked before and after the read; legacy or missing proof is not interpreted as an empty result. The sample contains up to 24 safe relative labels with fixed categories, separately from the exact stored issue count; no raw reason, source document read, rescan, open or fallback. Actual Contracts/Intelligence/Core compiled with genuine Acornima. 102 actual SQLite/TestServer and focused regressions plus seven extracted inert App callback cases passed. Native WinUI, deployed migration on real user data and Windows acceptance: NOT RUN.

Integration parent e586207b.

## 2026-12-21 — Review one transformed and selectively recolored GLB copy

The opt-in combined preview structurally matches the same selected part before and after the existing bounded transform, then verifies that its isolated material copy preserves transformed BIN, positions, normals, indices and sibling materials. The exact current edit and visit must still own the existing separate-copy save; the original is not written. Geometry-only and color-only retain their established behavior. Source-linked production geometry, actual extracted UI callback/cancellation checks and synthetic real GLB bytes: 167 passed with the separate inherited camera expectation correction. Native WinUI accessibility, actual save-picker/file publication and Windows acceptance: NOT RUN.

Integration parent 0da8e0cc.

## 2026-12-21 — Repair the inherited GLB comparison-camera test expectation

The production camera already accepted a supplied camera or used the default. The inherited source test still required the removed hard-coded local literal. The revised test verifies the actual default, the supplied value, control initialization and both comparison renders; it does not change application behavior. On the exact unchanged base one obsolete assertion failed (161/162); with the test-only correction 162/162 passed. Native WinUI: NOT RUN.

Integration parent 9342d25f.

## 2026-12-20 — Keep Gallery filtering and pagination reachable at narrow widths

Gallery now uses the existing measured action panel for Filter, Sort, Refresh and Previous/Next; Search keeps the full width. Long localized labels wrap, controls retain automation IDs and names, and the same focus/navigation and 24-card pagination logic remains in place. Twelve focused layout/source tests and three extracted BuildUi, Measure, Arrange and navigation scenarios passed; original behavior passed one of three comparable action/layout cases. The fixture uses inert WinUI measurement, not a native rendering or DPI result. Native WinUI, screen-reader/keyboard behavior, and 100/125/150 percent DPI acceptance: NOT RUN.

Integration range base `056abfa`.

## 2026-12-20 — Accept a valid empty Ollama embedding batch without starting a model

The actual mapped modern Ollama embed endpoint returns the model alias and an empty embeddings array for an explicitly empty validated input array. It neither instantiates the embedding service nor reports unavailable metrics; malformed, cancelled or unsupported requests remain rejected and nonempty, legacy and OpenAI handling are unchanged. The response shape matches the upstream Ollama v0.13.5 handler and optional metric fields: https://github.com/ollama/ollama/blob/v0.13.5/server/routes.go and https://github.com/ollama/ollama/blob/v0.13.5/api/types.go#L2980. Exact mapped ASP.NET and adapter with inert runtime: 93 passed, versus 81/93 comparable on the original. Real SDK/socket, ONNX and Windows acceptance: NOT RUN.

Integration range base `4a124f7`.

## 2026-12-20 — Compare complete managed GGUF sets with current publisher metadata

Update Manager adds an explicit cancellable whole-set check for exactly admitted managed GGUF rows. The desktop-owner advisory and the held comparison bind the full ordered group, including each shard's exact publisher pin, size and observed local stamp. A replaced same-size later shard cannot borrow first-shard approval. The check is single-flight, sequential and bounded; the same attested Core, original Internet consent and Gaming gates apply. Exact current Standard publisher metadata and the immutable tree must match the layout and complete pins. Changed-byte counts and unchanged bytes are read-only; there is no download, staging, installation, promotion or recommendation. Actual linked Core and disposable held files with inert publisher replies: 41 passed (19 inherited). Extracted desktop callback and strict transport: nine passed. Native Windows, real publisher calls, actual inference and whole-set update installation: NOT RUN.

Integration range base `4a124f7`.

## 2026-12-20 — Retire stale Playnite TV events after committed preference changes

The exact committed TV/auto-connection identity now fences the queued native event, topology reads, automatic dispatch admission and late local handoff effects. Changing these settings away and back no longer borrows an older absence or queued observation. A replacement watcher rebaselines without launching; successful unrelated and failed writes retain their prior scope. This does not roll back an already accepted external launch or change manual launch authorization. Focused gate/source tests: 101 passed. Production watcher and real temporary settings persistence with inert display/status/launch callbacks: 16 inherited and seven new passed, with two of seven on the comparable original. Native Windows watcher, HDMI hot-plug, sleep/resume, actual Playnite and controller acceptance: NOT RUN.

Integration range base `c380157`.

## 2026-12-20 — Check the configured offline Chat fallback from the named Operator card

The existing named Operator card offers a separately reviewed same-Core offline check. The Core opens only the protected installation's canonical model directory, fallback marker and the one safe leaf it names, with bounded reads and no-recall/no-reparse, hard-link and delete-pending checks; unreadable or uncertain observations stay unconfirmed. This is not package provenance or inference readiness. The named operation has a distinct one-use review and no path or filename output, general role access, personal selection, legacy discovery, download or loading. 72 mapped ASP.NET/SQLite named-account regressions, 21 focused transport and observation scenarios, and 12 extracted dialog/callback cases passed. Actual Windows handles, native ACL/DPAPI/WinUI and model execution: NOT RUN.

Integration range base `81a0580`.

## 2026-12-20 — Restore the exact previous text draft without overwriting newer history

The ordinary previous-draft text command and its existing eligible card now compare the exact current and predecessor in the saved Chat checkpoint and append one guarded revision before publishing success. Building the card does not read the store. A refused, replaced or retired review cannot overwrite newer history or leave a refusal in a later save. Existing split handling and the protected panel publication boundary stay separate. Source-linked extraction with real temporary SQLite: 54 passed, zero failed; 50/53 comparable against the original. Includes reopened chat, existing unrelated turns and assets, recreated row, SQL rollback, commit-time card retirement, and current-card offer controls. Native WinUI, protected panel publication, rendering and physical Windows acceptance: NOT RUN.

Integration range base `97e4eaf`.

## 2026-12-20 — Withdraw ambiguous paired history identities on Android

The Android retained-summary decoder suppresses every collision with a private, invalid or conflicting summary before opening a history document. Equivalent UUID spellings are grouped without rewriting admitted route IDs. A stable ordinary row survives an unrelated refresh; a withdrawn identical row gets a new identity on reappearance, including with StateFlow conflation and Compose callback reuse. The existing Open, Rename and Delete actions recheck the selected identity when dispatching and before applying a result. An already-delivered remote mutation is not claimed to be cancelled. Actual Kotlin serializer/document/row-state/wiring checks: 22 passed. Extracted exact view-model callbacks with an inert delayed transport: 21 passed. Android UI, paired Windows and physical private-chat isolation: NOT RUN.

Integration range base `66434ed`.

## 2026-12-20 — Keep shortlist evidence scoped to its exact reviewed comparison

The shortlist now rechecks only the exact challengers, incumbent, pinned workloads and environments that affected the result under the existing final ledger gate. The ledger still must be globally valid and within retention bounds. The measured result and its recovery hints remain review-only. Production-linked candidate/store/App checks: 226 passed, including real disposable ledger updates across an awaited observation. Two previously blocked unrelated-attempt paths changed; prior pair outcomes and relevant/legacy/overflow/corruption refusals remain covered. Measured reference-host routing, local model execution, native WinUI and Windows acceptance: NOT RUN. No AUTO authority or actual model-use admission was added.

Integration range base `cbf964a`.

## 2026-12-20 — Save numbered Storyboard motion edits before showing them

An ordinary numbered edit now uses the existing checked Storyboard motion transaction; the same still is retained, and the previous render and narration remain available as history rather than becoming the new scene's output. A refused edit is visible only as a transient notice in the exact current visit. Source-linked recovery and real temporary SQLite probes: 55 passed; 50 inherited checks passed, and all four new behavior profiles failed against the original code (50/54). The exact callback checks observe the durable state when the success notifications arrive and an unrelated save after a refused transaction. Native WinUI, retained-history sync, media preview, rendering and Windows acceptance: NOT RUN.

Integration range base `cbf964a`.

## 2026-12-20 — Estimate guided media fit only for the installed portable runtime vendor

Simple image, edit, video and music offers no longer borrow capacity from other vendor adapters when a known managed portable runtime is installed. The pending offer binds the active package marker, and existing admission rechecks that marker and unambiguous dedicated capacity without promising an active device, measured free VRAM or runtime support. Old manual/Verify and clean CUDA bootstrap behavior is unchanged. Actual Server semantic compile (unrelated offline JS type-only stub) and root independently replayed 190 focused tests versus 180 inherited on exact unchanged source. Real Windows DXGI, GPU, ComfyUI, transfers and activation remain NOT RUN.

Integration range base `fd9aaa3`.

## 2026-12-20 — Confirm the durable Storyboard receipt before opening its saved clip

The exact current, named, or explicitly previous recorded scene is matched by value in a read-only bounded SQLite snapshot before opening and after the held file hash, just before player construction. Unrelated changes and supported older receipts remain eligible; replaced/deleted/recreated or retired selections do not open. Root independently replayed 156 focused checks with actual SQLite and an inert player, 133 inherited at base and 140 of 145 comparable red cases on unchanged production. Native WinUI, Windows playback and sharing, rendering and actual hardware remain NOT RUN.

Integration range base `b1164e2`.

## 2026-12-20 — Optimize scoped import matching for large incremental repository changes

The indexed graph now uses a bounded ordinal multi-pattern selector only for larger exact ASCII term groups, with SQLite's existing lower semantics and scoped legacy fallback when rows contain NUL or terms are outside the bound. Sixteen real SQLite and incremental C++ checks passed; the same pooled native handle was independently reused without retaining the connection-local matcher. In matched synthetic 24,000-row SQLite selector tests, 1050 sparse terms reduced median from 8135 to 32.4 milliseconds; 256 dense terms from 426 to 123 milliseconds. Data and encountered order matched; fallback timing was noisy. This does not measure full sync, Windows, external LSP or native 50,000-file acceptance.

Integration range base `b1164e2`.

## 2026-12-20 — Retire a positive model comparison when its exact evidence changes

An actual-launch positive comparison observes the same bounded scoped ledger after the incumbent identity awaits and again after endpoint recalibration and any optional witness work. A retired or unavailable scope becomes NoWinner, independently of optional speed; unrelated scope and legacy negatives retain existing behavior. Whole Server semantic verification used an unrelated offline JS type-only stub, and the actual Core evidence/store and final publication tests passed 160 versus 153 on unchanged comparable source. Windows, actual processes, inference and promotion remain NOT RUN.

Integration range base `f990eb4`.

## 2026-12-20 — Confirm only an already committed disabled Corporate enrollment

A short-lived one-use local readback is offered only for the exact submitted enrollment on its original attested Core and installation. It contains no named account or credential data and performs no additional store write, retry, enable or sign-in. Older Core and absent receipts remain honestly unconfirmed. Actual scoped mapped ASP.NET and SQLite passed 72 versus 70 on the exact baseline, with 14 exact view callbacks and 12 transport checks. Real names, passwords, production store, Windows DPAPI/ACL and WinUI remain NOT RUN.

Integration range base `b155757`.

## 2026-12-20 — Keep the exact current-visit source and prevent duplicate image-video retries

A same-visit transient receipt is issued only after acknowledged durable ordinary image save. The exact existing source, request and one attested running Core remain bound through a bounded canonical create receipt, compact poll and same-job complete inline binary response. Unknown results disable re-launch rather than resending. One exact separate short Stop request may acknowledge receipt, not terminal arrest. Reopened, synced or imported chats have no retry authority, and legacy first behavior does not grant it. Actual extracted tracking, SQLite, strict transport and synthetic cold socket tests passed 80/80, with 22 inherited controls and a legacy negative same-size replacement case. Native Windows, real Core, ComfyUI, codecs, actual GPU media and post-reopen recovery remain NOT RUN.

Integration range base `65f4f86`.

## 2026-12-20 — Do not recommend exact new architectures from an ambiguous runtime tag

The default Starter, Model Hub and Onboarding exclude unverified exact architectures when installed package evidence is incomplete or ambiguous, instead of borrowing a sibling or asserting an update is needed. The ordinary local canonical core is a package observation only, not a loaded child. The whole Semantic Server compile with unrelated offline JS index signature stub and actual linked Core and App matrix passed: 285 checks, with 275 of 282 comparable checks passing on unchanged production and three new path guard checks. No actual Windows package startup, GPU inference, runtime load or authority change.

Integration range base `65f4f86`.

## 2026-12-20 — Index competitive report rows without changing evidence semantics

Report materialization now groups original row references once by stack, context and concurrency. The exact ordered output matches the previous linear selector for valid, empty, mixed invalid-phase and duplicate-slot cells. The 311 focused production-linked evidence tests passed. Seven alternating synthetic 4128-row, 72-cell full-report pairs reduced median from 5.432 to 2.031 seconds and p95 from 8.010 to 2.741 seconds, with old-versus-old jitter measured separately; wide and ordinary report bytes matched. These are reporting costs only; providers, model throughput, Windows and physical comparisons remain NOT RUN.

Integration range base `fa5c6d7`.

## 2026-12-20 — Use the selected single Vulkan device when estimating model fit

The existing Vulkan launch plan selects one device and does not request multi-GPU splitting. Model Hub and startup estimates now match that lane without changing automation, download review, or actual launch. Exact client estimator, advisory rendering and Startup tests passed 87 versus 82 on unchanged production, including AMD and Intel, external sibling and zero live headroom controls. Existing CUDA and legacy paths retain their supported behavior. Real Windows DXGI/PDH, AMD, Intel, eGPU, UI and model loading remain NOT RUN.

Integration range base `f32317b`.

## 2026-12-20 — Wait for a full quiet window after a long foreground inference

Existing bounded Busy probes can enter one deferred same-cycle episode, following actual coordinator activity without polling or taking a lease. An exact continuous ten-minute interval is consumed atomically with the first and only cleanup admission. Exact owner, Gaming and shutdown retirement remain closed. Entire Server semantic validation used an unrelated offline JS signature stub. The actual compiled production coordinator and timer passed 124 fake-clock checks versus 113 on exact unchanged source. Windows process exit, ComfyUI/assistant inference, GPU and recovered VRAM remain NOT RUN.

Integration range base `493e543`.

## 2026-12-20 — Return lost Playnite settings focus to the edited preference

A save captures the exact focused control or its currently active ComboBox item before disabling preferences. After actual current readback the original focus is rescued only when focus is lost on the same foreground dialog; never selecting or invoking. Independently verified 22/22 managed callbacks versus 13/22 on exact before, and corrected combined scope suite 24/24. Tested the existing stop-streaming effective availability controls without altering production Stop behavior. Microsoft documents ItemsControlFromItemContainer at https://learn.microsoft.com/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.controls.itemscontrol.itemscontrolfromitemcontainer. Native WinUI/FlaUI, controller, TV and DPI remain NOT RUN.

Integration range base `493e543`.

## 2026-12-20 — Cover effective streaming Stop availability in the focus regression

The previous source-only regression expected stream activity to stand in for effective Stop availability, which was already wrong on the untouched base. The updated assertion keeps focus-before-hide and lost-only rescue with no Invoke or Click, and adds eight typed truth-table tests. Exact baseline had one stale assertion; corrected baseline passed 23/23, and the same suite with the independently reviewed preference change passed 24/24. Six managed Render controls passed before and after the product change. No Windows, stop action or hardware exercised.

Integration range base `493e543`.

## 2026-12-20 — Navigate a saved Git diff containing quoted Unicode filenames

The saved native review can select, search and navigate bounded canonical quoted paths while preserving the original raw text, intact hunk records and whole-view fallback. Existing selective Apply and live Git paths are unchanged. Git's documented core.quotePath behavior is at https://git-scm.com/docs/git-config and its diff implementation at https://code.googlesource.com/git/%2B/HEAD/diff.c. Source-linked checks passed 166 versus 163 comparable baseline and 18 inert exact view callbacks versus 17. Real Git, Apply, Windows, WinUI and FlaUI remain NOT RUN.

Integration range base `5dd42e2`.

## 2026-12-20 — Recover only the missing signed companion for the reviewed local MSI

An explicit separate local recovery verifies the already held package and current signed offer, allows only a create-only companion, and rechecks the persisted bytes before reporting success. Managed independent checks passed 123 versus 113 inherited; all 23 exact inert view callbacks passed, including nine recovery cases. Held slots, concurrent conflicting files, scope retirement and unconfirmed readback were exercised. Real Windows cache, native WinUI, actual signed package, UAC, installer and network remain NOT RUN.

Integration range base `5dd42e2`.

## 2026-12-20 — Keep an ordinary Gaming pause until a resume is actually admitted

The exact ordinary source entry holds the existing pause during validation and consumes it only with accepted worker admission or verified completion publication. Interrupted manual or automatic review never restarts by itself; manual supersession, Gaming reentry, overlapping attempts and owner Cancel or Remove remain scoped. Whole Server semantic verification used an unrelated offline JS signature stub. The in-process actual managed service passed 14 inert cases versus 3 comparable baseline cases; native Windows, live downloads, Playnite and GPU remain NOT RUN.

Integration range base `5dd42e2`.

## 2026-12-20 — Report unsupported Ollama model-details modes explicitly

The compatibility endpoint handles default optional Show fields without changing the existing catalog projection. Explicit unavailable verbose, manifest, runner and override modes fail before model catalog access; fixed errors include only recognized option names. Verified 70 exact managed handler, bounded request body and TestServer cases versus 55 on the exact baseline. Reviewed the upstream Show description (https://docs.ollama.com/api-reference/show-model-details) and Go ShowRequest (https://github.com/ollama/ollama/blob/main/api/types.go). Native SDK, complete host, Windows and actual runtime remain NOT RUN.

Integration range base `19d9cd5`.

## 2026-12-20 — Bound Word extraction without publishing incomplete rows or misleading citations

The managed OpenXML extractor now counts exact LF-based logical text and retains only complete paragraphs and rows within the configured maximum. Table segments can flush at row boundaries while preserving headings and citation offsets. Cold and warm SQLite/FTS replay passed 16 checks versus 8 on the same fixtures with baseline production, which could persist and find a refused row. No general cache invalidation; a fresh index or explicit rescan is needed for existing projections. Office, Windows UI and the archive worker remain NOT RUN.

Integration range base `95003cf`.

## 2026-12-20 — Apply only the exact reviewed Scheduled Research policy change

The owner-only reviewed policy command is bound to the exact persisted policy revision, enabled state, active and settled run, parked state and Stop under the existing schedule lease. The result distinguishes accepted, true no-op and changed without mutation. Older Core without the capability remains read-only in this Desktop review; legacy and Android behaviors retain their rules. Actual mapped route and private file store passed 58 checks versus 55 inherited; 14 client and 77 run, Stop and view callbacks passed. Live network, research, model, Windows and Gaming remain NOT RUN.

Integration range base `6b9f79b`.

## 2026-12-20 — Review and admit exact guided text weights without a Vision projector

The guided public Standard flow presents exact text shards under one attested Core, confirms positive scope on the separate reviewed plan and start, and replans the immutable full tree without queuing a companion. The scoped anonymous transport does not consult the Hub token, and distinct staging and the existing destination lock separate it from legacy partials. The actual Server caller graph compiled with an unrelated offline JS index signature stub; focused replay passed 323 checks versus 288 inherited and seven actual compiled-service inert cases passed including concurrent legacy isolation. Hosted route, live Hugging Face, Windows UI, GPU, actual recommendation and owned model use remain NOT RUN. AUTO remains off.

Integration range base `6b9f79b`.

## 2026-12-20 — Reject impossible zero prompt counts in dedicated MCP streaming

The final dispatch binds a one-bit nonblank user text observation to its exact returned response. MCP aggregation refuses that round's contradictory zero input and dependent cache, keeping independent output and visible/tool events. Actual source-linked SSE and inert final HTTP dispatch passed 116 checks versus 109 of the same suite on the exact baseline; 94 inherited checks passed before the new fixtures. Real provider, Windows and full build remain NOT RUN.

Integration range base `d2a0d67`.

## 2026-12-20 — Edit a separate copy of the exact storyboard scene image

The saved single-scene preview hands the verified frozen PNG to the existing transform after closing the preview. An explicit Save performs a local-only named SQLite checkpoint comparison and appends one neutral attachment without mutating official scene media or enqueueing a sync. Focused replay passed 74 checks (65 inherited on exact baseline), including actual disposable SQLite and filesystem checks for refusal and rollback. Windows UI, decoder and real visual continuity remain NOT RUN.

Integration range base `c7d934d`.

## 2026-12-20 — Check a missing first TV monitoring observation without opening Playnite

The existing Console Displays control obtains only one bounded same-peer complete topology after the watcher has started but no baseline exists. It installs no baseline when the owner, watcher, configuration, or real event changes. It never dispatches, restarts or changes settings. Focused source-linked checks passed 96 versus 89 inherited on the exact baseline, including a separate root replay of 90 gate and 16 inert MainWindow callback cases. Native Windows, Core socket, TV hot-plug and Playnite remain NOT RUN.

Integration range base `277ae35`.

## 2026-12-20 — Refit the existing reference cable clip from ordinary Chat

A standalone instruction such as `Fit this clip to a 10 mm cable` edits an exact same-chat reference STL only after verifying the source recipe and byte digest. Independent serialized-mesh rays verify both nominal channel movement and top-slot movement. The previous height scale and original STL remain unchanged; unsupported or unbound instructions do not fall back to fresh generation. Fourteen focused checks passed versus zero on the exact baseline, plus eleven selected inherited geometry and binding checks. Physical fit, slicing, printing and Windows UI remain NOT RUN.

Integration range base `4413c19`.

## 2026-12-20 — Review Corporate local account renames without replacing their identity

The existing guarded owner review supports a local account rename only on a capable attested Core. The same account keeps its verifier, role and enabled state; previous sessions for that identity are invalidated. Audit reports a fixed action with neither name. Actual disposable SQLite and mapped ASP.NET checks passed 51/51 versus 48/51 on the exact baseline, with 22 isolated Desktop callback and 8 exact header checks. Windows DPAPI, WinUI and real accounts remain NOT RUN.

Integration range base `3fc0589`.

## 2026-12-20 — Resume interrupted coding index updates with the current file content

The ordinary semantic index retry hashes an already pending live path despite unchanged apparent metadata. The replay verifies exact changed declaration, cancellation, unchanged neighbor and saved IDs, a later zero-hash no-op, independently fresh graph parity, and existing interrupted-removal cases. Actual SQLite and Roslyn-linked checks passed 94/94 versus 92/94 on the exact baseline; native worker, UI and 50,000-file workload remain NOT RUN.

Integration range base `b277edf`.

## 2026-12-20 — Check the saved clip plan when recovering an assembled video

An ordinary already-final receipt now requires its exact recorded clip plan. A held large artifact or the same inline snapshot must declare the planned joined or trimmed sample count before completion; a missing final does not reopen submission. Direct known legacy single-clip and Story paths stay separate. Source-linked recovery replay passed 70/70 versus 58/70 on the exact baseline with real JSON storage and MP4 checks. Full hosted project, FFmpeg, decoded frames, Windows and native rendering remain NOT RUN.

Integration range base `b277edf`.

## 2026-12-20 — Skip one unnecessary rootless Playnite process-table scan

Rootless full samples now skip the fixed-point descendant traversal only when neither a verified root nor a revalidated tracked parent can seed it. Focused source-linked checks passed 57/57 (56/57 on the exact baseline); 336 captured behavior rows matched. At 600 synthetic rows, median was 52.18 to 24.67 microseconds and allocation 109832 to 70640 bytes. Active-session tail timing was noisy; native Playnite, Windows, hardware and FPS were NOT RUN.

Integration range base `c7f5028`.

## 2026-12-20 — Add an opt-in exact saved model-pair check

The owner-only pilot reads the existing compare receipt without running a benchmark, starting Core, or downloading anything. The exact candidate and incumbent pins, whole proof, and recent saved timings are required. The PowerShell artifact passed 275 focused checks (241 existing checks on the baseline). Actual Core, Windows and GPU measurements remain NOT RUN.

Integration range base `c7f5028`.

## 2026-12-20 — Require actual client-visible overlap to rank concurrent benchmark batches

Actual transport compiled and exercised with inert handlers: 49 passed versus 46 on v16. The exact PowerShell scorer and report: 310 passed versus 286, with false nominal overlap reproduced on the unchanged base and intentional v17 contract changes. Independent client offsets do not observe server scheduling. No socket, provider, native device or benchmark competition: NOT RUN.

Integration range base `2778b62`.

## 2026-12-20 — Keep Desktop paired imports on one Core and preserve concurrent local edits

Production-linked exact reviewed read, privacy, and temporary SQLite transaction: 108 passed. The exact unchanged base passed 71 of 90 comparable checks; seven additional updated-version cases only compile with the new helper and other focused controls are documented in the artifact. The exact pre-read row and Core scope are rechecked near commit; no new startup, backup, requeue or attachment deletion. Real Android/Windows pairing and native peer transport: NOT RUN.

Integration range base `ec6db41`.

## 2026-12-20 — Report installer handoff without claiming installation

Production-linked session and fixed captions: 30 passed versus 23 inherited. Exact inert Desktop callback: 20 passed versus 3, including explicit RunAs cancellation, lost wait, unknown/nonzero exit, accepted handoff and retired visit. No actual helper process, UAC, signing or install. Native Windows lifecycle: NOT RUN.

Integration range base `d76924d`.

## 2026-12-20 — Withhold old standalone RTF evidence until its exact rebuild

Production-linked actual temporary SQLite, extractor, scoped status and formatter: 82 passed versus 81 on exact base. The test makes file-row DELETE impossible, rolls back a failed owned-chunk update, and then rebuilds the exact row ID, leaving neighboring sources unaffected. Old metadata visibility does not certify body evidence. No new job or source file mutation. Actual Windows/Office and archive behavior: NOT RUN.

Integration range base `d76924d`.

## 2026-12-20 — Add the explicit native AMD or Intel dedicated-memory test lane

Portable PowerShell exact-case, fresh no-skip report and existing-lane isolation fixtures: 24 passed. Existing semantic proof (88) and Corporate proof (10) passed. The added runner lane uses the existing unchanged physical test, Release x64, at most two CPUs and one xUnit thread; no dependency restore. Actual native Windows DXGI/PDH, AMD, Intel, eGPU and inference: NOT RUN.

Integration range base `972ab71`.

## 2026-12-20 — Keep Unicode fallback out of newly indexed RTF evidence

Production-linked structured extractor and actual SQLite index: 81 passed versus 69 of 81 on exact base. The synthetic citation contains real visible Unicode and cannot cite discarded ANSI fallback; separate neighboring TXT remains searchable. Existing older rows are not changed by this patch. Native Windows and real office data: NOT RUN.

Integration range base `972ab71`.

## 2026-12-20 — Verify one explicitly selected staged signed update offline

Production-linked verifier and local cache/policy tests: 113 passed versus 94 inherited; exact Desktop callback stand-ins: 14 passed. No changes to the existing release signature verifier or trust anchor, no network/cache writes or installation. Native Windows picker and held handles, actual signed MSI and UAC: NOT RUN.

Integration range base `8b1ba85`.

## 2026-12-20 — Keep STL keyboard controls in the active exact preview

Production-linked viewport keyboard and pointer callbacks with inert controls: 84 passed versus 65 of 84 on the exact base. Plain arrows, intentional repeat and active focus behavior remain; no geometry changed or saved. Real Windows keyboard, Narrator and DPI: NOT RUN.

Integration range base `8b1ba85`.

## 2026-12-20 — Select a duplicate-named indexed document by exact relative path

Source-linked actual temporary SQLite index, planner and registry fences: 29 passed versus 14 inherited. Conflicting same-name files, duplicate and deselected sources, unsafe selectors, database/registry changes, cancellation and foreign citations cannot broaden evidence. An opt-in trace check on disposable data preserves the existing ordinary trace and excludes qualified or refused explicit requests; removing only the guard reproduces the unwanted write. No live file open or new route. Native Windows/Office/ONNX and actual model: NOT RUN. Example: In the file "team-a/report.txt", find ECU-1234.

Integration range base `8b1ba85`.

## 2026-12-20 — Keep an admitted saved diff navigable for its exact review visit

Production-linked diff projection and wiring: 145 passed versus 144 inherited. Exact outer callback and hunk tests exercised the actual five-second read deadline with inert controls: 17 passed versus 13, including expired admission and later valid review navigation. No Git, live editor or Apply. Native WinUI/keyboard and full suite: NOT RUN.

Integration range base `8b1ba85`.

## 2026-12-20 — Defer automatic AI return when the owned Playnite exit is no longer clear

Production-linked watcher and detached process classifier: 135 passed versus 132 inherited; exact extracted orchestrator/provider/first-GameStop boundary: 7 passed versus 2. A late observation cannot authorize a restore; this is not atomic Windows process proof. Manual return authority remains unchanged. Actual Windows, Playnite, GameStop, GPU reload and FPS: NOT RUN.

Integration range base `1d02320`.

## 2026-12-20 — Do not publish an impossible exact Ollama prompt-token count

Existing bridge translator, buffered and NDJSON callbacks with inert provider replies: 150 passed. Four actual boundary cases reproduced false prompt/cache zero on the unchanged base, with legitimate-zero controls preserved. No model or provider contacted. Native Windows/full chain and inference: NOT RUN.

Integration range base `1d02320`.

## 2026-12-20 — Keep background removal on the exact selected image

Exact managed reviewed source file, inert transport and native-stage callback stand-ins: 29 passed versus 2 inherited. Same-size same-time replacement, retired visit/Core, partial or invalid output, and unknown acceptance cannot trigger a fallback or repaint. Exact transport also bound against real peer-attestation source. Native WinUI, Windows path/peer behavior and real Cutout model: NOT RUN.

Integration range base `d1270f7`.

## 2026-12-20 — Index Python type stubs separately from runtime modules

Production-linked actual SQLite ordinary/detached indexing and saved symbol reader: 71 passed. With the new tests, the unchanged base passed 67 and failed all four added cases. No dependency, execution, or worker installation. Native Windows, real Python AST worker/LSP and 50,000-file validation: NOT RUN.

Integration range base `d1270f7`.

## 2026-12-20 — Edit a saved game's controller response in Controller Tools

Production-linked mapped ASP.NET owner route and local library/profile store: 37 passed versus 24 inherited. Exact Desktop callback stand-ins: 16 passed. Changed or ambiguous game, retired review, browser or paired access do not write; complex A/B and other remaps are preserved. Existing active-session behavior and canonical title storage are unchanged. Real Windows/WinUI, Playnite and controller: NOT RUN.

Integration range base `1786343`.

## 2026-12-20 — Append an explicitly ordered set of comic panels to the same storyboard

Source-linked preparation, exact callbacks and isolated real SQLite through both ordinary storyboard routes: 96 passed versus 78 inherited. Order survives reopen, prior bytes and scene IDs stay unchanged, and failed or retired writes roll back both variants. No model or render used. Native WinUI, rendered media and GPU: NOT RUN.

Integration range base `1786343`.

## 2026-12-20 — Keep the exact guided Image files through Verify completion

Source-linked existing worker and evidence/digest: 20 passed versus 11 inherited. The inert file-object fixtures cover same-name, size and timestamp replacement; alternate companions; cancellation; and one digest pass per approved asset. Full hosted entry fixture, real native sharing and any Image generation: NOT RUN.

Integration range base `1786343`.

## 2026-12-20 — Split a saved text-only comic panel into two exact authored beats

Production-linked parser, draft, source wiring and actual isolated SQLite history: 64 passed versus 43 inherited. The same titled other conversation and existing media survive reopen and restore; a failed write or final visit retirement rolls back instead of publishing. No generation or history policy changes. Native Windows, WinUI and rendering: NOT RUN. Example: Split comic panel 2: First caption | Second caption | New image description.

Integration range base `80451f3`.

## 2026-12-20 — Save the exact completed video after an interrupted Create wait

Exact reviewed read, receipt, strict MP4 body and Windows-stage stand-ins: 61 passed; 33 inherited passed on the base. The exact saver also compiled against the real peer-attestation source. The current visit may retrieve one existing inline video and never regenerate or retry after an uncertain local save. Actual Windows peer, NTFS rename, WinUI and rendering: NOT RUN.

Integration range base `e798290`.

## 2026-12-20 — Bind approved Playnite startup to the exact observed TV

Production-linked Playnite launcher, inert actual endpoint, topology and prior hot-plug regressions: 139 passed versus 130 inherited. Exact transport stand-ins: 11 passed. Existing explicit and independent starts are unchanged; no generic fallback for a claimed selected-TV startup. Actual Windows sign-in, hot-plug, Playnite process and Fullscreen placement: NOT RUN.

Integration range base `e798290`.

## 2026-12-20 — Reject joined video that is shorter or longer than the exact plan

Managed parser, owned publication and exact production concatenation callback using an inert writer: 43 passed. The baseline was 22 of 24 comparable cases and published complete but short or untrimmed samples. Correct fixture preserved exact bytes; ordinary single-clip envelope and narration remain unchanged. Actual FFmpeg, ComfyUI, Windows, model behavior and speech-to-video: NOT RUN.

Integration range base `2784dfc`.

## 2026-12-20 — Add the complete reviewed named-account lifecycle to native acceptance

Exact current source-linked disposable named ASP.NET and SQLite fixtures: 2 passed. PowerShell manifest and exact no-skip TRX proof: 10 passed; the old manifest cannot satisfy the new mandatory case. The new Windows Fact was compiled but not executed here. No actual accounts, service restart, Windows DPAPI/NTFS, WinUI or UAC: NOT RUN.

Integration range base `2784dfc`.

## 2026-12-20 — Add the native synthetic Candidate custody prerequisite

Portable production-linked regressions: 69 passed; the four new native Windows fixtures compile and are skipped here. PowerShell syntax, explicit opt-in and non-Windows refusal checked. No app, real profile, Core start, model work or authority change. Native file object, actual Use in Chat and inference: NOT RUN.

Integration range base `2784dfc`.

## 2026-12-20 — Submit only the current exact Create Video draft

Production-linked draft, preference revisions, wiring and exact existing MediaJobClient with inert transport: 57 passed; exact base passed 30 inherited tests and failed one stale source assertion already describing the old dispatch signature. No new runtime or Core model pin; external settings, selected bytes and renderer are not proven. Native WinUI/ComfyUI and resident video: NOT RUN.

Integration range base `64128ca`.

## 2026-12-20 — Confirm already applied named-account changes after a lost response

Exact Desktop callback stand-ins: 13 passed versus 6 on the unchanged base. Earlier selected actual local ASP.NET + temporary SQLite coverage: 48 passed (44 on the exact base); final narrowed route replay: 5 passed including replacement-and-return. The bounded in-memory receipt needs original exact consent, current installation and same desktop owner; no credential is retained or resubmitted. Actual restart, real accounts and Windows/WinUI: NOT RUN.

Integration range base `64128ca`.

## 2026-12-20 — Recheck the exact actual-launch incumbent before publishing a positive pair

Production-linked final policy and exact existing ASP.NET callback with inert runtime/planning/proof: 25 passed (16 policy and 9 callback). The unchanged base passed 1 of 9 exact callbacks and disclosed stale positives in eight. No runtime was started or recommendation authority added. Real Windows/RTX, model load, inference and promotion: NOT RUN.

Integration range base `64128ca`.

## 2026-12-20 — Retire the exact named-account session with its card

Exact extracted Desktop callbacks: 12 passed versus 6 on the unchanged base. Selected production-linked ASP.NET and disposable SQLite regressions: 25 passed. The one bounded End has no retry or remote-success claim, never contacts a replacement Core and does not duplicate explicit sign-out. Real named account, app shutdown and native WinUI: NOT RUN.

Integration range base `3060969`.

## 2026-12-20 — Preserve separate verified and manual Music composition

Production-linked admission, transport, owner gate and lane regressions: 40 passed (11 inherited); three Windows-only cases were not run. The verified managed file and ordinary parent are held across local admission without a per-song full rehash. No fallback from reviewed to manual; existing ordinary Chat and v1 are preserved. Native WinUI, Windows handle behavior, ComfyUI/ACE-Step, GPU and actual generation: NOT RUN.

Integration range base `3060969`.

## 2026-12-20 — Require an exact ordinary managed file for verified speed evidence

Source-linked owner-gated handler, file lease/hash/projection, ledger and installed-file route: 56 passed. The exact base passed 44 of 48 comparable checks and failed four ambiguous-file regressions; eight new pure metadata cases require the shared helper. No load or promotion occurs. Actual Windows file attributes, RTX speed and full suite: NOT RUN.

Integration range base `3060969`.

## 2026-12-20 — Check the fixed Corporate CPU dependencies before launch

Production-linked Corporate observations: 64 passed versus 53 inherited. Four extracted, inert launch-boundary checks passed for the exact existing pre-stop and prelaunch calls. Windows reads only metadata from the held package set; this does not authenticate DLL contents or prove loading. Real clean Windows handles, app-local loading, package installation and upgrade: NOT RUN.

Integration range base `bbbcc7c`.

## 2026-12-20 — Show the exact settled scheduled research receipt on reopening

Production-linked journal, store, presenter and view wiring: 91 passed. The unchanged base passed 78 inherited checks and failed the new exact wiring check; the other 12 new tests require the new helper. The synthetic stopped-run journal reopen recovered that exact interruption without displaying another run's material as its output or dispatching a job. Real Windows UI, research, Gaming, and paired phone: NOT RUN.

Integration range base `bbbcc7c`.

## 2026-12-20 — Compare both sides of one exact saved hunk

Production-linked diff projection: 142 passed (132 inherited); exact desktop callback stand-ins: 9 passed. The UI clears retired or switched scope and refuses incomplete projection rather than truncating. Actual Windows native UI, live Git/worktree, editor and Apply: NOT RUN.

Integration range base `ae35720`.

## 2026-12-20 — Move the last verified through hole in a saved reference STL

Actual managed STL and Chat binding: 6 passed, plus 6 inherited focused bore/receipt/routing checks. A raised synthetic two-bore 72 by 8 reference phone stand moved X=16 to X=6 at Y=-25, byte-matched an independent expected recipe, preserved the previous bore/exterior/ground/original and undid to the exact earlier output. No continuous printability claim. Windows/WinUI, slicer/printer, physical fit and full suite: NOT RUN.

Integration range base `ae35720`.

## 2026-12-20 — Keep the 4B idle release on the exact assistant from the completed media job

Linked coordinator, passive-release and status regressions: 170 passed versus 158 inherited. The dedicated role is in-memory and false by default; no new model/process start or authority. Real Windows/GPU/RTX memory return, native process exit and full build: NOT RUN.

Integration range base `a9d3474`.

## 2026-12-20 — Keep the fixed MiniLM check on its exact named Operator session

Exact Desktop callback stand-ins: 12 passed versus 3 on the unchanged base; actual linked in-process ASP.NET routes and protected temporary SQLite with a synthetic file observer: 17 passed. Sign-out remains available during the check. Native Windows, real accounts, actual fixed asset and Corporate readiness: NOT RUN.

Integration range base `d353798`.

## 2026-12-20 — Preview fixed backup categories from the exact selected held archive

Linked bounded ZIP, matching manifest, local pre/post custody and existing restore decision regressions: 101 passed versus 75 inherited. Additional metadata does not inspect member contents other than the bounded manifest, follow uncertain paths or reopen a replacement. Real Windows file handles, SMB/recall behavior, real archives and actual restore: NOT RUN.

Integration range base `9fbd8e8`.

## 2026-12-20 — Separate Gaming whole-card telemetry from PaRuX process release

Linked adapter parser, UUID coherence, cancellation, ownership, measurement and presentation: 55 passed versus 28 inherited; exact entry and Guard callbacks with inert adapters: 8 passed. No actual GPU/driver, Playnite, process stop, Windows/eGPU or FPS data: NOT RUN.

Integration range base `2064bf6`.

## 2026-12-20 — Verify privacy and exact identity before paired desktop history import

Production-linked exact download/admission and inert history callback tests: 69 passed (44 inherited); ordinary Android and Desktop payloads retain the positive path. No new requests, pairing authority, Android change or deletion. Actual Windows/Android pairing, transport, restart, native history and portable backup: NOT RUN.

Integration range base `7c278f6`.

## 2026-12-20 — Separate incomplete repository checks from fresh ranked Trending evidence

Linked full provider using inert Hugging Face payloads, exact catalog/store, observed Trending shortlist and metadata presenters: 156 passed versus 139 on the same baseline set; 13 C# files passed source syntax. Exact manual records and setup remain usable; no download or authority change. Live Hugging Face in this slice, actual inference, full test suite and native Windows/WinUI: NOT RUN.

Integration range base `083972e`.

## 2026-12-20 — Read only the exact Computer Use receipt during an existing signature review

Production-linked receipt/custody tests: 50 passed (26 inherited); exact existing reviewed GET callback stand-ins: 6 passed. The established signature library and authority are unchanged. Actual Windows CNG, transport/UI, Computer Use and independently retained effect evidence: NOT RUN.

Integration range base `b7e5b7f`.

## 2026-12-20 — Audition a reviewed range of existing storyboard narration

Linked PCM, exact held synthetic WAV, parser, ownership, cancellation and existing read-aloud regressions: 61 passed versus 48 inherited; five C# files passed source syntax. No actual player, recording device, speech synthesis, Gaming or Windows acceptance: NOT RUN.

Integration range base `375aaef`.

## 2026-12-20 — Bind Developer Browser online policy to the exact running Core

Production-linked scope/parser regressions: 41 passed versus 14 inherited and exact navigation callback stand-ins: 7 passed. No new host, trust, permissions, browser startup outside existing owner path or Core wake. Native Windows, real browser, sockets/DNS, actual external requests and OS confinement: NOT RUN.

Integration range base `506d046`.

## 2026-12-20 — Capture one native DPI scale without changing the owner display settings

Inert capture-boundary checks: 12 passed; offline DPI parser: 122 passed (115 inherited). Owner command from a clean checkout after preparing the local unpackaged x64 Release Desktop/Core/FlaUI build and manually selecting the scale: `pwsh -NoProfile -File tools/validation-runs/run-native-dpi-scale.ps1 -Run -Scale 125 -ExactSourceCommit <full-sha>`. Keep the fresh TRX private; use the existing three-report verifier for the full matrix. Native Windows, FlaUI and DPI layout on hardware: NOT RUN.

Integration range base `caaf584`.

## 2026-12-20 — Preview exact numbered pinned references from ordinary Chat

Linked pure production guard, held synthetic image and saved-model JSON checks: 65 passed (53 inherited); no new persistence or sync/backup authority. Actual Windows, WinUI, native decoder, real HistoryStore SQLite route and GPU/ComfyUI: NOT RUN. Standalone historical MP4 digest recovery remains open.

Integration range base `90a26b9`.

## 2026-12-20 — Bound the private Operator history to its exact visible session

Controlled monotonic presentation checks: 7 passed. Exact Desktop callback stand-ins: 7 passed versus 1 on the unchanged base. Existing session status is read only while this modal is active; no renewal, store or permission change. Real account sessions and native WinUI/Windows: NOT RUN.

Integration range base `c2b0184`.

## 2026-12-20 — Require matched first-visible boundaries in competitive timing

Linked cell evidence: 297 passed versus 276 inherited; inert HTTP/SSE: 46 passed versus 45 inherited; schedule fixtures: 15 passed; fresh actual PowerShell Add-Type compile passed. No live stacks, GPU, Windows, provider, or measured competitive victory: NOT RUN.

Integration range base `521215d`.

## 2026-12-20 — Bind final rendered prompt counts to the exact managed text launch

Linked Core parser, scoped request and budget/accounting regressions: 108 passed versus 89 inherited. No startup or extra provider call; pool, Vision, legacy and unavailable scopes remain non-exact. Native Windows sockets, real credentials, GPU/runtime, model inference, MCP and full project tests: NOT RUN.

Integration range base `74ff22b`.

## 2026-12-20 — Reconfirm the owned Playnite exit before requesting foreground

Linked watcher, strict parser and bounded queue: 113 passed versus 93 inherited. Exact application/client callback stand-ins: 18 passed. No atomic native focus/process proof; real WinUI, Windows, Playnite, foreground, TV, display and controller: NOT RUN.

Integration range base `74ff22b`.

## 2026-12-20 — Keep document folder actions and pagination reachable

Linked synthetic layout and exact surface regressions: 26 passed versus 24 on the unchanged base, including nine exact panel arrange/measure cases. Native WinUI, screen readers and DPI 100/125/150 percent: NOT RUN.

Integration range base `74ff22b`.

## 2026-12-20 — Review and replace ordered inputs of an existing draft step

Linked production graph helper, DTO, preview, scoped history and exact callback stand-ins: 196 passed, including 173 inherited. The local review rejects replaced editor/card/state, malformed graphs and forward edges. Native WinUI, actual save/run, provider, network and model execution: NOT RUN.

Integration range base `ac9fb9f`.

## 2026-12-20 — Show verified historical runtime builds in measured text results

Linked Core shortlist with real held files and ledger: 59 passed; linked Desktop presentation and bounded reply parser: 352 passed. Added response-only backend/build with no paths, fingerprints or host identifiers. Native WinUI, sockets, deployed runtime, Windows, model execution and GPU: NOT RUN.

Integration range base `5fe4c40`.

## 2026-12-20 — Check exact staged update files without installing

Linked cache/staging and inert update transport: 94 passed versus 82 inherited baseline; exact desktop callback stand-in: 13 passed. Future installation still re-verifies and requires its separate explicit approval. Native Windows custody/UI, real certificates, UAC, actual MSI and signed installer lifecycle: NOT RUN.

Integration range base `aecbfdc`.

## 2026-12-20 — Keep exact text filename citations current after a verified move

Linked actual KnowledgeIndex and SQLite: 95 passed versus 90 unchanged baseline, with five expected new failures. The same bytes must be reobserved, user body text and independent sources stay unchanged, and a late failure rolls back FTS, trigram, header and file changes. Native Windows path custody and filesystem acceptance: NOT RUN.

Integration range base `aecbfdc`.

## 2026-12-20 — Distinguish text and Vision file footprints in the GGUF review

Source-linked fit and presentation checks: 368 passed. The renamed fixture combines 15,686,273,440-byte main weights with a 1,664,293,760-byte matched projector, exceeding a reported 16 GiB before caches and buffers. Discover labels browse estimates text-only. No authority, download, runtime or rank change. Native WinUI, actual GPU/multimodal model, and runtime/offload: NOT RUN.

Integration range base `a59ec8a`.

## 2026-12-20 — Preserve Ollama length without admitting incomplete proposals

Linked production parser, SSE pump and in-memory ASP.NET transport: 367 passed versus 364 on the unchanged exact base. The documented native done reason and upstream mapping are in https://github.com/ollama/ollama/blob/main/docs/openapi.yaml and https://github.com/ollama/ollama/blob/main/llm/llama_server.go. No real SDK, model process or Windows inference: NOT RUN.

Integration range base `01f96a2`.

## 2026-12-20 — Recover a completed storyboard clip after further chat

Linked production policy, SQLite, Core receipt and synthetic MP4 checks: 149 passed versus 146 at baseline. Ordinary generation stays tail-bound; no privacy, output retention or routing authority change. Native WinUI, Windows handle behavior, actual renderers and GPU: NOT RUN.

Integration range base `01f96a2`.

## 2026-12-20 — Require exact JavaScript module syntax for saved dependencies

Actual Acornima and SQLite linked checks: 133 passed; unchanged baseline passed 126 with seven new cases failing. Covers full, incremental and detached captured inputs. Native Windows, LSP and the 50,000-file benchmark: NOT RUN.

Integration range base `01f96a2`.

## 2026-12-20 — Record live publisher discovery and retain the prior handoff

Both exact public GGUF repository responses were accepted by the current discovery provider; the public 16-row GGUF Trending query independently contained both. No weights were downloaded; the official text weights and projector together exceed 16 GiB before cache or runtime overhead. Native Windows and RTX qualification: NOT RUN. The rolled prior handoff remains verbatim in its exact public ancestor; no second active plan was created.

Integration range base `01f96a2`.

## 2026-12-20 — Review retained owner changes for one named Corporate account

Final targeted ASP.NET/SQLite: 10 passed; Desktop callback/client: 13 passed; actual browser policy decisions: 12 passed. Linked regression preceding the final display-name and cancellation polish: 229 passed. No credential, account identifier or cross-account total is returned. Native Windows storage and real account use: NOT RUN.

Integration range base `9b82dcc`.

## 2026-12-20 — Open an exact finding in its saved diff

Exact source-linked callbacks, review and diff checks: 216 passed (181 inherited baseline cases). A stale pane, changed receipt and byte-identical result from a replacement Core cannot open the saved finding. Native WinUI, live Core sockets and actual editor or Git operations: NOT RUN.

Integration range base `34a7747`.

## 2026-12-20 — Bind the Discover Chat choice to exact owner intent

Exact linked Discover callback: 16 passed; durable owner-selection store: 43 passed. Existing non-text/split handoffs, AUTO authority and transfer settlement are unchanged. WinUI, sockets, child-held GGUF SHA-at-use and runtime on the reference PC: NOT RUN.

Integration range base `34a7747`.

## 2026-12-20 — Separate worker CUDA allocation from host VRAM

Linked C# production loss-pump, history, parser and chart checks: 32 passed; embedded Python worker checks: 6 passed. Actual PyTorch/CUDA/Unsloth/DDP execution, native WinUI and Windows performance: NOT RUN. The series is current tensor allocation in the worker, not device-wide, reserved or peak memory.

Integration range base `46af7b3`.

## 2026-12-20 — Review streaming cleanup from Playnite

Targeted streaming service/ASP.NET checks: 27 passed, including malformed body refusal and per-route request-limit metadata; Launcher callback checks: 19 passed; browser policy checks: 3 passed. Real Kestrel oversized-request enforcement, Windows, Playnite, Sunshine, HDR and controller acceptance: NOT RUN.

Integration range base `46af7b3`.

## 2026-12-20 — Keep runtime rollback on the exact reviewed Core

Actual extracted production Desktop callback/client replay passed 17/17 versus 5/17 on the original code; linked existing and added tests passed 54/54. A fresh exact same-Core managed component, installed logical selector and incumbent check precedes the single approved request. Retired, unsupported or ambiguous status does not fall back, retry, or claim a runtime is running; success needs typed acknowledgement and unique matching same-Core configured inventory. Existing maintenance serialization is not an atomic inventory compare-and-set and the selector does not attest file bytes. Actual native Windows/WinUI runtime rollback, download and signed installer lifecycle remain NOT RUN.

Integration range base `1f84292`.

## 2026-12-20 — Bind certified TypeScript index stages to exact captured AST evidence

Actual linked RepoIndex, ordinary V2, private SQLite staging and exact publication/manifest replays passed 76/76; 66 inherited original-path checks passed. The internal certified stage uses captured bytes only and checks the existing pinned compiler identity. Its separate receipt includes the actual normalized declarations, including verified empty results, and cannot be reserved, published or finalized from lexical evidence or an alternate worker/source/reply. Legacy lexical digest and schema are unchanged. No public endpoint, real compiler process installation/use, active project reads, native Windows, 50,000-file run or performance claim.

Integration range base `1f84292`.

## 2026-12-20 — Check the admitted training batch against visible CUDA capacity

Actual embedded Python worker replay passed 24/24 (14/14 inherited on the original code) and linked C# threshold and refusal-marker checks passed 20/20 (8/8 inherited). Exact configured CUDA devices are not reselected; process-visible total capacity is only a conservative tier input, not measured free VRAM. A single-process plan can only downshift while preserving effective batch; incompatible resume/KTO, invalid capacities or insufficient common DDP capacity refuse before model/dataset I/O. DDP never reshapes each rank; physical all-rank stop and topology are not attested. See [PyTorch CUDA device properties](https://docs.pytorch.org/docs/stable/generated/torch.cuda.get_device_properties.html). Actual Torch/Unsloth, model/data/checkpoint, Windows, hardware and DDP remain NOT RUN.

Integration range base `1f84292`.

## 2026-12-20 — Verify automatic Vision only on the already-running Standard model

Actual linked Vision service, private exact argv and owned binding, and Character caption handler replay passed 86/86 with controlled loopback/process fixtures and disposable files; the inherited exact baseline checks passed 5/5. Ordinary automatic helper and auto-caption use only the already-running exact Standard Vision model with verified model, projector, alias, port and current assignment. A missing or retired runtime yields guidance, no request and no invented caption. Whole response limits, exact choice, strict typed JSON and no raw errors are enforced. The existing direct Vision route is unchanged. Neutral fallback remains only inside an explicitly requested local training dataset, not represented as an observation. No new Start, Stop, temporary runtime restore, real sockets, inference, Windows, WinUI or training were exercised.

Integration range base `d588df4`.

## 2026-12-20 — Recover a displaced Corporate portable Chat choice

Actual linked ASP.NET owner routes and disposable selection/persistence replay passed 21/21, including the separately extracted actual atomic writer and manual lease. Exact Desktop callback/client replay passed 27/27, and unchanged Web browser policy replay passed 4/4. The owner-only action requires explicit confirmation, a positively unavailable pinned choice, the existing ordinary local marked starter and observed CPU package, and exact reread of the intended durable role change. Present but uncertain selections do not qualify. No generic reset, fallback call, network, import or model launch. Actual Windows package signatures, WinUI, inference and complete native acceptance remain NOT RUN.

Integration range base `d588df4`.

## 2026-12-20 — Review exact publisher bytes before Advanced Candidate transfer

Actual linked transfer/strict receipt and explicit card callback replays passed 108/108, with the matched original handler subset passing 61/79. An independent production consent dialog replay passed 5/5 versus 0/5 on the original path. It verifies the displayed revision, size and digest for permissive and custom terms, no send for invalid or declined review, no stale scope or changed Core/file use, and no resubmission after an admitted-but-unconfirmed response. The download remains explicit and no permissions or alternative deployment route are added. Actual native WinUI, downloads, socket and model activation remain NOT RUN.

Integration range base `d588df4`.

## 2026-12-20 — Bind competitive benchmark evidence to the exact synthetic input

Actual PowerShell runner transport and cell-gate fixtures passed 45/45 and 276/276 (original regression sets 34/34 and 270/270). The exact differential admitted matching, missing or different same-count input on the old proof; v15 admits only the matching scheduled digest from the prepared client request. Report output stores digests of public frozen synthetic prompt text, not user data, and does not attest bytes used by the provider or its rendered prompt. Fresh PowerShell 7.5.4 production Add-Type compiles; the original process failed on its explicit assembly references. PowerShell 7.3 is the existing .NET 7 async API floor. See [PowerShell 7.3](https://learn.microsoft.com/en-us/powershell/scripting/whats-new/what-s-new-in-powershell-73). No sockets, performance campaign, native Windows/GPU/provider or release runs.

Integration range base `186e555`.

## 2026-12-20 — Bind the managed context cache to the exact live launch

Actual linked production-entry, controlled credential/transport and response replay passed 29/29, versus 7/28 on the exact original path (28 comparable and one additional production-entry check). Same-port replacements or old in-flight responses cannot publish into a later refresh. Valid exact lookups reuse the cache with no second socket; misses independently attest their captured listener with its opaque credential witness. Range or malformed/mismatched lengths, model identity, duplicate fields and contradictory context values are unavailable. Existing Anthropic and Ollama paths remain unchanged. Actual Windows sockets, process ACLs, OS confinement and live inference remain NOT RUN.

Integration range base `2a06899`.

## 2026-12-20 — Review exact historical cold diagnostics after reopening

Actual linked private terminal store, held synthetic file, owner route and response replay passed 131/131: 89 inherited cases also pass on the original code and 42 are new. A retained terminal result requires a current exact publisher pin and bounded SHA/held-file revalidation, same reviewed Core and present scope. Tombstoned or purged, changed bytes/digest, corrupt, future or tied records cannot reappear. Only minimal historical data is projected; no timings, file paths, job controls, runtime proof, promotion or native performance. Actual Windows WinUI, sockets, real auth/runtime and physical acceptance remain NOT RUN.

Integration range base `9ff4bc1`.

## 2026-12-20 — Bind storyboard montage to the same reviewed Core and durable scene

Actual linked transport/header/body/optional-sync replays passed 55/55; actual linked SQLite selection and durability replays passed 61/61 versus 56/56 inherited on the original code. Silent and narrated requests use the same attested local Core. Exact whole response length, MP4 framing/tracks and digest are required. The Windows path stages a unique held file, no-clobber renames it, and on ordinary refused CAS attempts cleanup using only its owned handle. One durable local save occurs; existing opt-in sync waits for the handle to close, then rechecks bytes, current durable row, visit and peer. No general publication, rerender, or crash/distributed atomicity assertion. Native Windows handles, sockets, WinUI, FFmpeg execution, GPU rendering and actual sync remain NOT RUN.

Integration range base `0123285`.

## 2026-12-20 — Verify the exact private snapshot before automatic backup rollback

Actual linked BackupService and SQLite recovery replays passed 8/8 versus 7/8 on the original code. Publication, held verification and Settings reporting passed 49/49 on three consecutive runs. The exact compressed size and digest are captured during staging, then verified on the same open stream passed to rollback. Same-size switched or structurally valid alternate copies cannot be used. The existing no-overwrite publication is additionally serialized inside this Core only. This is not a cross-process or Windows atomicity claim. Native Windows sharing, ACLs and real user backups or restores remain NOT RUN.

Integration range base `212ebcc`.

## 2026-12-20 — Choose exact files for Simple saved model comparisons

Actual linked Simple Model Hub callback and exact review replay passed 46/46 versus 34/46 on the exact original path. Selection includes a candidate outside the original top two, preserving explicit order, current publisher pins and same attested Core through read and display. Empty, duplicate or superseded selection, changed catalogue or Core and retired views cannot publish stale results. The completed-run comparison remains bound to its one accepted job. No selection, launch, download, evaluation or AUTO authority is created by this read. Native WinUI, daemon/socket and model benchmark remain NOT RUN.

Integration range base `212ebcc`.

## 2026-12-20 — Require comparable per-repetition cache evidence before ranking candidates

Actual linked persisted candidate store, evaluator, shortlist and desktop formatter replays passed 161/161 versus 152/161 on the original code; bounded PowerShell observer fixtures passed 241/241. Explicit zero pairs and coherent equal positive reuse fractions remain comparable. Missing counts or positive denominators cannot establish parity, and a known mismatch stays a mismatch. Unknown cache evidence is an unmeasured refusal only: no winning speed, recommendation approval or actionable rerun. No inference, Windows physical performance, launch, download or AUTO authority was exercised.

Integration range base `806edc1`.

## 2026-12-20 — Keep the exact still across reviewed motion-only scene edits

Actual linked story handler and SQLite CAS replays passed 50/50; the exact original path passed 43/43 inherited cases with no whole-scene reuse API. Named and numbered edits keep only the exact prior owned PNG and unchanged character reference, including a reopened chat and another edit. Live/durable scope or file changes retire reuse; publication rechecks exact predecessors. Future scoped initial/retry video uses one bounded byte read and verifies the saved digest and complete PNG including chunk checksums and pixel bounds. Ordinary images and pinned/non-reused video retain their previous policy. Native Windows WinUI, rendering, CUDA, video and resident Diffusers remain NOT RUN.

Integration range base `d0e7f2f`.

## 2026-12-20 — Bind Document Search indexing to its exact reviewed registration

Actual linked ASP.NET, SQLite registry/index and owner admission passed 7/7. Exact Settings/Document Search callback and visit-scope replay passed 25/25 three successive times. A one-use current review binds the registered folder incarnation, restore generation and current job revision. Owner transport, current card and same Core are required, and older/replaced rows and scopes refuse; accepted work is not replayed. Explicit disabled-source maintenance does not enable Chat. No actual user files, native WinUI, loopback socket attestation, ONNX or Windows indexing was exercised.

Integration range base `d0e7f2f`.

## 2026-12-20 — Expose exact resident context through Ollama model status

Actual linked resident parser, scope and wire-row replays passed 42/42; the original regression pack passed 25/25, and the comparable new baseline passed 38/41. The single existing context observation requires exact current process, model path, matching reported alias when supplied, a valid bounded whole JSON response and consistent model-specific per-slot value. Incomplete optional proof leaves an otherwise admitted resident row without a number; contradictory model path retains the existing rejection. See [Ollama running models](https://docs.ollama.com/api/ps) and [llama.cpp server properties](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md#get-props-get-server-global-properties). Real client, runtime and Windows remain NOT RUN.

Integration range base `d0e7f2f`.

## 2026-12-20 — Bind Anthropic input counting to the verified resident model

Actual linked tokenizer and exact old/new handler replays passed 147/147 versus 145/147 on the original code. The old route could ask local-default and reject a different explicitly selected model at the wrong ceiling. The new route uses the exact assigned current single resident listener, keeps the structured payload, and requires bounded coherent props only from the same listener for a hard limit. Absent or stale proof gives an existing labelled estimate without any other model request or load. Malformed input remains rejected. See [Anthropic token counting](https://platform.claude.com/docs/en/build-with-claude/token-counting) and [llama.cpp server](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md). Local exact rendering is not hosted billing; actual client/runtime/WinUI and Windows remain NOT RUN.

Integration range base `8cf1d97`.

## 2026-12-20 — Recheck resources at actual automatic RAG repair admission

Actual linked SQLite, knowledge index and background recovery replay passed 22/22 versus 18/22 on the original code. Newly observed low or unreadable RAM, changed provider selection or Gaming during the resource check refuses the pending invocation and preserves exact stored data. Safe retry uses the same indexed passages; accepted earlier batch completion and manual/Stop/Gaming behavior remain as before. No actual ONNX provider, live Windows RAM, real files or WinUI was exercised.

Integration range base `9fa0726`.

## 2026-12-20 — Review exact hunks in verified saved diffs

Actual linked planner and source wiring replays passed 132/132, with 121 existing checks also passing on the original code. Exact selected-file headers and body counts are verified before bounded first/previous/next review, with old/new coordinates and explicit oversized records. Snapshot-bound controls reset on file, view, task or conversation change and cannot open the worktree or enable an effect. Only source-level wiring was exercised; native WinUI/FlaUI, editor integration, file Apply and rollback remain NOT RUN.

Integration range base `9fa0726`.

## 2026-12-20 — Keep command palette admission and selection in the current shell

Actual linked command-palette source, navigation catalog and controlled callback replay passed 40/40 versus 17/39 on the original code. The accelerator refuses an unavailable shell or competing modal without marking the key as handled; only the first eligible selection can run after close. Root, overlay, edition, workspace, profile and Chat revision constrain delivery; stale queued content and GamingOnly chat action are withheld. Other visible eligible commands remain. Windows WinUI, physical keyboard, focus and DPI remain NOT RUN.

Integration range base `dbe89b1`.

## 2026-12-20 — Verify exact offline split-asset recovery bytes

The actual PowerShell split/join disposable-file replay passed 22/22. Unchanged baseline failed because it removed another staging file. Unique staging uses exclusive creation, one-copy stream verification, flush and no-replace publication by default; an explicit Force only permits atomic replacement of a completely verified output. Existing conflicts and failed recovery preserve prior output. No change to signed-artifact policy or release authority. Linux filesystem fixtures only; Windows PowerShell 5.1/NTFS, actual signed packages, publishing and installation remain NOT RUN.

Integration range base `dbe89b1`.

## 2026-12-20 — Attest same-turn streamed Responses accounting

Actual linked gateway parser, SSE body and Responses encoder replay passed 34/34 versus 14/34 on the original code. Exact counts require same provider turn/model, terminal counts, coherent categories and a framed DONE; malformed, duplicate, hidden reasoning, tool or late frames cannot claim exact accounting. The bounded final boundary preserves ordinary finish/text behavior if evidence is missing. This changes neither Anthropic shape, buffered routing, tools, authority nor model selection. See [Chat Completions streaming usage](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create) and [Responses optional usage type](https://github.com/openai/openai-python/blob/main/src/openai/types/responses/response.py). Actual clients, native inference and Windows remain NOT RUN.

Integration range base `dbe89b1`.

## 2026-12-20 — Resolve verified direct JVM imports by package without exporting proof

Actual linked SQLite incremental, detached and copied-backup restore replays passed 77/77. The original code passed 56/65 comparable cases; twelve added path-policy cases are new. Exact scoped current file bytes and bounded per-pass in-memory observations distinguish same-leaf packages and revalidate same-size edits; opposing, incomplete and oversized evidence refuses. Optional warm proof reopens refuse offline, recalled, redirected and non-local paths before content I/O. Existing dependency records remain the only exported output; no new backup metadata, raw proof, schema or source excerpts. Observation is not atomic Windows file custody. Native Windows recall, compiler/LSP and 50,000-file performance remain NOT RUN.

Integration range base `5340f3e`.

## 2026-12-20 — Preserve and reuse exact verified MSI update staging

Actual linked discovery, version-acceptance and staging replays passed 82/82, using disposable files and a controlled transfer delegate. Equal versions with different payloads and different signed envelopes never share a final leaf. Reuse verifies exact existing signed size and digest through a held stream and requires EOF; an existing conflict is retained and refuses. A late successful competing placement is reused only after verification. Existing signed envelope and elevated helper trust remain unchanged; no real MSI, download, UAC, actual upgrade or Windows filesystem lifecycle was run.

Integration range base `92261b7`.

## 2026-12-20 — Rank Windows integrated Vulkan fit by real shared aperture

Actual linked normalized Core profile, first-model advice and desktop Onboarding fit replays passed 98/98 versus 95/98 on the original code. Reversed rows yield the same advice for the observed UMA cases; current RAM pressure caps usable shared memory. Unclassified inventory cannot outrank the admitted shared alternative, and incomplete or zero evidence cannot certify extra capacity. Recognized discrete and CUDA behavior are preserved, with no change to ordinal launch selection. Native Windows DXGI, GPU/eGPU, driver and real inference remain NOT RUN.

Integration range base `92261b7`.

## 2026-12-20 — Add throttled native Corporate synthetic acceptance

The linked managed regression replay passed 271/271 and the portable exact no-skip TRX proof replay passed 8/8; existing throttle tests passed. Four native test cases compile in the linked harness but are deliberately excluded there, so they remain NOT RUN. The new opt-in lane runs only the exact methods in fresh buckets using the shared throttle with at most two CPUs and one test thread, and requires pre-restored dependencies, a clean Release checkout, native Windows AMD64, non-elevated PowerShell and non-redirected fixed local NTFS temp. Missing optional offline or reparse support is explicitly BLOCKED (exit 3); available cases continue. The synthetic authority and file fixtures do not certify actual Windows package, WinUI, sockets, real accounts or full release acceptance.

Integration range base `b3f9173`.

## 2026-12-20 — Prepare a reviewed single challenger evaluation from the exact cohort

Actual linked desktop batch, scope and callback source replays passed 454/454. The software rechecks current exact file pins, workload, eligible evidence gap and prior accepted receipts before preparing one follow-up; the existing separate Run confirmation batches no other evaluation. The receipt is rechecked both before and after capability and an expired or stale result does not request a run. Reopening the saved result cannot replay preparation; duplicate job or quality invocation IDs are refused. An older advanced Chat source-contract test now uses the existing WithIntent handler anchor while preserving the original pre-dispatch expiry assertions. These are point-in-time same-Core checks, not a physical ledger lock. Native WinUI, actual evaluation, Windows hardware and AUTO promotion remain NOT RUN.

Integration range base `b3f9173`.

## 2026-12-20 — Check a fixed offline embedding asset for named Corporate operators

Actual linked ASP.NET, SQLite, fixed length fixture and Settings callback replays passed 271/271. The one-use reviewed action is bound to the exact live Operator, current installation, same Core and card, and prevents overlapping checks. The production Windows lane checks one fixed MiniLM file using fixed-drive ancestor leases and a no-reparse/no-recall handle, and reads only file length. There is no requested path, enumeration, runtime, network or write. The ordinary owner package check keeps its prior semantics. Native Windows handles, actual protected package and WinUI remain NOT RUN.

Integration range base `d8e91ae`.

## 2026-12-20 — Verify exact scope before shortlist rerun guidance

Actual linked measured-shortlist, file identity, ledger and controlled inference-proof replay passed 56/56 versus 50/56 on the original code. Stale host, adapter, same-size same-time altered file, replaced launch, updated ledger and replaced review now preserve NoWinner without actionable recovery metadata. Positive single challenger and shared-incumbent rerun hints remain stable. Existing held-read validation is reused, with no second hash, activation, download or AUTO authority. Real Windows/GPU/inference and native shortlist remain NOT RUN.

Integration range base `d8e91ae`.

## 2026-12-20 — Distinguish package-qualified Java and Kotlin symbols

Actual linked SQLite, full, detached and warm incremental index replays passed 52/52 versus 49/52 on the exact original path. Bounded lexical evidence distinguishes explicitly packaged direct Java/Kotlin declarations, binds their real physical line and retires an old package alias after change. Stored aliases are typed projection data, not imports or reverse tokens. Existing file IDs, general symbol IDs, owner links and JVM import topology remain intact. Native Windows, LSP/compiler and 50,000-file acceptance remain NOT RUN.

Integration range base `4bf0264`.

## 2026-12-20 — Jump to a source line in verified saved diffs

Actual linked saved diff replays passed 87/87 versus 80/87 on the original code; exact read-only UI callbacks passed 10/10 using lightweight controls. The review requires one selected file and an exact old or new coordinate, invalidates the displayed result on selection or visit changes, and reads only the verified in-memory snapshot. No worktree read, Git operation or Apply permission was introduced. Native Windows WinUI and a real project review remain NOT RUN.

Integration range base `4bf0264`.

## 2026-12-20 — Show own security history to named Corporate operators

Actual linked real SQLite, owner-route regressions and Settings callback replays passed 259/259. The named Operator's exact role and generation precede any audit payload opening on this lane. Only that account's safe event labels and UTC times within the bounded retained window are returned. The audit is explicitly not complete, and corruption remains unavailable. Viewer, bare owner transport, stale roles, other accounts and replaced Core/card cannot obtain this projection; the existing full owner audit route is unchanged. No native Windows WinUI, physical ACL/DPAPI, or real account data was used.

Integration range base `8b619b2`.

## 2026-12-20 — Index C++ inline implementation files

Actual linked SQLite, full and incremental index replay passed 14/14 versus 10/14 on the original code. Exact template and inline file additions, same importer identity, nested-to-root includes, declaration line edits, fresh rebuild parity and deletions were verified for the three allowed suffixes. The legacy and current index otherwise preserve existing guarded topology behavior; no expanded extensionless guesses, automated test command discovery or generic .inc indexing. Native Windows, compiler/LSP and the 50,000-file performance campaign remain NOT RUN.

Integration range base `8b619b2`.

## 2026-12-20 — Expose exact Ollama prompt and decode durations

Actual linked managed runtime translator, chat/generate route and SSE pump replay passed 177/177 versus 164/177 on the original code. Buffered sole STOP or framed streamed STOP with same-turn final usage can report canonical nonnegative llama.cpp durations, distinguishing zero from missing. Late or detached timing, multiple post-STOP usage frames and wrong-turn or overflowing fields suppress durations without suppressing valid reply text. Model selection, runtime launch and counting policies are unchanged. See [Ollama Chat](https://docs.ollama.com/api/chat), [Ollama Generate](https://docs.ollama.com/api/generate) and [llama.cpp server timing](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/server-task.cpp#L2979-L3090). Stock clients, actual llama inference, native benchmark and Windows remain NOT RUN.

Integration range base `8b619b2`.

## 2026-12-20 — Refuse incompatible Wan 14B conditioning modes

Actual linked media family detector and registry replays passed 19/19 versus 8/19 on the original code, including real synthetic GGUF headers. Long-form input modes and already-recognized abbreviations cannot silently dispatch as the existing Wan text-to-video family. Explicit publisher pipeline metadata can narrow admission, not enable unsupported execution. Existing Wan 5B TI2V, Wan 14B T2V and LTX positive controls pass. No model or runtime download, Windows WinUI, native media, GPU or resident release qualification was run.

Integration range base `21188cf`.

## 2026-12-20 — Confirm own named Corporate access

Actual linked owner routes, protected SQLite and Settings callback replays passed 243/243. Viewer and Operator can inspect only their own current safe local account name and role, only through the same attested Core with an active named session. Revoked or replaced accounts, retired cards and wrong peers cannot publish an identity; no account selector or downgrade to owner-only access is available. Ordinary owner administration and paired roles are unchanged. This verifies one dedicated read only; permission integration with other product operations and native Windows remain NOT RUN.

Integration range base `21188cf`.

## 2026-12-20 — Fence reviewed Standard candidate loading and recovery

Exact file and launch source-linked replays passed 23/23, and the actual linked pending store and transition replay passed 22/22. Windows FILE_ID_INFO compares the complete volume and 128-bit identifier for the retained and newly opened handles, with no legacy fallback. It is not a child-side file receipt. Early refusal, a changed reviewed policy or a late owner replacement no longer authorizes overwriting another runtime; an actual failed owned challenger can still restore the prior one where authorized. No new AUTO grant, download, ordinary or Corporate route behavior. See [Windows file identity semantics](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_info). Actual native Win32 locks, PID/child/model identity, real model inference and Windows acceptance remain NOT RUN.

Integration range base `21188cf`.

## 2026-12-20 — Stream exact completed storyboard clips

Product-linked framing, real file journal and owner endpoint replays passed 30/30, with a second 96/96 SQLite, history and FFmpeg fixture pack. The bounded owner transfer verifies the exact body, refuses a redirect, corrupt or partial result, canceled copy or changed peer, and cannot commit after a competing saved scene change. The normal route no longer buffers an eligible exact MP4 as Base64, while retention is charged as before. Existing legitimate inline results and ordinary, pinned and private routes retain their policy. Native Windows WinUI, sockets, live media rendering, CUDA, and resident Diffusers video remain NOT RUN.

Integration range base `5901ff8`.

## 2026-12-20 — Sign in to a reviewed named Corporate account

Actual linked owner-route, no-store middleware, protected SQLite and Settings callback replays passed 223/223. The card requests a no-secret typed capability on the same attested Core before showing the masked password. The stable review selection, installation and registry revision must match the exact enabled account through admission. A stale selection or unavailable Core cannot establish access. Per-card capabilities are ephemeral; status revalidates the exact current account generation, and sign-out cannot spend an unrelated or superseding handle. Ordinary owner operations and paired permissions remain unchanged. Actual Windows WinUI, loopback attestation, DPAPI/ACL, backup and named access at protected operation boundaries remain NOT RUN.

Integration range base `5901ff8`.

## 2026-12-20 — Stage protected named Corporate human sessions

Actual linked named-account, vault and owner-route regression replay passed 198/198 using isolated SQLite data and the standard Identity hasher. Tests cover disabled and revoked accounts, generation changes after role change or recovery, restart, expiry, bounded capacity, logout and concurrent verification. Session handles are in-process references, not wire or persisted credentials; the transport desktop owner is required but cannot substitute for the named credential. This is snapshot admission, not durable-operation enforcement. No HTTP, DI, Settings, startup, paired-device or backup boundary was changed. Native Windows, UI sign-in and operation enforcement remain NOT RUN.

Integration range base `316aadd`.

## 2026-12-20 — Continue scoped Ollama reasoning chats over streaming

Actual linked native AnswerAsync translator and existing SSE framing/pump replay passed 165/165, versus 135/137 comparable cases on the exact original path (both default and explicit streaming continuation previously refused). The fixture uses the first Ollama NDJSON result as the next official-style assistant history. The new mode uses only the existing current socket-attested managed text launch with reasoning preservation; it does not start, swap, or select a generic provider. Exact alias and turn ID, current scope, bounded UTF-8 SSE, supported finish and framed DONE must agree before signaling success. Prior unsupported tool, vision, pool, external and AUTO behavior is unchanged. See [official Go SDK types](https://github.com/ollama/ollama/blob/main/api/types.go) and [Ollama streamed thinking](https://docs.ollama.com/capabilities/thinking#stream-the-reasoning-trace). This used inert transport: stock SDK, actual local inference, Windows sockets and runtime acceptance remain NOT RUN.

Integration range base `0eb2c5f`.

## 2026-12-20 — Recover reviewed Corporate local account credentials

Actual linked ASP.NET owner routes, existing private SQLite vault and exact Settings callback replay passed 190/190. Synthetic verification confirmed the prior credential no longer matches and the replacement uses the existing Identity verifier. The existing enabled/disabled state and role are preserved; the account generation and one sealed owner audit event update together. Denied, stale, replayed and retired requests leave the vault unchanged. Masked confirmation fields are cleared before send and private secret/verifier material does not appear in the tested proposal, response, ordinary settings, account projection, route audit or framework logs. No login, session activation or paired role change. Real Windows WinUI, attested socket, DPAPI/ACL, access enforcement, full backup/restore and real account sessions remain NOT RUN.

Integration range base `0eb2c5f`.

## 2026-12-20 — Prove final cold and incremental semantic index parity

Actual linked six-language index, official Acornima and Roslyn, SQLite manifest and natural graph parity passed 29/29 versus 23/23 previously existing cases. The small fixture verifies byte-length-preserving edits, file addition and deletion, new declaration and retired absence, and detects same-count dependency or line drift. PowerShell exact-run proof passed 88/88 versus 82/82 original. Current v4 produces a separate sequential fresh index after increment and no-op on identical final input, compares all manifest and graph/topology rows and 25 complete ordered query/line results, and refuses earlier or incomplete receipts. Keep the existing throttled command; no two heavy suites together. The local fixture did not use pinned external TypeScript/Python workers. Actual 50,000-file run, native Windows, external workers, native LSP and competitor benchmark remain NOT RUN. No performance gain is asserted.

Integration range base `3afa3d8`.

## 2026-12-20 — Bind native 4B idle acceptance to the exact process and adapter

Actual managed idle/coordinator replays passed 100/100 versus 95/95 original comparable cases. The native watcher fixture passed 149 checks versus 137 original, and shared shortlist attestation regression passed 239/239. Only an explicit desktop-owner observation exposes the cycle-scoped PID and creation receipt; ordinary status does not probe or expose it. The existing watcher uses native connected-socket ownership, a separately retained query-only exact process handle with positive exit wait, and before/after metrics for one explicit NVIDIA UUID. The owner command is `pwsh -NoProfile -File tools/validation-runs/watch-media-assistant-idle.ps1 -ConfiguredForTest -BootstrapPath $bootstrap -CoreExecutable $server -AssistantExecutable $llama -GpuUuid $gpuUuid`, optionally `-TwoImageJobs`, followed by the operator's ordinary local image job after ARMED. Metrics are of the selected whole adapter, not per-process memory. Linux exits NOT RUN before input, driver or Core check. No launch, stop, model or Gaming behavior was changed. Actual Windows peer/process/VRAM, subsequent Chat reacquisition and GPU remain NOT RUN.

Integration range base `3afa3d8`.

## 2026-12-20 — Review and apply named Corporate account access

Actual linked in-process owner route, sealed reopened SQLite and exact Settings callback replay passed 177/177. Role, enabled status and independent session-generation revocation use the exact account and registry snapshot; stale A-to-B-to-A list state, denied actors, cancellation, concurrent busy, changed owner/profile and duplicate or expired actions do not overwrite newer state. No account IDs or generations leave the reviewed transport; witnessed output names/roles stay restricted and no actions are offered for withheld names. This does not enable sign-in, alter paired-device roles or enforce actual human sessions. Native WinUI, Windows peer attestation, provisioning, DPAPI/ACL and real users/sessions remain NOT RUN.

Integration range base `3afa3d8`.

## 2026-12-20 — Guide native storyboard recovery and verify decoded scene order

The new Python guided Windows acceptance runner passed 11/11 offline cases, including real local Linux FFmpeg/ffprobe composite positives and wrong original-job, swapped decoded image/sound and missing-silence refusals. The existing independent range-edit checker passed a further 8/8. The owner command in the validation README hashes reviewed binaries, creates a new local synthetic fixture and instructs the operator to recover the exact preexisting job after closing and reopening Chat, without starting PaRuX or altering its journals. Its independent decoder verifies output order and narration; operator observations are not inferred from that test. Unsupported or noninteractive platforms report NOT RUN before I/O. Native WinUI, running Core close/reopen, managed encoder, GPU and actual character continuity remain NOT RUN.

Integration range base `438a346`.

## 2026-12-20 — Exercise the installed candidate file check with the Windows acceptance tool

The expanded PowerShell acceptance harness passed 239 offline checks versus 126 on the exact original path before adding file-check coverage. The production attestation adapter compiled and synthetic fixed-request, bounded response and peer-retirement checks passed without sockets or credentials. On the native reference PC: `pwsh -NoProfile -File tools/validation-runs/check-reviewed-shortlist.ps1 -CheckExistingCandidateFile -BootstrapPath $bootstrap -CoreExecutable $server -CandidateKey $candidate -ManagedFileName $file -PublisherSha256 $sha -PublisherSizeBytes $bytes -ExpectFile Matched`. An already-reviewed mismatch or unavailable case can be recorded explicitly; refusal is not byte proof. On Linux the direct CLI returns exit 2 with all gates NOT RUN before any Core read. Real Windows transport, WinUI, GPU and runtime-held file/SHA-at-Use remain NOT RUN.

Integration range base `438a346`.

## 2026-12-20 — Enroll reviewed disabled Corporate local accounts

Actual linked in-process owner route, SQLite, existing Desktop Owner gate, captured framework audit output and exact inert Settings handlers passed 159/159. The two request shapes keep the normalized name and role separate from the password, which is only sent after private masked confirmation on the same attested Core; that confirmation does not enable the account or grant a session. Denied transports, stale or concurrent review, expired/replayed requests and cancellation before the SQLite commit do not create an account. Reopening confirms one disabled account and one sealed owner audit event, not a generic HTTP event. Synthetic verifier, credential and identity fields did not appear in the response, ordinary settings, account projection or tested logs. Native WinUI, Windows peer attestation, DPAPI, ACL, physical provisioning, login and real human sessions remain NOT RUN.

Integration range base `438a346`.

## 2026-12-20 — Fence reviewed Chat choice with durable owner intent

Actual persisted preference and restore helper replay passed 43/43 (30/30 pre-existing cases also passed on the exact original path). A fresh exact-source linked App client replay passed 10/10 controlled workflow cases and 27/27 HTTP framing/schema cases. Each explicit Core owner write renews intent even if the value is unchanged. The reviewed comparison requires coherent generations in the existing atomic routing sidecar and restore-authoritative mirror, a same-process epoch and the same attested Core before consent and after save. Portable restore and rollback rotate the epoch and do not resurrect an archive generation. Retired, divergent or older state never falls back to the legacy write path. Both new UI receipt reads require whole bounded HTTP 200 without ambiguous JSON/framing. The saved choice remains metadata, not permission to load or proof of the runtime's file. Existing AUTO policies were not enabled. Actual Windows WinUI and TCP attestation, complete ZIP backup/restore, runtime held-file custody, model load and GPU remain NOT RUN.

Integration range base `e98d51d`.

## 2026-12-20 — Guide native paired Incognito acceptance without retaining content

The new Python guided runner and existing assessor and archive inspector passed 34/34 in offline fixture replay; the 20 pre-existing tests also passed on the exact original path. The runner hashes the reviewed local Windows client, Android APK and Core, requires operator confirmation of the installed pair, and records only build digests plus the existing v3 outcomes, never conversation text or synthetic markers. A failed ordinary control blocks absence credit but does not suppress observed private exposure. The optional synthetic ZIP read requires independent confirmation and reuses the bounded inspector. On Linux direct invocation was NOT RUN before input or artifact reads. No app, network, pairing, credentials or real history are accessed by automation. Native Windows path and physical Android/Windows sync, restart and backup/export remain NOT RUN.

Integration range base `b6d28d0`.

## 2026-12-20 — Confirm protected Corporate account setup in Settings

Actual linked in-process owner route, protected fixture roots, sealed SQLite transactions, archive regressions and exact Settings consent replay passed 135/135. Explicit independent owner confirmations publish the installation identity then initialize an empty vault on the same attested Core, with bounded single-use review and no path, password, login, account writes, permission changes outside staged state or retries. Denied, changed, expired and replayed requests and cancellation before final moves did not publish. Existing account and archive boundaries remained intact; the empty audit does not invent an account or event. Native WinUI, peer attestation, Windows DPAPI/ACL, physical provisioning and account sessions remain NOT RUN.

Integration range base `b6d28d0`.

## 2026-12-20 — Recover an exact completed storyboard clip after interruption

Actual linked in-process owner route, strict raw transport framing, exact peer retirement, reopened SQLite and persisted Core journal, held MP4 inspection and Story guard replay passed 96/96. Three composite Linux FFmpeg fixtures verify that an existing completed scoped job can supply the exact saved scene clip followed by reordered silent/narrated exports; a competing durable update or changed journal witness blocks adoption. The explicit current-chat action checks the same saved still, clip scope, revision and job; Core is already running and connected-socket attestation is mandatory before the owner token is used. It neither restarts work nor probes arbitrary jobs. Physical Windows TCP ownership, WinUI, model/character rendering, GPU and managed codec/runtime remain NOT RUN.

Integration range base `a32a087`.

## 2026-12-20 — Add read-only Standard candidate file integrity check

Actual linked persisted catalogue, publisher provenance, held local-file read, desktop-only route and strict response parser passed 39/39. Offline fixtures cover match, same-size modification, scope, managed path and lane, exact successful JSON HTTP 200 framing and wrong lengths/ranges, no inference or sockets. Gaming, busy and timeout do not certify evidence; the read is explicitly scoped to one current card and the same attested Core. It creates no download, selection, runtime receipt or AUTO authority and is not accepted as proof of which file a runtime opens. The control and route were absent on the exact original path. Native WinUI, Windows attestation and loader/file custody, explicit same-value intent supersession, live publisher and GPU remain NOT RUN.

Integration range base `a32a087`.

## 2026-12-20 — Show reviewed named local accounts in Corporate Settings

Actual linked Corporate registry/vault, in-process ASP.NET owner route, strict display-only projection and exact Settings handler replay passed 87/87 (62 existing cases plus the new route, wire and visit cases). An explicit owner-only read checks the running attested Core, local Corporate state and current Settings visit before display; browser, paired, API key, remote and non-Corporate sessions do not read account storage. The UI shows only permitted names, saved roles/status and setup state. No IDs, enrollment, credentials, login, account writes, Core startup or fallback. The route was absent on the original production path. Native peer attestation, WinUI readability, Windows DPAPI/ACL and human sessions remain NOT RUN.

Integration range base `a32a087`.

## 2026-12-20 — Bind staged Corporate accounts to their local installation

Actual linked stable package resolution, sealed machine-local anchor, SQLite, existing Desktop Owner predicate, ZIP admission and actual export writer helpers passed 95/95. On the exact original backup paths alongside the new bootstrap test side, 87/95 passed. Reviewed setup leaves an existing anchor intact, uses an independently protected stable ID, does not call lazy data-root setup or auto-initialize accounts, and coordinates first lock creation with explicit owner and SYSTEM Windows ACLs. Existing lock and unprotected or changed scope fail closed. Internal owner account metadata readback requires the exact local identity. Exact private anchor and vault members are refused by writer, HTTP ZIP admission and direct restore; unrelated similarly named old members remain compatible. Native DPAPI/ACL, full end-to-end backup/export/restore, exposed owner UI/routes, human login and actual session enforcement remain open. No default activation or change to device/session authority.

Integration range base `9884b97`.

## 2026-12-20 — Bind storyboard montage to the current durable selection

Actual linked manifest, scope, narration and SQLite history passed 59/59. The exact original replay passed 52/55 comparable tests (two expected older-clip fallback failures and one stale narrated source assertion, now anchored to the actual durable writer). Joint fixtures staged two manually produced synthetic clips through the real writer, reopened SQLite and the local Core media journal, reordered scenes, and used actual Linux FFmpeg/ffprobe and decoded video/PCM to verify order and narration. A later unconfirmed attempt refuses older-clip fallback; a competing durable save prevents attaching the montage. Existing conversation attribution is preserved. No automatic recovery or job restart occurs. Native Windows managed encoder, WinUI, actual GPU/render and model continuity remain NOT RUN.

Integration range base `9884b97`.

## 2026-12-20 — Add opt-in attested Windows shortlist acceptance check

The new acceptance command's actual PowerShell fixture passed 126 checks with inert peer callbacks and HTTP envelopes; the bridge compiled the existing production connected-socket ownership source, without making a socket. On the non-native host a direct prerequisite run returned exit 2 and left all nine gates NOT RUN. On the reference PC, provide already reviewed local values: `pwsh -NoProfile -File tools/validation-runs/check-reviewed-shortlist.ps1 -ReviewExistingEvidence -BootstrapPath $bootstrap -CoreExecutable $server -CandidateKey $candidate -ManagedFileName $file -PublisherSha256 $sha -PublisherSizeBytes $bytes -ExpectedReferenceKey $incumbent -Expect ReviewOnly`. For a known refusal use `-Expect NoWinner -ExpectedNoWinnerReason quality_insufficient_runs`; add `-Trending` only for an already-current reviewed Trending selection. Exit 0 verifies only the requested read outcome, exit 1 is failure or different outcome, and exit 2 is NOT RUN. A rowless refusal does not bind or measure the incumbent. No bootstrap, credential, path, arbitrary receipt or response body is printed. The one scoped route requires existing exact native peer ownership and same bootstrap; no service start, downloads, inference, adoption or AUTO. Native attestation, environment, GPU, Windows UI and candidate Use custody remain NOT RUN.

Integration range base `9884b97`.

## 2026-12-20 — Stage protected Corporate local account lifecycle

Actual linked Corporate registry, staged vault, SQLite, existing Desktop Owner predicate and standard Identity password verification passed 62/62 in disposable Linux state (38 existing cases also passed on the exact original path, which had no vault). Fixtures cover disabled enrollment, reopen, reviewed role/status, revocation generation and credential reset, transactional failure and competing writers, refusal before publication, and revocation after bounded audit rotation with explicit discarded counts. The staged production factory requires Windows Corporate mode, trusted installation identity and a verified private directory; no route, UI or default activation was added. Registry reads check retained audit geometry; audit review validates the selected sealed records. Native Windows DPAPI/ACL, trusted installation bootstrap, backup exclusion, human login and actual session enforcement remain open; no independent same-user rollback anchor or full Corporate acceptance is claimed.

Integration range base `60df6cd`.

## 2026-12-20 — Bind single-scene animation to the tracked storyboard clip

Actual linked same-chat scene projection, exact dispatch source checks, staged file and SQLite repository compare-and-save passed 55/55; the exact original production path passed 37/39 comparable cases with two targeted routing failures (16 additional cases depend on the new proof contract). The explicit single-scene command now uses the saved still and motion and the same managed clip receipt and publication gate as the batch route. A competing retained revision refuses publication and removes only the owned staged test file. Ordinary video and standalone pinned-image routing are preserved. Live Core, WinUI, GPU, actual media jobs, visual continuity and resident Diffusers video remain NOT RUN.

Integration range base `60df6cd`.

## 2026-12-20 — Report evidence gaps for both reviewed shortlist challengers

Actual Core shortlist and extracted evidence service methods with persisted ledger, catalogue and provenance plus managed-file reads passed 49/49 versus 45/49 on the exact original path and inert launch fixture. The linked Simple Trending cohort and report passed 432/432. Both exact reviewed pairs must support recovery before showing combined guidance; a fixed refusal wins over missing evidence. Results bind the exact current workload, pins, scope and receipt age. One explicit reread cannot start an evaluation or adopt a model, and legacy single-pair guidance remains supported. Native Windows, live publishers, model startup and inference remain NOT RUN.

Integration range base `60df6cd`.

## 2026-12-20 — Expose settled image selections in the crop review

Exact crop selection/status callbacks with inert UI, actual linked crop geometry and wiring checks passed 77/77 versus 66/77 on the exact original path. Existing copy/cover explanations remain visible; a separate localized status reports the settled bounds or outline and requests a polite UI Automation update only while current. No extra event is requested for routine drag samples or repeated status, and a lasso limit notice remains through release. See [Microsoft live-change accessibility guidance](https://learn.microsoft.com/en-us/accessibility-tools-docs/items/uwpxaml/text_livesetting). Native WinUI, screen readers/DPI and actual image saves remain NOT RUN.

Integration range base `dba3716`.

## 2026-12-20 — Accept official Go zero-value selectors for Ollama Show

Actual linked ASP.NET Show response, model-catalog, configured details and projector/capability replay passed 52/52 versus 46/52 on the exact original path. Both full official Go ShowRequest shapes resolve their single nonempty selector, while duplicate, whitespace-only, null and conflicting selectors remain invalid and unadvertised or ambiguous catalog matches remain 404. See the [official Go request schema](https://github.com/ollama/ollama/blob/main/api/types.go#L3635-L3655). Other Show controls and Generate are unchanged. SDK network, actual Ollama, inference and Windows remain NOT RUN.

Integration range base `dba3716`.

## 2026-12-20 — Require whole framed llama tokenizer count replies

Actual linked RuntimeTokenCounter, local port projection, rendered reuse and three focused xUnit suites passed 108/108 versus 95/108 on the exact original production baseline. Five previously accepted planning cases could create an exact cache entry and eight rendered cases could report an exact final prompt count despite contradictory framing. Both routes require whole bounded transport; verified unadvertised-length bodies and existing charset handling, estimates and cancellation remain supported. No live process, model, provider or Windows run.

Base `d4bad20`.

## 2026-12-20 — Keep Playnite return polling passive when Core stops

Actual linked passive transport and established return decisions/wiring passed 93/93 versus 86/93 on the exact original production path. The background return watch no longer starts or recovers Core just to check that Playnite exited. A bounded read from the already authenticated running Core still uses the existing launcher epoch; rejected observations cannot confirm closure. Explicit mode Switch keeps its existing live read; support cleanup, TV launch and controller paths are unchanged. The two host-specific reviewed Switch fixture rows were not part of this harness. Actual Core or Playnite processes, focus, TV, controller and Windows remain NOT RUN.

Base `52b8230`.

## 2026-12-20 — Redo a calculated mark change in the current video review

Actual linked range, visit and media cancellation policy and exact callback replay with inert controls passed 358/358. The exact original production baseline passed 347/356 comparable cases, including nine expected behavioral failures; two new policy/wiring checks require the updated contract. Undo and redo retain the exact typed pair and timeline; direct edits, a new change, restoring a kept pair and retired or failed views clear the alternate. Focus handoff is confined to the current loaded enabled control. No media dispatch or copy is created; actual WinUI and focus, decoding, playback and export remain NOT RUN.

Base `18a3d6c`.

## 2026-12-20 — Validate backup export directory framing before saving

Actual .NET ZipArchive output and linked Desktop export receipt/transport passed 37/37 versus 29/37 on the exact original path. Both buffered bytes and the held private file stage now require consistent single-disk directory bounds and counts plus the first central directory signature, with tested maximum archive comments and the ZIP64 count boundary. Reads are bounded to the archive envelope, with no inflation or archive entry enumeration. This is not CRC, content or restore validation. Live Core, owner data, actual backup restore and Windows remain NOT RUN.

Base `258e077`.

## 2026-12-20 — Validate reference benchmark delta shapes before crediting evidence

Actual PowerShell reference SSE/accounting replay passed 121/121 versus 111/121 on the exact original production baseline; neighboring production competitive cell and winner gates passed 270/270. Non-object deltas, malformed reasoning and falsey malformed tool fields can no longer qualify exact comparative evidence. Shape-correct empty tool placeholders and otherwise valid visible text remain intact. No providers, inference, reference-device timing or Windows performance comparisons were run.

Base `496558c`.

## 2026-12-20 — Keep draft removal controls on the current editor visit

Actual linked WorkflowStepEditor, graph regression and exact removal/dependency/undo callback replay passed 44/44 versus 36/44 on the exact original production baseline. Retired controls can no longer remove or restore a draft step or focus an old dependency. Existing live controls retain the same edit and undo behavior, and no workflow save, queue, run or permission is introduced. Native WinUI and live workflow execution remain NOT RUN.

Base `884c4cb`.

## 2026-12-20 — Navigate direct Rust macro definitions from saved symbols

Actual linked Rust projection, incremental SQLite/Graph and saved-reader replay passed 76/76 versus 72/76 on the exact original production baseline. Supported macro_rules headers now provide a saved exact source location, without expanding macros, changing earlier declaration/file IDs or matching nested/comment/string examples. Rust-only epoch backfills unchanged Rust files, then reindexes moved/removed macro locations without disturbing other languages or owner links. A synthetic macro-free Linux extractor replay over 144 files and 33,408 lines reproduced all 7,200 rows. In six serial matched pairs the process-median p50 was 37.569 to 37.410 ms and p95 was 58.309 to 64.057 ms, with overlapping ranges and mixed tail results across trials; managed allocation increased by 5,760 bytes per corpus (+0.113%). No performance gain is claimed. Compiler/LSP, WinUI/Windows and the cross-language 50,000-file benchmark remain NOT RUN.

Base `bc21af1`.

## 2026-12-20 — Keep STL camera input on the current viewport

Exact STL pointer callbacks with inert controls, production-linked geometry and scoped source checks passed 60/60 versus 46/60 on the original baseline. Closed, unloaded, stale and already-handled input no longer alters a preview. Moving a pointer after its matching drag is retired releases capture without advancing camera state; the wheel no longer changes framing mid-drag. Active rotation, panning, measurements, picking and anchored zoom remain available. Native WinUI, physical input and printing remain NOT RUN.

Base `0b95db8`.

## 2026-12-20 — Withhold Simple discovery highlight under observed memory pressure

Actual linked ModelDiscoverPolicy, hardware fit and scoped xUnit passed 322/322 versus 318/322 on the exact original production baseline. A current known shortfall prevents the prominent download review from contradicting the same card's observed GPU/RAM fit warning. The replay covers exact freshness boundaries and synthetic adapter-bound AMD and Intel profiles through the actual estimator, while preserving manual review, installed advice and authorization. Native WinUI, actual GPU telemetry, downloads and model loading remain NOT RUN.

Base `426e29a`.

## 2026-12-20 — Reuse SQLite statements for ranked document hydration

Actual linked SQLite/FTS, retrieval and cancellation replay passed 24/24 on both variants; the separate opt-in replay passed 6/6 on each and produced five identical full-record digests. Cancellation during the second hydration left no partial result or WAL-blocking reader. Eight alternating process pairs on one Debian x86-64 host with .NET 10.0.302 and the same store (3,000 synthetic files, 30,000 chunks) gave 64 warm samples per variant/workload. Scoped exact search at 50 hits improved p50/p95 from 60.005/87.323 ms to 24.032/31.770 ms and managed allocations from 935,896 to 546,192 bytes per query. All five workloads had identical serialized hits, including citations, scores and order; allocation savings ranged from 33–44%. Run the opt-in KnowledgeFtsHydrationTests with PARUX_BENCH_RAG_FTS=1 and DOTNET_TieredCompilation=0 on both revisions and compare the emitted proof and sample lines. This is a PaRuX-before/after synthetic result, not a competitor or Windows claim. Native Windows/WinUI, ONNX and matched competitor performance remain NOT RUN.

Base `7105782`.

## 2026-12-20 — Exercise complete and invalid split-GGUF rosters

Actual linked Onboarding, Model Hub Start and split-roster regression replay passed 311/311. The initial wider replay with the former fixture passed 308/310: its supposed valid split used unnumbered file names. The corrected fixture verifies both numbered positive controls and includes a separate unnumbered negative case with matching byte and hash metadata. The same 311 checks also passed on the original production sources with this fixture, confirming no production guard was relaxed. Two existing CS8602 warnings in neighboring Onboarding tests remain. Live publisher, split acquisition, runtime and WinUI remain NOT RUN.

Base `f0fcf10`.

## 2026-12-20 — Require whole attested Corporate audit evidence

Actual linked audit body parser, projection and view wiring passed 42/42 versus 32/42 on the exact original path. Corporate attested HTTP 200 audit reads require a whole JSON envelope without a Content-Range and reject an ambiguous or mismatched declared length before certifying evidence; latest, older and exact-entry use the same check. Existing audit access denials, same-Core/cursor fences and unbound legacy reads remain unchanged. Live Core attestation, actual audit records, WinUI and Windows remain NOT RUN.

Base `1614f3e`.

## 2026-12-20 — Find saved storyboard scenes by partial title in normal Chat

Actual linked bilingual text/storyboard parser, projection and dispatch source checks passed 164/164; on the exact original production baseline 152/157 comparable cases passed (five expected failures; seven additional cases require the new projection). Search is read-only and bound to the exact saved board in the current chat; titles preserve spelling and current positions. There is no new fixed control, media read, persistent search result or generation. Live history, native WinUI, inference and media remain NOT RUN.

Base `e591b8f`.

## 2026-12-20 — Recheck discovery age before explaining starter refusal

Actual linked recommendation presenter and source contracts passed 92/92 versus 87/92 on the exact original production baseline. Empty Chat and Onboarding reuse the inclusive 24-hour UTC discovery predicate before telling the user which constraint ruled out the cohort. Stale or invalid observations instead offer the existing metadata refresh guidance; installed advice, admissions, consent, downloads and AUTO are unchanged. Native WinUI, Hugging Face calls and hardware inference remain NOT RUN.

Base `ee90f75`.

## 2026-12-20 — Withhold legacy TV status on unbound active endpoints

Actual linked Launcher TV observations passed 34/34 versus 32/34 on the exact original implementation. The prior Launcher reported connected or absent despite an unbound active endpoint. The revised path withholds the status and mode detail on that topology, while identifiable companions and inactive rows retain normal results. No native Windows, physical display, Playnite or automatic launch was exercised.

Base `094dfee`.

## 2026-12-20 — Index package-level generic Go function declarations

Actual linked Go declaration indexing, semantic projection and SQLite graph passed 21/21 versus 19/21 on the exact original production baseline. Supported generic function headers, including multiline constraints, now retain their physical declaration lines; malformed or opaque examples do not become locations. The Go-only projection backfills unchanged sources while preserving existing file and ordinary symbol rows. No native Go compiler, LSP, Windows or performance run.

Base `06a2b6f`.

## 2026-12-20 — Bound media-to-text VRAM settlement by one deadline

Actual linked GPU settle waiter and NVIDIA probe plus scoped xUnit passed 16/16 versus 13/16 on the exact original baseline. The original exceeded the wait budget for a stalled first or second sample and began sampling even with no budget. The revised path preserves timely readings and owner cancellation without allowing late observations to certify settlement. Inert samplers only; no NVIDIA process, real VRAM, media transition or native Windows run.

Base `7d3b4b2`.

## 2026-12-20 — Keep the UTC audit filter while paging the reviewed checkpoint

Actual linked audit projection and exact earlier-page/reset handler replay passed 56/56 versus 54/56 on the exact original production baseline. The original discarded the UTC range on paging; the revised path retains it, clears it for a new review, and ignores detached controls. Two stale source contracts now check the stronger existing peer-bound review and snapshot publication ordering; no cases are skipped. Inert controls only; no real records, clipboard, Core or Windows were exercised.

Base `d04fd74`.

## 2026-12-20 — Keep contradictory backup rollback receipts unconfirmed

Actual linked restore transport, response policy, dialog presenter and focused xUnit passed 139/139 versus 132/139 on the exact original baseline. The previous presenter confirmed rollback despite contradictory success or restored stores and malformed, duplicate or case-aliased completion metadata. Fixed results give the existing reconciliation guidance without a retry. Inert HTTP only; no real Core, archive restore, native Windows or user data was used.

Base `06b76f4`.

## 2026-12-20 — Block MSI upgrade evidence before reading an unqualified report

Actual offline Windows package collector passed 74/74 Python tests. All four new subcases failed on the exact original collector: without a distinct prior MSI identity the collector opened a supplied upgrade report or misreported a missing file as FAIL. The collector now blocks the lane without opening the report, while the independent clean and Corporate lanes remain available. No installer, native Windows acceptance or real package was run.

Base `1e04e5b`.

## 2026-12-20 — Keep ambiguous workflow revisions from reopening local drafts

Actual linked kept-draft admission, authoring history, editing and SQLite workflow persistence passed 56/56 versus 54/56 on the exact original baseline. The original reopened a stale basis for a case-aliased successor or duplicate case-aliased revision. Ordinary legacy rows and the exact detachment flow remain compatible. The scoped replay reported dependency version-unification warnings from its fixture assembly references. No live Core, dispatch, device pairing or Windows was run.

Base `216bc53`.

## 2026-12-20 — Keep quoted filenames from hijacking document questions

Actual linked KnowledgeIndex and SQLite/FTS passed 29/29 versus 28/29 on the exact original implementation. The prior automatic search returned filename evidence instead of the calibration instructions when the filename was quoted in an ordinary question. The new path retrieves the body passage while preserving bare quoted filename and quoted content-term lookup. A multiword phrase ending in a filename remains an exact term. No live model, real Office data or native Windows run.

Base `4a0a9cb`.

## 2026-12-20 — Bound desktop model fit by conservative physical RAM

Actual linked Desktop hardware fit and Simple onboarding checks passed 80/80 versus 79/80 on the exact original estimator. The original incorrectly admitted a model when the reported RAM profile exceeded conservative capacity for the observed host. Valid tighter profile and live RAM caps, dedicated GPU and shared-memory regressions stayed green. Two native-adjacent server profile rows were outside this scoped replay. No actual Windows, hardware telemetry, download or model loading was run.

Base `b284519`.

## 2026-12-20 — Require ordinary local sources for Gallery video previews

Actual linked Gallery metadata admission and readiness plus focused source contracts passed 32/32. The exact original baseline passed 19/21 comparable cases, admitting a real redirected descendant in the disposable fixture and missing the shell thumbnail recheck. Seven fixed-only deferred/recall metadata cases verified refusal before descendant reads where applicable. No Windows, shell thumbnail extraction, player, live media or network was exercised.

Base `3ab32d8`.

## 2026-12-20 — Keep crop nudge within its focused keyboard control

Actual linked crop geometry, exact crop key handler replay and focused xUnit checks passed 41/41 versus 31/41 on the exact original baseline. The previous handler claimed modified chords and moved the preview from an unavailable control. Plain and Shift arrows preserve the existing one-pixel and coarse moves without saving. Focus, controls and key state were fixture boundaries; no Windows, WinUI, accessibility tooling, or actual input was run.

Base `d75ca18`.

## 2026-12-20 — Allow the projected STL ruler to select rendered edge pixels

Actual linked STL rasterizer, projected picker and source wiring passed 38/38 versus 36/38 on the exact original implementation. Both outward-rounded edge pixels previously refused selection, while a pixel farther out and the hole placement picker remain strict. No native Windows, AI generation, slicer or printer run.

Base `1aedbd6`.

## 2026-12-20 — Require a whole reply for saved-scene discussion

Actual linked Desktop storyboard discussion receipt and contracts passed 13/13 versus 7/13 on the exact original baseline. Valid and malformed range declarations, contradictory lengths, duplicate lengths and malformed lengths cannot certify an otherwise matching reply; complete bounded replies still work with or without a matching Content-Length. No real HTTP socket, Core, inference or Windows run.

Base `49960f2`.

## 2026-12-20 — Accept the Go Ollama client's empty Generate template

Actual linked Ollama request translation and focused xUnit passed 36/36 versus 35/36 on the exact original baseline. The [official Go GenerateRequest](https://github.com/ollama/ollama/blob/main/api/types.go#L2288-L2298) serializes an empty template by default, which previously refused an ordinary nonempty prompt. An empty template now translates exactly like omission, while whitespace, nonempty and malformed templates remain refused; Chat does not gain a template field. No live SDK, model, HTTP server or Windows was run.

Base `7fc191f`.

## 2026-12-20 — Verify declared SSE length before scoring competitive inference

Actual linked PowerShell/C# competitive inference transport passed 34/34 versus 30/34 on the exact original baseline. The cell evidence regression passed 270/270. A valid-looking terminal SSE receipt cannot certify a win if the declared length is contradictory, malformed or duplicated; matching and unknown lengths remain compatible. Inert HTTP only; no live provider, model inference, hardware, competitors or native Windows were exercised.

Base `2f2074a`.

## 2026-12-20 — Clear finding diff filters without losing the selected block

Actual linked snapshot parsing, finding policy and exact filter event handlers passed 66/66 compared with 64/66 on the exact original baseline. The original dropped a selected block when the synchronous control events rendered an intermediate filter combination. Clear now rebuilds once from the complete reset and preserves the current block; retired views remain unchanged. The event replay used inert controls; WinUI, Git and project files were not exercised.

Base `a270800`.

## 2026-12-20 — Require a whole reply before reporting paid API usage

Actual linked task runner, transport, response reader and focused xUnit passed 79/79 versus 71/79 on the exact original baseline. The paid audit refused 202, 206, ranged replies and contradictory length declarations, without dropping valid text, changing the worst-case estimate or retrying. Complete replies retained exact usage. Inert HTTP handler only; no real provider, charge or Windows run.

Base `6444500`.

## 2026-12-20 — Require whole metadata pages for guided media discovery

Actual linked guided media provider HTTP tests passed 44/44 versus 36/44 on the exact original baseline. The eight differential cases cover partial success, malformed or explicit range metadata and an otherwise matching conditional receipt. Existing validators, cursor behavior and publisher identity tests remained green. Controlled HTTP only; no live publisher, download, Windows or ComfyUI was run.

Base `b89dbea`.

## 2026-12-20 — Do not raise Playnite when the requested mode did not open

Actual linked Playnite Launcher, locator, preferences and PlayniteLauncherTests passed 87/87 versus 85/87 on the exact original baseline. The owned and external wrong-mode refusals no longer call the foreground host. Exact same-mode focus, launch ownership, reviewed switching and automatic TV cases remained green. Fake process/environment boundaries and disposable fixture settings only; no native Windows, Playnite, controller, TV or game run.

Base `de778b0`.

## 2026-12-20 — Refuse private paired summaries before Desktop history retrieval

Actual linked Desktop wire admission and paired pull with a controlled HTTP handler passed 45/45. The exact original baseline failed both comparable new checks, including requesting a document for an explicitly private summary, while all 30 earlier checks passed. Thirteen new direct admission cases apply only to the new helper. Local history and Core bootstrap were fixture boundaries; no live socket, real data, phone pairing or WinUI was run.

Base `cefda3a`.

## 2026-12-20 — Preserve incomplete text feed coverage for unidentified rows

Actual linked Hugging Face discovery, catalogue persistence, Trending witness and presentation passed 131/131 versus 126/131 on the exact original provider. Null, missing, aliased, duplicated and undecodable identity fields cannot certify whole Trending coverage despite a verified neighboring model. Valid repeated repository identities still deduplicate and verified empty feeds remain complete. No live publisher, model inference, download or Windows was run.

Base `aab80dd`.

## 2026-12-20 — Preserve raw Rust declaration names in incremental indexing

Actual linked repository indexing, incremental semantic projection and SQLite graph passed 18/18 versus 15/18 on the exact original baseline. The [Rust Reference](https://doc.rust-lang.org/reference/identifiers.html#raw-identifiers) excludes the r# prefix from the semantic identifier. Saved signatures and physical lines remain exact, malformed raw names cannot become r, and the previous declaration epoch refreshes only Rust inputs without replacing the existing file or ordinary symbol rows. The scoped replay reported dependency version-unification warnings from its fixture assembly references. Rust compiler/LSP, native Windows, and performance tests were not run.

Base `f0449bf`.

## 2026-12-20 — Require complete PNG evidence for built-in still output

Actual linked inline artifact finalizer and production route source passed 19/19 versus 13/19 on the exact original baseline. The built-in still path rejected foreign bytes, header-only, truncated, trailing and mislabeled output; complete PNG and the existing video and unrestricted artifact paths remained compatible. No real ComfyUI, pixel decode or Windows run.

Base `43a8737`.

## 2026-12-20 — Audit exact-reviewed model transfer requests

Actual linked Corporate audit middleware, ASP.NET route context and Models classifier passed 30/30 versus 27/30 on the exact original baseline. The three new cases cover success, conflict and denial for the exact-reviewed start; the adjacent metadata review remains unaudited. No desktop authentication, real transfer, durable audit storage or Windows run.

Base `481df6a`.

## 2026-12-20 — Promote verified named overviews beyond their ranked prefix

Actual linked Document Chat planner, KnowledgeIndex and SQLite/FTS passed 28/28 versus 27/28 on the exact original baseline. The new ranking-to-plan case preserves the cited chunk and obtains its units from the verified indexed continuation, without repeating the short prefix. Same-chunk conflicts, previous versions, synthetic Office formats, bounded passages and existing source restrictions were checked. No live Core, real Office, model or native Windows run.

Base `7b543da`.

## 2026-12-20 — Require ordinary ancestors for installed MSI payload evidence

Actual extracted PowerShell installed and uninstall evidence passed 66/66 versus 54/66 on the exact original baseline. The existing MSI evidence regression, including its seven inert repair cases and summary checks, also passed. No native Windows metadata or ACLs, installer invocation, installation, repair or signing were run.

Base `d5044ce`.

## 2026-12-20 — Keep Desktop GPU capacity and live usage distinct in both locales

Actual linked resource mapper, GPU topology and model fit xUnit passed 74/74 versus 67/74 on the exact original baseline. The Settings Diagnostics presentation distinguishes shared RAM, dedicated capacity, absent or contradictory inventory, and independently measured usage in both locales. No WinUI, DXGI, NVIDIA probe or real GPU was run.

Base `84ec1c4`.

## 2026-12-20 — Require an exact receipt for research run Stop

Actual linked Stop receipt reader and exact reviewed Desktop route and peer source checks passed 21/21 xUnit cases. The original source failed the new comparable exact route-wiring contract. Same-run, exact status, bounded length, malformed range, duplicate members and cancellation during body read were covered. No live Core, traffic, workflow dispatch, Windows or actual run mutation was tested.

Base `b5a5ecf`.

## 2026-12-20 — Require character data in native DPI evidence stdout

Actual PowerShell verifier passed 115/115 synthetic DPI matrix cases. The original verified reader admitted three new false-positive variants (nested failure, wrapped phase text and comment-split phase identity). Ordinary text and CDATA still count as text. No Windows, native DPI, FlaUI or device acceptance was run.

Base `2f05243`.

## 2026-12-20 — Accept empty native Ollama embedding option maps

Actual linked native embedding route handlers, embedding service and xUnit with a controlled engine passed 66/66 versus 62/66 on the exact original baseline. The official Go request structs cover both native forms. The accepted empty map does not enable any model settings; populated or malformed input is refused. No live server, external client or native ONNX was run.

Base `013be61`.

## 2026-12-20 — Keep LoRA search bound to the active Workflows view

Actual linked presenter and exact production view entry, retirement and result guards passed 15/15 xUnit cases. The original source failed all four new comparable wiring checks. The change leaves the existing provider, consent and install flow intact; no live catalogue, Windows accessibility, WinUI or install was run.

Base `d92e84f`.

## 2026-12-20 — Reject unsampled added STL features instead of dropping them

The complete linked PrintableStlBuilderTests xUnit class passed 24/24 with two processors, including the rotated/rounded part, large thin-walled box, phone stand and cable clip. The new synthetic locating-ridge test reproduces the original silent feature drop (0/1 on exact baseline; 1/1 after the fix), then verifies the measurable ridge height and watertight output. No actual model inference, WinUI, slicer or printer test was run.

Base `e05fbb6`.

## 2026-12-20 — Bound passive assistant idle observation bodies

Actual linked passive quiescence, launch descriptor, release policy and xUnit passed 95/95 versus 83/95 on the exact original baseline. The exact byte boundary, unknown or contradictory length, and incomplete status and range evidence were exercised on controlled streams. No socket, real assistant, cache or VRAM release, native process or Windows test was run.

Base `835f40a`.

## 2026-12-20 — Reject late Playnite close observations before returning focus

Actual linked production watcher, decision policy and xUnit passed 51/51 versus 47/51 on the exact original baseline. The newest accepted status must be timely; a delayed or regressing modern observation cannot settle on its own or by immediate replay. Timely legacy compatibility was exercised separately. No native Windows, Playnite, game, sleep/resume or foreground test was run.

Base `abf6d41`.

## 2026-12-20 — Preserve unavailable text feeds in saved broad discovery

Actual linked publisher, discovery service and persistence, shortlist, Desktop presenter and paging xUnit passed 113/113 versus 107/113 on the exact original baseline. Partial observations survive reload, a scoped success and a failed retry until broad recovery; bounded labels are tied to the exact broad stamp. No live provider, model download, promotion, native WinUI or inference run.

Base `77b6d53`.

## 2026-12-20 — Avoid allocating saved-symbol path components

Actual linked SQLite saved-symbol reader and path equivalence xUnit passed 56/56, including all 65,536 individual UTF-16 code units and malformed segments. Across 20 alternating pairs per synthetic workload all ordered results and truncation were identical. The common query p50/p95 were 419.20/528.78 to 382.78/457.63 ms, with 38.40 MB less median current-thread allocation; rare and no-result median latency did not improve. No native Windows, live indexing or comparative acceptance run.

Base `f31efee`.

## 2026-12-20 — Bind media publisher pages to the admitted search query

Actual linked media discovery provider with controlled transport and xUnit passed 36/36 versus 18/36 on the exact original baseline. Public metadata-only first-page observations returned HTTP 200 and verified the publisher's projection-key alias in the continuation link. Live second-page completion remains NOT RUN; a separate two-page smoke attempt timed out on the first request. No weights, accounts, native WinUI or renderer were used.

Base `5c16702`.

## 2026-12-20 — Report unconfirmed Corporate offline model files honestly

Actual linked Corporate readiness Contracts and xUnit passed 77/77 versus 70/77 on the exact original baseline, using isolated local file fixtures and injected observations. An inaccessible or disappearing model is not treated as missing when it is the only candidate; a readable alternate and existing package pin behavior are preserved. No package extraction, runtime launch, ACL, corporate policy or native Windows run.

Base `7800780`.

## 2026-12-20 — Make synthetic saved-symbol lookup comparisons reproducible

The actual opt-in benchmark and disabled skip contract passed with real SQLite on d91637a and its pre-change baseline fb2f862. All four query fingerprints, counts and truncation matched across 20 measured reads per query per revision. Sequential p50 before to after: rare 328.396 to 152.429 ms, none 324.255 to 158.157 ms, narrow 323.295 to 152.717 ms and common 427.658 to 367.983 ms. p95 improved for rare and no-result but rose from 487.627 to 538.836 ms for narrow and from 557.924 to 846.335 ms for common; this mixed single-host observation is not a stable-tail or native claim. Windows, actual indexing and competitors were not run.

Base `d7ea6f1`.

## 2026-12-20 — Keep broad model advice stale after a scoped refresh

Actual linked FirstModelAdvisor, text inventory and policy xUnit passed 12/12 versus 10/12 on the exact original baseline. A scoped success after broad failure cannot produce a live general download recommendation or appear among the proposed starter alternatives; installed fallback and pinned metadata display remain. No live Hugging Face, download, native WinUI or inference run.

Base `1076648`.

## 2026-12-20 — Preview one exact saved storyboard still in Chat

Actual linked storyboard command, receipt/byte verification and source-wiring xUnit passed 53/53 versus 44/53 on the exact original baseline. The single-scene preview uses only the selected extant receipt and does not start generation or save anything. Native WinUI, media rendering and paired devices were not run.

Base `d91637a`.

## 2026-12-20 — Skip nonmatching saved-symbol path validation

Actual linked SQLite reader and xUnit passed 54/54. In eight alternating runs per case on one prebuilt 50,000-path and 200,000-symbol graph, baseline to candidate medians were 365.67 to 192.35 ms (rare Unicode), 328.07 to 169.21 ms (no result), 314.78 to 163.07 ms (narrow ASCII), and 432.01 to 412.90 ms (common); exact ordered outcomes and truncation were unchanged. Same-thread managed allocations also fell for selective cases. This is lookup performance only; no native Windows, live indexing, LSP or competitor benchmark.

Base `68cf667`.

## 2026-12-20 — Derive Corporate access changes with session revocation

Actual linked registry, metadata codec and xUnit passed 38/38, including reviewed role, disable and re-enable transitions, stale review refusal, and exact generation round-trip. No protected transaction, persistence, authentication, session, permissions or native Windows run.

Base `fb2f862`.

## 2026-12-20 — Keep semantic queries on their original provider selection

Actual linked KnowledgeIndex, disposable SQLite and xUnit passed 16/16 versus 13/16 on the exact original baseline, including four selection cases and twelve existing rerank regressions. Provider replacement or a switch-and-return cannot publish the prior semantic results. No real model, native ONNX, Windows or timing benchmark was run.

Base `5489eab`.

## 2026-12-20 — Check Hugging Face before explicit Start advice

Actual linked recommendation coordinator passed 16/16 and exact Start/Chat/global source wiring passed 3/3; the original checkout has no Start refresh lane. The bounded metadata-only action remains separate from download, promotion and evaluation. No native WinUI, Internet request or model activity was tested.

Base `036f7fa`.

## 2026-12-20 — Add bounded Corporate account metadata codec

Actual built-in JSON codec and pure registry xUnit passed 33/33, including 15 codec checks and 18 existing registry regressions. Independently supplied installation identity, exact names and roles, bounds and deterministic generation round-trip are covered. No filesystem, protected storage, credentials, anti-rollback, authentication or native Windows run.

Base `b71be14`.

## 2026-12-20 — Add bounded Corporate human account registry primitives

The actual pure registry aggregate and xUnit passed 18/18. It validates canonical bounded human labels, explicit non-owner roles and opaque installation and account identities; the exact revision and account generation derive a revocation transition without mutating its previous snapshot. Default account formatting omits account data. No authentication, session, persistence, route, permissions or native Windows run.

Base `f7ee145`.

## 2026-12-20 — Keep crop pixel work cancellable off the UI thread

Actual linked crop and trim geometry and xUnit/source contracts passed 46/46 versus 41/46 on the exact original baseline. The exhaustive small-footprint fixture includes all 4096 alpha patterns and faint pixels. No native decode, save, UI timing or Windows run.

Base `050d662`.

## 2026-12-20 — Report latency tails only for exact paired benchmark cells

Actual PowerShell benchmark evidence, scheduler and per-cell seams passed 270/270 versus 267/270 on the exact original baseline. The new report schema includes count and paired descriptive tails, excluding warmup and invalid runs, without changing the existing winner metrics. No actual competitor, inference, Windows, hardware or timing benchmark was run.

Base `7f16e9f`.

## 2026-12-20 — Define acceptance for Corporate local human accounts

The canonical plan separates local human identity and session authorization from the current desktop, device and web transports. It records offline enrollment, role, revocation, recovery, storage, backup and audit evidence required before any route is enabled. Seven plan contracts passed. No identity code, account, permission, native Windows or Corporate acceptance was run.

Base `b177065`.

## 2026-12-20 — Refresh public metadata before explicit Settings advice

Actual linked recommendation coordinator, model discovery Contracts and xUnit passed 16/16, including scope retirement, sequence, cooldown, denied/offline access and matching observation. The changed Settings XAML parsed and its exact source wiring was verified. The baseline has no explicit Settings advice refresh lane. No native Windows, WinUI, Hugging Face or model evaluation was run.

Base `8acb04d`.

## 2026-12-20 — Budget broad discovery for the full Core observation window

Actual extracted client with inert transport passed 9/9 versus 7/9, and linked receipt/route source tests passed 15/15 versus 14/15 on the exact original baseline. The dedicated client preserves the control-plane handler, cancellation and no retry; no live socket timing, publisher, Windows or model activity was tested.

Base `fe22af0`.

## 2026-12-20 — Exclude DFlash companions from primary GGUF discovery

Actual linked publisher provider, selection service, catalog store, filename policy, extracted draft proposer and xUnit passed 108/108 versus 104/108 on the exact original naming and provider behavior. The recorded Hugging Face model details retain the actual Meta Q4 and Unsloth IQ3_M artifacts without listing the smaller DFlash head as a primary model. No model download, runtime, native Windows or throughput check.

Base `db1cf05`.

## 2026-12-20 — Preserve explicit discovery refresh outcomes

Actual linked receipt xUnit passed 14/14; an extracted actual client replay with inert HTTP passed 6/6 versus 4/6 on the exact original generic client. Onboarding reads advice after typed outcomes and distinguishes cooldown, partial refresh and unavailable metadata. No actual Core, WinUI, publisher request or runtime was exercised by these checks.

Base `6d444bb`.

## 2026-12-20 — Widen bounded Hugging Face Trending discovery

Actual linked publisher provider, selection service, catalog store and xUnit passed 47/47 versus 44/47 on the exact original contract. The tests keep exact original rank through 16 and stop before additional metadata. Separate replay of direct Hugging Face metadata identified the Meta Q4 and Unsloth IQ3_M artifacts as candidates; no model bytes, inference, promotion or native Windows run. A downgraded older reader can reject the newly extended cache, which must be rebuilt.

Base `b060f64`.

## 2026-12-20 — Record the approved Corporate local identity scope

The first Windows Corporate release now has an explicit local named-account scope, separate from ordinary connectors and existing device/session roles. This updates planning only; no accounts, authentication, sessions or grants were provisioned or changed. Native Corporate account acceptance NOT RUN.

Base `c6626f8`.

## 2026-12-20 — Withhold paid usage for a zero prompt count

Actual compiled response reader and inert HTTP passed 12/12 versus 10/12 on the exact original baseline. The new TaskRunner theory rows were not run in the full test project. No provider, API cost or Windows run.

Base `86f6220`.

## 2026-12-20 — Require a complete GGUF set for beginner offers

Actual extracted publisher inventory and guide predicates with the GGUF filename parser and model Contracts passed 16/16 versus 11/16 on the exact original baseline. Five added in-tree guide/picker/handoff cases were not run in the full test project. The authoritative quant plan and consent are unchanged. No live publisher, download or Windows run.

Base `67efa28`.

## 2026-12-20 — Reject invalid normalization in selected GLB geometry

Actual linked GLB converter, preview, viewport, topology and selected scene xUnit tests passed 67/67 versus 63/67 on the exact original baseline. The Khronos glTF 2.0 accessor reference defines the Boolean property and excludes true for FLOAT and UNSIGNED_INT (https://registry.khronos.org/glTF/specs/2.0/glTF-2.0.html#accessornormalized). Selected geometry preserves the original bytes. No native preview, copy, save or Windows run.

Base `82576fd`.

## 2026-12-19 — Require coherent DXGI inventory for NVIDIA usage attribution

Actual linked resource mapper, fit logic, Contracts and xUnit passed 67/67 versus 63/67 on the exact original baseline. The four targeted cases cover invalid or duplicated inventory ordinals and invalid system-memory counters. Native NVIDIA, DXGI and Windows NOT RUN.

Base `94951d1`.

## 2026-12-19 — Bound saved evaluation job reads on one snapshot

Actual linked store and Contracts with xUnit passed 15/15, including five new focused stream checks. The exact original baseline passed all ten comparable save/load regressions. BOM decoding and ledger validation remain. No Windows custody, race, runtime or user files exercised.

Base `b3be38c`.

## 2026-12-19 — Keep nested reasoning out of Read Aloud

Actual linked speech text preparer and xUnit passed 20/20 versus 16/20 on the exact original baseline. The new nested, unmatched and fence cases preserve visible answer text without returning suppressed reasoning. No speech engine, audio, native UI or Windows run.

Base `ca325ae`.

## 2026-12-19 — Reject impossible workflow save receipts

Actual linked editor and Contracts with xUnit and exact save handler source wiring passed 20/20 versus 14/20 on the exact original baseline. The six new checks cover malformed edges, blank goals and noncanonical new revision IDs. Valid duplicate-edge normalization and legacy predecessors remain supported; no save dispatch, native WinUI or Windows run.

Base `b76c313`.

## 2026-12-19 — Require whole responses for reviewed evaluation receipts

Actual linked single/cohort policies, start and status readers, Contracts, extracted handler seams and xUnit passed 285/285 versus 278/285 on the exact original baseline. The seven cases cover incomplete framing for both accepted and refused start responses and the existing status/stop reader. No live Core, HTTP, native WinUI or Windows run.

Base `34baecd`.

## 2026-12-19 — Continue truncated saved symbol line windows

Actual linked Contracts and saved reader with disposable SQLite and xUnit passed 53/53 versus 50/53 on the exact original baseline. The existing result ownership, ordinary navigation and global search are unchanged. No native UI, LSP or 50000-file benchmark run.

Base `6b0fe80`.

## 2026-12-19 — Exclude empty subtitle cues from indexed citation ranges

Actual linked production subtitle extractor, line reader, extraction sink and xUnit passed 4/4 versus 1/4 on the exact original baseline. The scoped standalone projection can refresh without changing container epochs. No live SQLite reindex, user data or native Windows run.

Base `5fa2fa8`.

## 2026-12-19 — Do not mask quality refusals with fresh-run recovery

Actual extracted comparison and quality predicates with policy, Contracts and xUnit passed 7/7 versus 5/7 on the exact original baseline. The targeted checks cover simultaneous insufficient counts and hard refusals on opposite sides. No performance comparison, dispatch, inference or Windows run.

Base `39ff901`.

## 2026-12-19 — Enforce exact final STL dimensions on all axes

Actual linked STL builder and topology with decoded binary fixtures passed 4/4 versus 1/4 on the exact original baseline; twelve existing topology and shape regressions separately passed. The existing height-specific revision refusal remains. No slicer, printer, live Chat or Windows run.

Base `a580957`.

## 2026-12-19 — Require terminal case evidence for general-chat reliability

Actual extracted production cohort and reliability predicates linked with the exact suite and Contracts passed 5/5 versus 2/5 on the exact original baseline. The new full service test rows were not run in the full project. Review readability and attempt counts are unchanged; no inference or Windows run.

Base `53f5ce2`.

## 2026-12-19 — Require consistent stored policy for expired-grant confirmation

Actual linked Contracts and xUnit active/expired action class tests passed 78/78 versus 75/78 on the exact original baseline. The three newly refused joins disagree on explicit blocks, default blocks or unmatched stored rules. Existing write authority and server routes are unchanged. No real device, HTTP, UI or native Windows run.

Base `19b62ad`.

## 2026-12-19 — Require coherent conditional media search validators

Actual linked publisher search provider and xUnit with inert HTTP passed 17/17 versus 8/17 on the exact original baseline, including three existing pagination/304 fixtures. No live publisher, download, ComfyUI or Windows run.

Base `fecac45`.

## 2026-12-19 — Recheck unidentified endpoints through TV hot-plug confirmation

Actual linked Contracts and xUnit gate tests passed 83/83 versus 79/83 on the exact original baseline. The four targeted cases cover late disappearance or inactivity at either corroborating read. No game, process launch, display or native Windows run.

Base `436a1d6`.

## 2026-12-19 — Require a reported runner build for measured Fast selection

Actual linked production selector, model file metadata, adapter and GGUF contracts, with xUnit and disposable local file observations, passed 40/40 versus 38/40 on the exact original baseline. The measured result remains historical; no model, runner, GPU, Windows or AUTO authority was exercised.

Base `4463989`.

## 2026-12-19 — Keep explicit private histories off the Android shelf

Actual Kotlin DTO and serializer with JUnit plus the exact API-to-view wiring passed 6/6; the original direct-list decoder passed 1/5 comparable behavior cases. Existing exact retained-document opening passed 10/10. No live Retrofit request, Android SDK build, phone pairing, restart or portable export was exercised.

Base `4f58712`.

## 2026-12-19 — Keep previous comic panel comparison on exact saved drafts

Actual extracted production policies, draft contracts and xUnit/source wiring passed 104/104. The exact baseline passed 95/102 comparable checks; two fixed-only cases replayed exact panel comparison. No model or renderer was dispatched. Native WinUI, SQLite inspection and actual saved restore NOT RUN.

Base `de4309a`.

## 2026-12-19 — Reject range metadata in pinned model HEAD responses

Actual extracted production validator and xUnit with inert HTTP passed 10/10 versus 7/10 on the exact original baseline. The repository adds three transport regression cases for direct or followed HEAD; full integration suite NOT RUN. No live publisher, download, model authority, or native Windows run.

Base `ea0a7f7`.

## 2026-12-19 — Require a whole vLLM render response before crediting exact tokens

Actual linked production response and JSON readers with xUnit and inert HTTP content passed 34/34 versus 28/34 on the exact original baseline. The fixtures cover partial status, valid or malformed range and length disagreement; token-ID-only whole responses remain admissible. No real provider, credentials, inference or native Windows were exercised.

Base `a262ade`.

## 2026-12-19 — Keep ignored HTML content out of visible citations

Actual linked HTML extractor and extraction sink passed 3/3 versus 1/3 on the exact original baseline. The same updated helper passed 7/7 existing multipart EML regressions. Standalone HTML records can refresh on an explicit rescan without changing the container epochs. Live SQLite rescan, RAG and native Windows NOT RUN.

Base `c65695d`.

## 2026-12-19 — Explain confirmed Internet OFF separately from an unavailable observation

Actual extracted Discover search and admission handlers with inert status and provider passed 3/3 versus 1/3 on the exact original baseline. The keyboard handler and xUnit wiring replay separately passed 25/25. An uncertain or OFF status causes no publisher request; the enabled path and offline catalogue remain available. No live Core, publisher access, consent or native Windows run.

Base `9d72d0d`.

## 2026-12-19 — Do not infer Playnite idle from a zero process count alone

Actual linked Playnite Contracts and xUnit passed 28/28 versus 24/28 on the original baseline. The four contradictory session cases now refuse foreground and reviewed switch, while ordinary idle/disabled and explicit Settings remain available. No game, Playnite, process, TV, controller or native Windows run.

Base `ff5f051`.

## 2026-12-19 — Skip Markdown list-item code fences in Read Aloud

Actual production speech text preparer and xUnit replay passed 15/15 versus 11/15 on the exact original baseline. The fixtures cover unordered and ordered item fences, nested quote/list content, preserved surrounding prose and inline code. No voice routing, synthesis, device or native Windows run.

Base `504787d`.

## 2026-12-19 — Keep a reviewed comparison open after malformed recovery evidence

Actual linked shortlist and cohort policies with xUnit and inert responses passed 95/95 versus 91/95 on the exact original baseline. The four malformed recovery shapes no longer consume the bounded explicit same-file check; exact incumbent and challenger recovery outcomes remain valid. No additional evaluation or adoption starts. Live Core, model measurements and native Windows NOT RUN.

Base `c17500a`.

## 2026-12-19 — Bind snapshot deletion to its reviewed Settings visit and Core

Actual extracted deletion sender and receipt reader with inert HTTP, xUnit and wiring passed 31/31 versus 27/31 on the original baseline. The transport refuses a changed Core or retired visit before dispatch, and Settings observes both Data category departure paths independently of restore. No real snapshots, process identity attestation or native Windows were exercised.

Base `55a3d15`.

## 2026-12-19 — Apply the native vector-width rule to legacy embeddings

Actual extracted production legacy handler, native result translator, ASP.NET result objects and xUnit with inert embedding responses passed 31/31 versus 28/31 on the exact original baseline. The fixtures exercised exact, short and wide vectors without changing valid values. No wrong-width result was observed from a real engine. Real ONNX, external clients and native Windows NOT RUN.

Base `eb7ebe3`.

## 2026-12-19 — Keep local status when newest evaluation history is ambiguous

Actual extracted Advanced history reconciliation and status DTO with an inert status sink, xUnit and wiring passed 7/7 versus 1/7 on the exact original baseline. This does not retry or cancel any run, change start admission or infer a new status from ambiguous evidence. Native WinUI, live Core and Windows NOT RUN.

Base `df43442`.

## 2026-12-19 — Keep expanded workflow goals distinct from review metadata

Actual linked editor, Contracts, expansion, xUnit and exact source wiring passed 46/46 versus 42/46 on the exact original baseline. The preview keeps authored label separators from appearing as review rows and preserves literal expanded goal text. No queue, runtime, routing or external activity. Native WinUI and Windows NOT RUN.

Base `4a67ea4`.

## 2026-12-19 — Keep existing Model Hub navigation within narrow layouts

Actual extracted Start builder and measured panel with inert controls passed five arrangement and dispatch cases, and linked xUnit passed 11 more: 16/16 versus 13/16 on the exact original baseline. The EN/IT narrow layouts no longer overflow the last destination; existing order, targets, controls across resize and Corporate eligibility remain unchanged. No native WinUI, DPI or assistive technology was exercised.

Base `32c1b3b`.

## 2026-12-19 — Refuse ambiguous Simple evaluation status and Stop replies

Actual linked policies, reviewed wire reader, Contracts and inert responses passed 272/272 versus 264/272 on the original baseline. The canonical camel-case response qualifies the same result and unrelated extension metadata stays compatible. No authority, transport destination or Stop lifecycle changes. Native Windows and live Core NOT RUN.

Base `907b283`.

## 2026-12-19 — Keep a video Stop available after a failed status-only preflight

Actual Create Video recovery service, Contracts and cancellation helpers with inert HTTP passed 33/33 versus 24/33 on the exact original baseline. The regression covers missing or failed status, serialized preflight and no redispatch after an ambiguous cancellation. No live Core, renderer, sockets or native WinUI. Native Windows NOT RUN.

Base `3316766`.

## 2026-12-19 — Keep the selected saved-diff record when widening search

Actual linked planner and wiring plus extracted WinUI handlers with inert controls passed 51 checks. The exact baseline passed 48 and failed two comparable checks, with one new planner check fixed-only. The handler replay kept match 131 of 131 and its context rather than jumping to the first file. No project file, Git operation or native Windows run.

Base `ae1178a`.

## 2026-12-19 — Offer more reviewed models for one Simple evaluation

Actual extracted Simple view and linked Trending, candidate, cohort and evaluation policies with Contracts and inert transport passed 213/213 versus 209/213 on the exact original baseline. The tests cover third and sixth choices, no dispatch for a changed selected pin, and no false refusal for a retired unselected sibling. No online publisher, model execution, native WinUI or authority change. Native Windows NOT RUN.

Base `68ca06b`.

## 2026-12-19 — Record redacted Corporate external-model import outcomes

The actual middleware, external import route constant, category and outcome code with inert ASP.NET requests passed 25/25 versus 21/25 on the exact original baseline. Only the fixed event, actor pseudonym and HTTP outcome are observed; discovery and unreviewed route aliases remain unaudited. Live model imports, persistent audit storage, Corporate roles and native Windows NOT RUN.

Base `a2e2abb`.

## 2026-12-19 — Offer reviewed Stop for one accepted Simple evaluation

Actual linked single and cohort policies, Contracts, extracted WinUI handlers and inert transport passed 178/178. The exact baseline passed 154/159 comparable checks, with five failures for missing Stop wiring or dispatch; 19 additional policy cases exercise the new action. Uncertain replies cannot resend it, and an exact Cancelling status reports stopping without claiming causation. Native WinUI, live Core cancellation and Windows NOT RUN.

Base `82d8d22`.

## 2026-12-19 — Keep distinct HTML body sections when indexing mixed EML

The actual EML and HTML extractors, production extraction sink and linked xUnit cases passed 7/7 versus 4/7 on the exact original baseline. The focused run covers multipart alternatives, nested forwarded details and existing delimiter and truncated-tail behavior. Attachment routing is unchanged. Standalone rescan is mapped to the new extractor version; real SQLite reindex and native Windows NOT RUN.

Base `1feeee9`.

## 2026-12-19 — Keep raw controller siblings available after a read failure

Actual linked navigator, mapping and edge policy with inert Windows readers passed 6/6 versus 1/6 on the original baseline. The raw-pad xUnit and wiring replay passed 33/33; the isolated compiler reported framework-reference compatibility warnings. No game, Playnite, WinUI or physical controller was exercised. Native Windows NOT RUN.

Base `5a7aea5`.

## 2026-12-19 — Discuss inserted and restored storyboard scenes in normal Chat

Actual linked storyboard discussion, projection and editor policies passed 40/40 versus 32/40 on the exact original baseline. The same saved scene fields are bound after insert, duplicate and prompt Undo, while ambiguous, streaming or failed ownership markers remain unavailable. Unrelated dependencies were inert; native history, WinUI, live model calls and rendering NOT RUN.

Base `dc277f7`.

## 2026-12-19 — Distinguish unavailable Simple preflight from an unknown start

Actual extracted Simple view handler, linked evaluation policy, Contracts and inert transport passed 64/64 versus 62/64 on the exact original baseline. The capability read cannot start a job; once start transport is invoked, unknown results still require reconciliation. No live Core, authority or native WinUI work. Native Windows NOT RUN.

Base `0c46c27`.

## 2026-12-19 — Compare cleanup of repeated inputs without claiming rewiring

Actual linked editor and Contracts passed 31/31 versus 28/31 on the original baseline. The existing explicit value reveal can still show the raw input lists; malformed or forward dependencies remain blocked. Save, restore, independent copy and dispatch unchanged. Native WinUI NOT RUN.

Base `2e816dd`.

## 2026-12-19 — Do not estimate split model fit from a partial byte sum

The actual managed planner and Discover policy plus wiring passed 313/313 versus 305/313 on the original baseline. Valid complete split Q4 sets retain their priority; malformed or unknown totals cannot receive an estimated fit. No provider, transfer, authority or platform acceptance. Native Windows NOT RUN.

Base `613f688`.

## 2026-12-19 — Require unambiguous buffered reply members before applying paid usage

Actual compiled response reader and inert HTTP responses passed 7/7 versus 3/7 on the exact parent. Only exact paid usage is withheld; normal reply text, the nonpaid path and nested extension metadata remain independent. Actual provider, credentials, billing and native Windows NOT RUN.

Base `b9146b5`.

## 2026-12-19 — Bind marked-video playback to its exact preview

Inert WinUI with the exact selected-range handlers plus managed media policies and wiring passed 156/156 versus 149/156 on the original baseline. The seek/play and pause/optional end-seek order remains unchanged. Native playback, decoder/timing and WinUI NOT RUN.

Base `0b3698a`.

## 2026-12-19 — Verify real Rust warm backfill and avoid redundant projection

The real managed Rust graph, xUnit, disposable SQLite and exercised Roslyn paths passed all 16 cases versus 14/16 on exact 168d021. The initial Rust backfill case passed; two existing topology-only cases exposed a redundant reproject after full verified projection. The new witness is committed with that successful full projection. Unrelated parser and runtime paths are inert in the focused harness. Native WinUI, LSP and 50,000-file benchmark NOT RUN.

Base `7d91948`.

## 2026-12-19 — Do not choose a benchmark cohort by arbitrary run ID

The exact historical summary method with current contracts and disposable file stamps passed 36/36 versus 33/36 on the parent. The harness stubs unrelated usage labeling. Same-cohort ties still aggregate; no current speed, authority or platform acceptance is inferred. Native Windows and real comparison NOT RUN.

Base `168d021`.

## 2026-12-19 — Index named Rust const and static locations

The actual extracted Rust lexical matcher passed the named-declaration fixture versus a failure on the original baseline. The new witness schema passed standalone SQLite checks; the complete warm reprojection test was added but not run. Existing Rust topology remains separate; no compiler, LSP, native UI or 50,000-file acceptance.

Base `5860b72`.

## 2026-12-19 — Report conflicting GPU observations with a CPU profile

Actual managed hardware mapper, fit logic and contracts passed 62/62 versus 60/62 on the original baseline. The two complete-inventory conflict cases change the display conclusion only; genuine no-GPU observations and CPU fallback retain their behavior. Native DXGI, NVIDIA, AMD/Intel and eGPU NOT RUN.

Base `97b92be`.

## 2026-12-19 — Match beginner download review to observed storage limits

The linked Discover policy and view wiring passed 304/304 versus 301/304 on the original baseline with an ignored optional storage argument. Both the initial suggestion and the post-await action consult the same existing disk preflight. There is no reservation or transfer change. Native UI, physical storage, network and AUTO NOT RUN.

Base `4d9e8de`.

## 2026-12-19 — Recover when the Corporate offline data root cannot be resolved

Exact extracted file-check handler with inert WinUI and root observation passed 8/8 versus 4/8 on the original baseline. Ordinary successful and failed inspections preserve their existing behavior. Corporate storage policy and Settings are unchanged. Native WinUI, clean or managed Windows and real ACL checks NOT RUN.

Base `9f24c45`.

## 2026-12-19 — Keep image-region preparation and composition cancellable

Linked pixel and ownership/wiring checks passed 24/24 versus 22/24 with an ignored-token baseline adapter. This does not change original pixels outside the region, copy-only review/save, or the existing lasso mask routine. Actual WinUI, WIC, real generation and native cancel timing NOT RUN.

Base `7ccf9bc`.

## 2026-12-19 — Verify the served candidate alias before quality measurement

Exact model-list readiness parser replay with inert payloads passed 8/8 versus 2/8 before the change. The owned runner does not accept conflicting fields, duplicated exact aliases, malformed rows or an error envelope as startup evidence. Live llama, networking, candidate promotion and native Windows NOT RUN. AUTO unchanged.

Base `e1f952b`.

## 2026-12-19 — Keep the draft role overview consistent with Save

English and Italian draft-role checks using the linked production editor passed 8/8 versus 6/8 on the original baseline. Different cards may still share labels and roles. No changes to saved/legacy reviews, dispatch or permissions. Native WinUI NOT RUN.

Base `13c17d4`.

## 2026-12-19 — Preserve visible email text at exact MIME boundaries

Linked production EmailExtractor and sink with benign fixtures passed 4/4 versus 2/4 on the exact parent. The bounded part scan checks cancellation and still retains the known last part of a truncated message. Actual SQLite rescan, Windows and live RAG NOT RUN.

Base `0f7f34c`.

## 2026-12-19 — Match equivalent Unicode spellings in Playnite review search

The read-only title/platform filter accepts composed and decomposed accents as the same spelling without stripping accents, broadening the import scope or changing the reviewed rows. Actual linked tests 5/5 versus 4/5 on the original baseline. Native WinUI and Playnite, real libraries and imports NOT RUN.

Base `4acee81`.

## 2026-12-19 — Fence the Text models keyboard search

Linked exact handler with inert WinUI objects and source wiring passed 24/24 versus 3/24 on the original baseline. The pointer button and existing query/refresh path are unchanged. Actual WinUI, keyboard, DPI and network NOT RUN.

Base `8143d9c`.

## 2026-12-19 — Ignore unusable scores in Quality model advice

The linked candidate ranker and DTO replay passed 65/65 versus 60/65 on the exact parent. The replay uses an inert equivalent default factory and omits the unrelated estimator case. Existing Smart and Auto score validation is reused without changing their behavior or any selection authority. Native measurements and Windows NOT RUN.

Base `20db735`.

## 2026-12-19 — Index written parenthesized Go variable types

Linked parser and real disposable SQLite SavedRepoSymbolReader passed 52/52 versus 50/52 on the original baseline. Only the Go projection epoch advances. Warm reindex integration was extended but not run. Native WinUI, compiler/LSP and 50,000-file benchmark NOT RUN.

Base `f694be3`.

## 2026-12-19 — Reject aliased shared routing in private Android streams

The production Kotlin SSE reader passed 12/12 versus 11/12 on the exact parent. The new tests cover mixed case, JSON-decoded names, ordinary streams and unrelated nested properties. No paired phone, archive, actual network or Android UI acceptance: NOT RUN.

Base `994315b`.

## 2026-12-19 — Refuse unrepresentable buffered Ollama choice channels

The linked buffered Chat/Generate frame with usage, structured output and stream regressions passed 101/101 versus 92/101 on the original baseline. Ordinary buffered assistant and null or empty text placeholders remain compatible. Live Ollama SDK/provider, native runtime and Windows NOT RUN.

Base `b2cce99`.

## 2026-12-19 — Reject malformed explicit layouts in selected GLB geometry

Linked preview and conversion against benign GLB fixtures passed 62/62 versus 58/62 on the exact parent. Defaults are still available where fields are omitted, and the legacy scene-less path is unchanged. Native WinUI, renderer and exact saved copy NOT RUN.

Base `40a8991`.

## 2026-12-19 — Keep exact Notebook text and citation coordinates

The linked Notebook parser and extraction sink passed 2/2 versus 0/2 on the original baseline. The cases compare scalar and fragment layouts, split CRLF, matched headings and offsets, and bounded prefix truncation. Actual SQLite rescan, Windows and live RAG NOT RUN.

Base `c014f0d`.

## 2026-12-19 — Refuse restricted publisher metadata during managed update review

The public metadata review rejects explicit private and gated or malformed gating claims before hashing local files or writing revision evidence. The linked managed source, inert HTTP and real disposable revision files passed 14/14 versus 9/14 on the parent. Legacy omitted flags remain compatible. No real network, Windows, model installation or AUTO change.

Base `4cd3539`.

## 2026-12-19 — Clarify the Windows owner acceptance entry point

The existing validation README records one read-only inventory command, one explicit exact-commit automated run and the blank paired Incognito form. Hardware and phone observations remain separate. Existing hardware-profile checks, five negative/scope assertions on the documented portable preflight and all 14 paired-assessor tests passed. No Windows build, restore, physical device, installer or acceptance run.

Base `2dedf7f`.

## 2026-12-19 — Index saved Go generic variable declarations

Linked parser and real disposable SQLite SavedRepoSymbolReader passed 52/52 versus 50/52 on the original baseline. The Go-only declaration projection epoch is advanced. Warm projection integration test extended, not run; LSP, WinUI and 50,000-file acceptance NOT RUN.

Base `22b2d34`.

## 2026-12-19 — Keep independent controller observations after a failed provider probe

The manual diagnostic publishes the surviving provider result without exposing exception text. The linked managed diagnostic and wiring passed 14/14 versus 11/14 on the original baseline. Native HID, WinUI and Playnite NOT RUN. Navigation and start rules are unchanged.

Base `baa0af9`.

## 2026-12-19 — Require the saved evaluation writer's exact job identifier

The ledger admits only the writer's nonempty lowercase N-format job ID; malformed records remain untouched. Linked real JSON save and reload: 10/10 versus 8/10 on the exact parent. No evaluation, runtime, native Windows or authority change.

Base `f04772b`.

## 2026-12-19 — Prepare a blank paired Incognito acceptance record

The existing metadata-only assessor can print a blank current-schema form without reading input. It never includes example build IDs, device information or observations. Python CLI and assessment tests: 14/14 after the change versus 13/14 on the parent with the same cases. No paired phone, portable archive, or Windows privacy acceptance: NOT RUN.

Base `3dbfd77`.

## 2026-12-19 — Reject auxiliary weights before guided setup

The existing publisher-offer checks now apply the shared GGUF naming rules to each pinned file. A digest and size do not make a projector, draft head or non-GGUF a standalone chat model. A linked managed replay of the exact offer and inventory methods passed 9/9 cases versus 4/9 on the parent. Added fake-host xUnit cases were not run as a full suite. Live publisher download, native WinUI and RTX inference: NOT RUN. AUTO authority unchanged.

Base `01d4138`.

## 2026-12-19 — PRX-AUTO: reject an aliased or missing card in draft overviews

Linked production workflow editor and wiring passed 30/30 versus 24/30 on the exact baseline. Four alias cases no longer display an apparently valid result and two missing-card cases identify the affected ordinal. Native WinUI, save and dispatch NOT RUN; no runtime or permission change.

Base `b4ebbbb`.

## 2026-12-19 — Gaming performance: enforce 30 seconds in the FPS timestamp corroboration

The actual CLI with synthetic receipt-bound PresentMon CSVs passed 58/58 versus 57/58 on the exact baseline. Equal and longer timestamp spans stayed eligible; a span just below 30 seconds now fails physical evidence admission even when the interval sum is 30 seconds. Actual PresentMon, game, GPU and Windows NOT RUN.

Base `516b07f`.

## 2026-12-19 — BIC-16: do not infer Automatic from an ambiguous owner preference

Actual linked routing preference, backup mirror and Manual pin checks with real disposable files passed 8/8 versus 2/8 exact base. The six ambiguous or invalid cases remain untouched on disk and report unreadable choice. Native Settings, actual model routing and promotion NOT RUN; AUTO authority unchanged.

Base `92c5de3`.

## 2026-12-19 — BIC-08: index OpenDocument body text and keep visible slide ordinals

The linked OpenDocument parser and sink passed 8/8 on benign ZIP inputs versus 7/8 on the exact baseline, where sibling style or script markup entered results and shifted the visible slide to ordinal two. ODT, ODS and existing slide controls remained green. Native Office and live RAG NOT RUN.

Base `3d345f6`.

## 2026-12-19 — BIC-16: preserve owner withdrawal at the fresh Candidate queue boundary

Actual catalog/Ignore and exact local admission with disposable JSON plus production source-wiring checks passed 5/5 versus 1/5 on the equivalent baseline direct-enqueue branch. The transfer task is scheduled outside the catalog gate. Full download runtime, live publisher, Windows and actual transfers NOT RUN; AUTO authority unchanged.

Base `d6c9f06`.

## 2026-12-19 — BIC-09: narrow an all-files search directly to its only matching file

Actual saved-diff planner/reader and source-wiring checks passed 49/49. The exact baseline passed 47/48 comparable checks; one API-only case was inapplicable before this feature. Native WinUI, project reads and Apply NOT RUN.

Base `f62af6a`.

## 2026-12-19 — Chat GLB: refuse selected geometry that would be partially decoded

Actual converter and LocalGlbPreview with benign GLB bytes passed 58/58 versus 52/58 on the exact baseline. Fixtures cover sparse position/index replacements and incomplete triangle cardinalities, with valid and inactive controls. Native WinUI, actual file export and printing NOT RUN.

Base `c0ce06d`.

## 2026-12-19 — BIC-16: dispatch completion policy only after the terminal summary is saved

Exact linked job service and actual JSON summary store with inert evidence/runtime passed 2/2 versus 1/2 exact baseline. The baseline really fired the hook despite the terminal write being refused and the saved record remaining nonterminal. Normal saved completion still notifies. Full suite, native inference and actual promotion NOT RUN; AUTO authority unchanged.

Base `3fd570b`.

## 2026-12-19 — BIC-05: do not certify replies with unrepresentable alternate output

Linked actual native Ollama translator/pump and tool proposal paths passed 117/117 versus 110/117 on the exact baseline. Seven added cases refuse malformed or substantive alternate output before publishing the affected frame or success receipt. Provider, real clients, live inference and native Windows NOT RUN.

Base `cfaf81f`.

## 2026-12-19 — Playnite Return: require recent idle observations before early support-app cleanup

The exact watcher and policy replay with injected time passed 46/46 versus 43/46 on baseline watcher logic. A long polling gap, slow status read and regressed clock no longer authorize early cleanup using an old observation. Actual Playnite, processes, timers, support apps and native Windows NOT RUN.

Base `2d4c2a1`.

## 2026-12-19 — Windows Incognito: retire the exact private editor on conversation change

Actual extracted edit handler with inert dialog/dispatcher and real xUnit source wiring passed 21/21 versus 15/21 on the exact baseline. Stale callbacks cannot send or keep the edit dialog owned; accepted and canceled paths clear the editor. Native WinUI, OS snapshots and paired-device acceptance NOT RUN.

Base `fe5c25a`.

## 2026-12-19 — BIC-16: do not report a launch description as completed measurement

The actual formatter and its related xUnit/source contracts passed 24/24 compared with 16/24 on the exact baseline. Eight incomplete or incoherent stage cases no longer claim measured performance. Native WinUI, live GPU measurement or model promotion NOT RUN; AUTO authority unchanged.

Base `147d5c5`.

## 2026-12-19 — BIC-08: keep Document Chat evidence inside its exact registered source

The actual linked Document Chat planner, index and source guard with disposable SQLite passed 8/8 versus 7/8 on the exact baseline. Stale same-ID index entries from another root no longer supply hits or citations, while selecting the legitimate source still works. Actual HTTP, model submission, ONNX, native WinUI and Windows aliases NOT RUN.

Base `15027a1`.

## 2026-12-19 — BIC-16: preserve grouped notice choices on invalid preference reads

Actual grouped notice builder and preference store passed 10/10 with disposable files versus 1/10 on the exact baseline. Missing root fields, invalid or duplicate rows/properties and an occupied directory are refused without modifying the preference file or catalog. Actual host, Gaming/native UI and live downloads NOT RUN; AUTO authority unchanged.

Base `ffda290`.

## 2026-12-19 — BIC-06: align Discover keyboard search with its online action

The actual handler statements replayed with inert WinUI/focus doubles and source wiring passed 24/24 versus 2/24 on the exact baseline. This demonstrates handler dispatch and key consumption only; downstream online checks remain. Real WinUI keyboard, DPI and network search NOT RUN.

Base `a7e43be`.

## 2026-12-19 — PRX-AUTO: undo the exact blank insertion within the live draft

The linked workflow editor service, contract fixtures and actual source-wiring regressions passed 40/40. The equivalent baseline passed 29/30 comparable checks with missing wiring; ten direct cases did not apply before this feature. Native WinUI and interactive editor NOT RUN; no workflow dispatch, save or permission change.

Base `b6faf29`.

## 2026-12-19 — BIC-16: keep incompatible publisher tasks out of text maintenance proposals

Exact maintenance ranking, linked task/capability helpers and injected hardware inventory passed 36/36 versus 31/36 on the exact baseline. All five negative cases reproduced the issue, with ordinary eligible models retained. Live publisher/network, model load, RTX and promotion NOT RUN; AUTO authority unchanged.

Base `cd477f8`.

## 2026-12-19 — Chat audio: stop and close only the current attachment preview

Actual attachment preview source replayed with inert WinUI/media doubles and wiring contracts passed 5/5 versus 2/5 on the equivalent baseline. Close/reopen and a delayed stale callback are covered. Native Windows audio decoding, resource disposal and real keyboard focus NOT RUN.

Base `c28d5c8`.

## 2026-12-19 — BIC-10: include Go package variables with composite written types

Actual production parser and Saved Symbols disposable SQLite cases passed 52/52 versus 50/52 on the exact baseline. The semantic sync test was also extended for the Go epoch change and existing ID/link retention; full sync, WinUI, LSP and the 50,000-file benchmark NOT RUN.

Base `bfad50a`.

## 2026-12-19 — Chat GLB: refuse malformed selected geometry without guessing defaults

The actual managed converter and local preview with benign GLB byte fixtures passed 51/51 versus 42/51 exact base. The nine regressions distinguish wrong or partial geometry and the expected refusal. Original bytes and scene-less compatibility were preserved. Native WinUI, actual export and printing NOT RUN.

Base `5969aac`.

## 2026-12-19 — BIC-16: require a whole bounded publisher response for managed updates

The exact linked managed update source, revision store and Internet admission passed 8/8 with inert handlers and disposable files versus 2/8 on the exact baseline. All six refused scenarios left no revision offer. Live publisher/network, Windows and actual downloads NOT RUN; AUTO authority unchanged.

Base `ee482a8`.

## 2026-12-19 — BIC-09: align and strengthen the reviewed single-repository handoff contract

The exact existing Python source checks reproduced two failures because they required the obsolete ownership-only condition (4/6). The corrected checks require the additional destination guard and reviewed path at dispatch, passing 7/7 without touching production code. Inert source mutations confirmed that removing the destination guard or dropping the reviewed path makes the contract fail. Native WinUI and any Apply or Undo operation NOT RUN.

Base `745d4d0`.

## 2026-12-19 — Playnite: make partial library import outcomes visible

The linked DTO/outcome policy and actual source-wiring checks passed 16/16, including reviewed preview regressions. The exact baseline passed 4/5 comparable checks; 11 direct policy cases did not apply before the API existed. Native WinUI, actual Playnite import, covers and launch NOT RUN.

Base `5f6711e`.

## 2026-12-19 — BIC-03: bound the full benchmark SSE body

Actual benchmark transport with inert handlers passed 28/28 versus 26/28 exact baseline. The cell/campaign regression replay passed 267/267. Exact-limit EOF remains eligible; unknown over-limit trailing bytes invalidate an otherwise complete receipt. Real provider, network benchmark, GPU timing and native Windows NOT RUN.

Base `6af7a42`.

## 2026-12-19 — BIC-16: keep a single-evaluation comparison current through delivery

Deterministic linked comparison regressions passed 136/136 versus 134/136 on baseline control flow with the same test clock. The unmodified exact baseline reproduced the expiry with the real clock (133/134 versus 134/134 after). Real Model Hub, Core, Windows and inference NOT RUN; AUTO unchanged.

Base `53551da`.

## 2026-12-19 — BIC-08: validate each all-enabled search hit against its own registered root

Seven linked production Knowledge and route-facing service cases passed with disposable SQLite versus 6/7 on the exact baseline. The new stale-registration-root case also verifies ordinary search of the unaffected folder. Actual HTTP, Windows filesystem aliases, ONNX and full build NOT RUN.

Base `ad4d926`.

## 2026-12-19 — Corporate: audit redacted tunnel-pairing decisions

Linked production middleware and classifier tests using actual in-memory ASP.NET contexts passed 69/69 versus 63/69 exact base. The six cases cover approve/deny outcomes without route values, queries or request/response payload capture. Actual host, tunnel, paired phone and native Corporate Settings NOT RUN.

Base `5210c82`.

## 2026-12-19 — BIC-16: do not ask for consent on expired recommendation evidence

The exact linked manual-adoption review tests passed 64/64 versus 61/64 on the exact baseline, covering already expired evidence, expiry during final exact reads, backward clock movement and the precise deadline. The final dialog gate was reviewed in source. Native WinUI, live comparison, physical GPU and promotion NOT RUN.

Base `c0e0902`.

## 2026-12-19 — Android Incognito: do not replay one-shot turns on route failure

The linked Android interceptor, ChatStreamClient and EndpointRouter passed 24/24 Kotlin/JUnit tests with OkHttp and synthetic loopback endpoints. The exact baseline passed 23/24; it retried the private POST on the alternate address. Actual Android, paired Core, TLS tunnel and full build NOT RUN.

Base `6534931`.

## 2026-12-19 — BIC-16: preserve the bounded retry for unconfirmed shortlist review

The actual linked Simple comparison and cohort service paths passed 176/176 versus 168/176 on the exact baseline. Eight new cases cover stale or unavailable comparison scope, publisher and identity reasons. Native WinUI, live Core or runtime, reference GPU and AUTO authority NOT RUN or unchanged.

Base `b26ff08`.

## 2026-12-19 — Normal Chat: compare adjacent saved comic story text

Linked production parser/projection and actual source-wiring checks passed 76/76 with synthetic conversation snapshots. The exact baseline passed 54/55 comparable checks, with the comparison wiring missing and 21 new direct cases inapplicable before this API. Native WinUI, actual persistence and model or renderer execution NOT RUN.

Base `346859f`.

## 2026-12-19 — Playnite: search the exact reviewed library before import

Four focused linked DTO/filter and actual source-wiring checks passed, including a match on the last row of a 10,000-row preview. The equivalent baseline had no search and passed zero of the four new expectations. Filter results never replace the exact import receipt and cannot submit the batch. WinUI, Playnite and real library import NOT RUN.

Base `b556400`.

## 2026-12-19 — Smart Routing: bind fit ranking evidence to the exact runtime outcome

Linked production ranking helpers and actual source-wiring checks passed 22/22. On the unchanged base, 17/18 comparable checks passed and four new direct helper cases were inapplicable before the API existed. Native runtime, measured GPU behavior and full build NOT RUN.

Base `c53bdaf`.

## 2026-12-19 — BIC-11: price the same normalized provider payload in estimated token counts

Exact response and budget methods with a real in-memory ASP.NET context passed 9/9 versus 4/9, including five baseline false admissions at the old estimate limit. A positive tokenizer result remains authoritative. Provider, network server, Windows and full build NOT RUN.

Base `a434b32`.

## 2026-12-19 — Desktop Incognito: do not admit shared reply control frames

Actual linked private-frame policy and desktop source-wiring checks passed 23/23 versus 14/23 with equivalent pre-feature admission. Malformed escaped Unicode receives the same fixed local refusal; ordinary response controls stay on their original lane. The Core's current private relay does not inject shared controls. Actual HTTP, WinUI and physical phone-PC pairing NOT RUN.

Base `6734040`.

## 2026-12-19 — Normal Chat video: center the selection on the current playhead

Actual range and path helper with focused source-wiring checks passed 38/38 versus 33/38 with the equivalent unchanged-base harness. If the full range does not fit, the marks remain unchanged. Actual WinUI, player, media export and full build NOT RUN.

Base `c9c2d42`.

## 2026-12-19 — Media catalogue: reconcile redundant selected checkpoint identity claims

The exact checkpoint resolver passed 37/37 linked cases versus 31/37 on the unchanged base with inert HTTP and a recorded publisher fixture. Hugging Face's official client distinguishes Git blob OID from LFS OID; only the nested LFS OID is compared. Live publisher, download, runtime, native Windows and full build NOT RUN.

Base `421ae65`.

## 2026-12-19 — BIC-08: keep single-folder search bound to one exact registration

Linked production source-read and indexed retrieval replay with real disposable SQLite passed 6/6 versus 4/6 on the unchanged base, including stale root and disable/re-enable during reranking. Path containment is lexical, not a filesystem identity proof; registry changes conservatively retire the read. Actual HTTP, Windows, ONNX and full build NOT RUN.

Base `313fd15`.

## 2026-12-19 — BIC-16: refuse ambiguous publisher listings for the selected vision projector

Exact linked planner, grouper and manifest checks passed 8/8 versus 4/8 on the unchanged base, covering repeated projector rows in both input orders and an unrelated duplicate. No provider HTTP, actual download, Windows, GPU or full build was run. AUTO is unchanged.

Base `e9cc7eb`.

## 2026-12-19 — Windows validation: restore the isolated UI session preflight replay

The exact previous fixture failed before its checks because the production guard dependency was missing from the temporary runner. Including the real guard restored four policy and five inert runner cases. The separate guard replay passed eleven redacted input cases. No runner behavior, native session, Windows build or FlaUI was changed or run.

Base `e0629ce`.

## 2026-12-19 — Media idle status: explain when no release was attempted

Linked production coordinator, idle service, JSON observation and presenter checks passed 124/124 versus 110/124 using an equivalent baseline without the new DTO field. No action, retries or scheduling policy changed. Native WinUI, Windows VRAM and full build NOT RUN.

Base `e57eb04`.

## 2026-12-19 — Managed model updates: enforce the sampled byte budget on unknown-length streams

Focused logic and actual staging with inert admission, storage budget and HTTP plus disposable files passed 23/23, including nine staging cases versus four of nine on the unchanged base. Crossing, empty or short streams cannot complete. Native storage, live Hugging Face, Windows and full build NOT RUN. AUTO remains unchanged.

Base `57d277a`.

## 2026-12-19 — Goal workflows: show who consumes the selected step's output in Run Review

Linked production graph projection and source-wiring checks passed 31/31 versus 28/31 on the unchanged base with the equivalent harness. Existing graph validation, exact owner and whole-run consent remain unchanged. Actual WinUI, workflow execution and full build NOT RUN.

Base `ecac2af`.

## 2026-12-19 — BIC-16: keep expired comparisons historical and preserve the existing explicit reread

Exact linked measured shortlist policy, Simple cohort and related regression checks passed 380/380. The earlier baseline reproduced three initial-read failures and the intermediate fix reproduced the distinct late-expiry failure (379/380). The receipt clock remains independent of job readback. Native WinUI, Core providers, GPU and full build NOT RUN; AUTO is unchanged.

Base `abf6859`.

## 2026-12-19 — Normal Chat image crop: swap only the selected rectangle's dimensions

Actual geometry and cropped-pixel copy with focused source-wiring checks passed 25/25 versus 18/25 on the unchanged base with the equivalent harness. The source remains intact; cover, oval, lasso, active drag and stale selections cannot use the action. WinUI, WIC, user-file save and full build NOT RUN.

Base `805165e`.

## 2026-12-19 — Corporate audit: copy the filtered verified recent review as redacted text

Actual linked recent and earlier audit projection and source-wiring checks passed 72/72 versus 69/72 on the unchanged base with the equivalent harness. The explicit local action emits no actor, subject, detail or hash and does not change permissions. Native Corporate, WinUI and Windows clipboard NOT RUN.

Base `69f7e26`.

## 2026-12-19 — Playnite: refuse ambiguous saved executable spellings before controller profile registration

Two exact production lookup cases passed versus one of two on the unchanged base, using actual portable path normalization and inert uninvoked registration dependencies. The lexical alternative can only veto; it does not grant registration or inspect the filesystem. Native Windows, Playnite, controller and full build NOT RUN.

Base `1a25bf7`.

## 2026-12-19 — BIC-09: widen a saved-diff search after inspecting one file

Exact extracted review controls and production search planner replay passed 54/54 versus 47/54 on the unchanged base with the equivalent harness. A stale query, changed scope or closed owner does not reuse the action. WinUI, project interaction and full build NOT RUN.

Base `aa4a23d`.

## 2026-12-19 — BIC-16: recheck the exact completed job after manual adoption evidence reads

Linked production Simple comparison, adoption and cohort checks passed 185/185 versus 180/185. Changed or missing completion after pair read refuses both settled outcomes, and a change during confirmation prevents dispatch. The bounded reads are not atomic; native WinUI, provider, GPU and full build NOT RUN. AUTO and candidate file custody remain unchanged.

Base `3849704`.

## 2026-12-19 — Normal Chat: reopen the current saved comic story as text

Focused parser, saved/live ownership, projection and source-wiring replay passed 54/54. Against the unchanged base, 39 existing cases passed and the new UI wiring check reproduced the missing route; 14 method-level cases did not apply before the new interface existed. Actual WinUI, Windows saved history and rendering NOT RUN.

Base `ecbe30d`.

## 2026-12-19 — BIC-16: bind each credited quality execution to its exact invocation

Actual linked Simple comparison, manual adoption and cohort checks passed 180/180 versus 172/180 using the same pre-change constructor shape. Native WinUI, live jobs, real models, GPU and full build NOT RUN. AUTO and candidate file custody are unchanged.

Base `162ca15`.

## 2026-12-19 — BIC-08: index EPUB chapter alternatives without shifting citations

Production EPUB extraction, HTML parsing and citation projection passed 25/25 focused tests against disposable archives versus 24/25 on the unchanged base. The W3C EPUB 3.3 manifest fallback chain is bounded and ambiguous, cyclic or unusable chains do not publish text or shift subsequent chapter citations. Existing indexed copies need re-indexing. Native Windows Documents and live RAG NOT RUN.

Base `c4f730e`.

## 2026-12-19 — Goal workflows: identify the selected step in local Run Review

Focused editor, expansion and extracted picker replay passed 31/31; three equivalent UI/wiring regressions reproduce on the unchanged base, where the new helper-only case is not applicable. Native WinUI, workflows and execution NOT RUN.

Base `f6d10be`.

## 2026-12-19 — BIC-16: require a whole declared event stream for local candidate timing

Exact HTTP admission and bounded candidate parser passed 158/158 versus 151/158, using inert response fixtures. Buffered quality, AUTO and real runtime behavior are not changed by the measurement receipt policy. Live inference, GPU and Windows NOT RUN.

Base `09ef4a0`.

## 2026-12-19 — Corporate audit: record external text provider configuration outcomes

Exact Corporate middleware, route contexts and existing project/media/chat audit controls passed 36/36 versus 31/36. Authorization, connectivity and remote-policy behavior are unchanged. Real Core, persistent audit storage, provider and Windows NOT RUN.

Base `29254006e`.

## 2026-12-19 — BIC-16: reject post-finish reasoning in candidate timing

Actual candidate parser and bounded stream-read entry with fixture bytes passed 149/149 versus 144/149, with unchanged terminal accounting and fixed error text. Live Llama, GPU, Windows and full build NOT RUN.

Base `3f21d3c29`.

## 2026-12-19 — BIC-03: require a declared benchmark event stream

Actual PowerShell embedded benchmark transport with inert HTTP passed 25/25 versus 21/25. Invalid declarations are refused before content reads; case-insensitive valid media with UTF-8 parameter remains compatible. Real providers, GPU and Windows NOT RUN.

Base `d50edce3a`.

## 2026-12-19 — GLB preview: keep wheel interactions in the active, idle viewport

Actual extracted wheel callback and production camera math with inert controls passed 10/10 versus 5/10. Public Settings and current Chat retain pointer-anchored zoom; no model file changes. Native WinUI, pointer and GPU rendering NOT RUN.

Base `564256d44`.

## 2026-12-19 — Playnite Launcher: report ambiguous TV inventory as unknown

Actual Launcher observation with exact display contracts passed 30/30 versus 28/30, with stale mode details suppressed and normal status recovered on unique inventory. Native Windows, Playnite and hot-plug NOT RUN.

Base `2f1649448`.

## 2026-12-19 — BIC-16: preserve explicit retry after an invalid shortlist result

Actual client batch, review and presenter passed 164/164 focused checks versus 162/164. No additional evaluation, automatic retry or authority change. Live Core, native WinUI and RTX performance NOT RUN.

Base `491e6302c`.

## 2026-12-19 — BIC-08: keep unsupported EPUB resources out of chapter citations

Actual EPUB and HTML extractors with disposable ZIP fixtures passed 17/17 versus 13/17. Supported chapter media and legacy missing declarations are retained. Windows, actual reindexing and live RAG NOT RUN.

Base `1406d6842`.

## 2026-12-19 — BIC-06: keep modified and repeated keys out of palette admission

Actual handler replay with inert controls passed 24/24 versus 4/24, and focused filtering/wiring checks passed 6/6 versus 5/6. Native WinUI, IME, keyboard, Narrator and DPI NOT RUN.

Base `fc63802be`.

## 2026-12-19 — Android Incognito: verify a fresh private stream before reading it

Reviewed ChatStreamClient, request and SSE fixture checks passed 18/18 versus 16/18 using inert OkHttp calls and no sockets. Android runtime, screenshot/overview behavior and physical pairing NOT RUN.

Base `3c9a4f7c3`.

## 2026-12-19 — BIC-10: reject duplicate saved symbol destinations in an exact file

Compiled exact admission, restore, sorting and existing Desktop wiring checks passed 30/30 versus 27/30. The repository-wide reply is unchanged. Native WinUI, LSP and the 50k benchmark NOT RUN.

Base `fce8a63c1`.

## 2026-12-19 — BIC-16: recognize exact cold-cache diagnostic refusals

Exact client service, attested route response decoder and view-source checks passed 32/32 versus 25/32 using inert HTTP responses. Lost or ambiguous admission remains unknown, without retry. Live Core, native WinUI and inference NOT RUN.

Base `cb09bb47c`.

## 2026-12-19 — Normal Chat: compare two saved comic panels

Focused parser, saved snapshot and composer wiring cases passed 39/39 versus 32/39 on the unchanged baseline. No model or media starts, draft writes or new permanent control. Native WinUI and live rendering NOT RUN.

Base `20b91c096`.

## 2026-12-19 — BIC-07: bind package evidence collection to the reviewed candidate commit

Actual collector CLI and isolated file-read instrumentation passed 73/73 versus 69/73 on the baseline. Matching the declaration is not build authentication. Real artifacts, signing, MSI lifecycle and Windows NOT RUN.

Base `55c14449e`.

## 2026-12-19 — BIC-16: refuse case-ambiguous active reference mappings

Exact decode-reference entry replay passed 8/8 versus 5/8 on the baseline, including a late alias. The pair-comparison service regression also covers both alias spellings in source. Hosted suite, actual model runtime, native Windows and GPU NOT RUN; AUTO unchanged.

Base `b32925f43`.

## 2026-12-19 — BIC-05: reject ambiguous requested thinking in streamed events

The production SSE pump and translator passed 88/88 focused checks with inert HTTP content versus 84/88 on the baseline. Real SDK clients, provider runtime, network and Windows NOT RUN.

Base `ab5ad6d74`.

## 2026-12-19 — Goal workflows: insert combined outputs at their sources

Focused local editor replay passed 99/99 and exact extracted UI handlers with inert controls passed 3/3 versus 2/3 on the baseline. Undo and stale/collapsed refusal are preserved. Native WinUI, save, dispatch and workflow execution NOT RUN.

Base `0b340701c`.

## 2026-12-19 — BIC-16: distinguish observed duration from exact completion

Actual status presenter and owner-view wiring passed 15/15 focused checks versus 14/15. Ranking, saved measurements and AUTO are unchanged; live Core, native WinUI and GPU NOT RUN.

Base `d3f7cbba5`.

## 2026-12-18 — Playnite import: preserve cumulative play time and actual last activity

Focused replay passed 31/31 versus 22/31, including exact reviewed dispatch with disposable title storage and the existing import-receipt regressions. Real Playnite/LiteDB, hosted endpoint, Windows and controller acceptance NOT RUN.

Base `acaa260b1`.

## 2026-12-18 — BIC-08: keep OpenDocument heading citations on their slides

Actual OpenDocument extraction from disposable ZIP fixtures passed 12/12 versus 10/12 on the baseline. Hidden-slide ordinals and in-slide nesting are preserved. Native Windows, a live index refresh and end-to-end RAG NOT RUN.

Base `879518b65`.

## 2026-12-18 — BIC-16: re-attest Simple Trending batch results after shortlist

Actual client service focused replay passed 162/162 versus 159/162 before the change. Receipt re-observation is sequential; it does not create durable proof or new authority. Live Core, model evaluation and native WinUI/GPU NOT RUN.

Base `7ce4da68e`.

## 2026-12-18 — BIC-13: require declared narration tracks before attaching a story export

The source-linked framing and desktop entry replay passed 31/31 focused checks. The exact desktop entry passed 3/3 versus 2/3 on the unchanged baseline: a digest-matching silent MP4 is now rejected on the narrated route. Decoding, actual encoding, full solution build and Windows NOT RUN.

Base `010af766b`.

## 2026-12-18 — BIC-16: keep offline catalogue entries browse-only

Actual Core advisor and Desktop recommendation presenter with disposable catalogues passed 120/120 versus 113/120 on the slice baseline. Live Hugging Face, HTTP endpoint, inference, native WinUI and Windows NOT RUN. AUTO unchanged.

Base `e3635bb2a`.

## 2026-12-18 — Corporate audit: record project mutation outcomes

Exact Corporate middleware and ASP.NET route contexts verified 28/28 focused checks versus 23/28 on the base, including existing Chat and media decisions. Only fixed outcome details are logged. Full Core host, real audit storage, project execution and Windows NOT RUN.

Base `5005200eb`.

## 2026-12-18 — BIC-10: index spaced Java and Kotlin explicit imports

Exact qualified imports with horizontal dot spacing now resolve to the existing owner; Kotlin aliases, case, malformed syntax and excluded package wildcards retain existing behavior. Topology-only refresh preserves IDs and manual links. Actual index and isolated SQLite replay: 32/32 versus 30/32. Native editor, LSP, 50k benchmark and full build NOT RUN.

Base `4e9646e0f`.

## 2026-12-18 — Authorized downloads: require whole managed artifact responses

The shared whole-file pinned downloader rejects partial or nonfinal HTTP success before reading content. Exact size, SHA-256 and publication checks are unchanged. Actual downloader with inert HTTP and disposable file tests: 24/24 versus 21/24. Real network, Windows and runtime installation NOT RUN.

Base `46bb4492e`.

## 2026-12-18 — BIC-16: keep the current manual model visible within the quick picker limit

The compact Chat list takes one inventory snapshot, preserves favourite priority, reserves a visible position for the installed active manual model, and uses no more than twelve entries. Overflow preferences do not suppress available choices. Exact picker policy and preference regressions: 21/21 versus 13/21. Native WinUI, active Core, real inference and AUTO NOT RUN.

Base `4e4b42cc8`.

## 2026-12-18 — BIC-13: use monotonic time for voice recording duration

Changing the system clock no longer changes the minimum duration decision, elapsed display or Chat recording limit. Recorder ownership and transcription behavior remain unchanged. Actual recording policy and ChatVoice regressions: 45/45 versus 44/45. Native microphone, WinUI and suspend/resume NOT RUN.

Base `95f1da7e2`.

## 2026-12-18 — PRX-AUTO: compare gained and lost indirect prerequisite positions

Saved-version comparison now lists indirect prerequisites reached or lost across two saved versions, excluding inputs used directly in either snapshot. It compares positions only, does not reveal goals, edit or run. Exact editor and focused regressions: 75/75 versus 73/75. Native WinUI and live workflow NOT RUN.

Base `6bf369bcc`.

## 2026-12-18 — BIC-16: check destination and backend readiness before recommending a starter

Onboarding and empty Chat no longer recommend a fresh exact noninstalled discovery row with an explicit disk, quota or backend refusal. Installed, legacy and manual browse remain available. Exact source-linked presenter/picker regressions: 106/106 versus 103/106. Native WinUI, actual storage/runtime, live download and AUTO NOT RUN.

Base `33c38fe74`.

## 2026-12-18 — BIC-08: preserve documents when managed reranking is incomplete

A managed reranker with missing or nonfinite scores no longer silently drops documents. The original bounded retrieval order, complete rankings and cancellation semantics are preserved. Exact source-linked reranker and retrieval regressions: 14/14 versus 11/14. Native provider, live RAG and Windows NOT RUN.

Base `332382558`.

## 2026-12-18 — BIC-16: do not overwrite a manual draft during first-run refresh

The guided callback captures both current draft text and edit revision before refreshing. A changed or reverted manual edit blocks the delayed query and preserves the draft. Actual extracted handoff with inert UI/refresh: 5/5 versus 2/5. Native WinUI, live publisher, download and AUTO NOT RUN.

Base `2a0a50b9c`.

## 2026-12-18 — Same-chat comics: support standalone dialogue endings

Literal comic ending edits accept matching straight, curly or angle quotation marks around one standalone sentence, and can revise that ending later in the same draft. The prefix and panels stay unchanged; embedded or multisentence final dialogue refuses. Exact source-linked command and saved suffix replay: 35/35 versus 30/35. Native Chat and rendering NOT RUN.

Base `9ec8084ba`.

## 2026-12-18 — BIC-15: bound the portable backup manifest separately from data

The shared ZIP guard caps declared and expanded manifest bytes at 64 KiB, including case aliases, and portable restore rechecks before deserializing. Bulk limits and backup format stay unchanged. Actual guard with disposable ZIP and existing focused tests: 9/9 versus 7/9. Native backup and restore, Windows and the large archive test NOT RUN.

Base `ff983687f`.

## 2026-12-18 — BIC-16: retire first-run selection after a manual search

An admitted manual Model Hub search clears the prior onboarding hint before showing results, even if the new query is empty or fails. The generation-bound automatic handoff and blocked searches retain their state. Exact search handler with inert UI/transport: 7/7 versus 4/7. Native WinUI, live publisher, actual download and AUTO NOT RUN.

Base `ba936d198`.

## 2026-12-18 — BIC-16: preserve exact quantization intent in first-run handoff

The Model Hub no longer substitutes a different quantization or an arbitrary equal-label set after an explicit first-run hint. A missing, incomplete or ambiguous match leaves the default unselected with manual review guidance. Actual split-set presentation and wiring regressions: 267/267 versus 263/267. Native WinUI, live publisher, actual download and AUTO NOT RUN.

Base `b20c07e6f`.

## 2026-12-18 — Playnite: recover from controller inventory faults

An unexpected local controller inventory error is shown as unknown, not absent. The exact current Settings visit is required and retry remains available. Actual handler with inert probe: 6/6 versus 2/6; controller observation regressions 11/11. Native WinUI, Playnite and physical controller NOT RUN.

Base `c8bb0b7a3`.

## 2026-12-18 — BIC-03: reject incomplete successful benchmark responses

Partial or nonfinal HTTP success cannot contribute a benchmark receipt, even when the response appears syntactically complete. The exact production transport compiled and executed in PowerShell with inert HTTP: 20/20 versus 17/20. Live provider, Windows and matched physical benchmark NOT RUN.

Base `d07df9562`.

## 2026-12-18 — BIC-05: require explicit canonical buffered tool arguments

The Ollama translator refuses missing arguments and case-ambiguous proposal fields. A valid explicit empty object, offered function names and exact IDs still round-trip. Actual buffered translator and managed streaming/format regressions: 225/225 versus 219/225. Full SSE pump, live callers/runtime, WinUI and Windows NOT RUN.

Base `e20fa666c`.

## 2026-12-18 — Corporate: audit media workflow registry changes

The exact media and ComfyUI registry import, save and delete routes now report fixed HTTP outcomes without graph bodies, IDs or execution claims. Preview and read-only routes stay outside this audit category. Actual middleware with synthetic ASP.NET contexts and regressions: 22/22 versus 18/22. Live API, native WinUI, ComfyUI and audit anchoring NOT RUN.

Base `f7edf0df4`.

## 2026-12-18 — BIC-16: combine repository and GGUF terms in local catalogue search

Case-insensitive terms may match the repository or GGUF path, all within the selected cohort. Read-only history uses the same filter without restoring candidate actions. Exact pager and cohort regressions: 47/47 versus 45/47. Native WinUI and live publisher NOT RUN.

Base `93572ed4c`.

## 2026-12-18 — BIC-06: keep Saved Symbols search Enter bound to focused scope

The three Saved Symbols fields leave modified, repeated and unavailable Enter events alone instead of claiming them. The exact focused field, current dialog and idle action are required; clicks retain existing guards. Actual extracted handlers with inert controls: 48/48 versus 9/48 plus exact wiring PASS. Native WinUI, keyboard and DPI NOT RUN.

Base `7fd1f60dc`.

## 2026-12-18 — Interactive Chat: accept clock positions in video review

Start, End and Frame position accept minutes and seconds with optional dot or comma milliseconds. End-boundary, unmodified original, text undo, duration grammar and signed shift remain unchanged. Exact production video policy and regressions: 200/200 versus 198/200. Native WinUI, decoder and export NOT RUN.

Base `8f0cdeafd`.

## 2026-12-18 — BIC-16: align first-model recommendation with guided publisher review

Onboarding and empty Chat no longer preselect a discovered noninstalled candidate when cached, expired, unpinned or unverified. Installed and legacy choices and explicit browsing retain existing behavior. Actual presenter and guided selection regressions: 102/102 versus 97/102. Native WinUI, live discovery, actual application/download and AUTO NOT RUN.

Base `c23a52ca0`.

## 2026-12-18 — BIC-11: price tool-template overhead in unverified MCP rounds

When rendered counting is unavailable, the final MCP admission uses at least the existing fixed template/tool-wrapper allowance before dispatch. Ordinary estimated input-token API and exact counts are unchanged. Exact extracted admission and in-memory protocol writer replay: 31/31 versus 30/31. Native tokenizer, live tools and full MCP loop/Windows NOT RUN.

Base `a5fde41ae`.

## 2026-12-18 — Same-chat comics: recognize common separators in literal ending commands

A horizontal space before the colon or a full-width colon still enters the local literal ending editor in normal Chat. Explicit malformed multiline or over-spaced separators are refused locally and cannot fall into a model route. Existing exact saved predecessor and panel preservation remain. Source-linked parser and saved-suffix regressions: 28/28 versus 23/28. Native Chat and rendering NOT RUN.

Base `4f47e3932`.

## 2026-12-18 — BIC-16: offer distinct repositories in the Simple Trending picker

The explicit batch picker retains existing publisher priority and exact file proof, offering one eligible file per repository before spare variants. The default comparison and manual selection limits are unchanged. Exact picker and cohort replay: 45/45 versus 44/45. Live publisher/Core, WinUI, GPU and AUTO NOT RUN.

Base `0a47db4de`.

## 2026-12-18 — BIC-07: require a whole signed manifest response

Published signed manifest retrieval now rejects partial or other non-200 success responses before reading the body. Byte count, digest, signature and informational fallback behavior are unchanged. Actual update client and inert-response regressions: 31/31 versus 28/31. Live publisher, download, Windows and installer NOT RUN.

Base `27d2f49db`.

## 2026-12-18 — BIC-04: do not infer VRAM release from unbound multi-GPU maxima

The shared used-memory sample accepts one nonnegative observation only. Multiple or partially unreadable device rows cannot attest release, and free-memory fit estimates and owned-process checks are unchanged. Actual verifier with inert CLI output: 21/21, including seven new parser cases; parent 9/14 on comparable entrypoint cases. Windows, actual GPU and hot-plug NOT RUN.

Base `390ede265`.

## 2026-12-18 — BIC-16: show verified publisher order in Trending

Advanced Model Hub Trending ranks exact current observations by publisher feed position. Stale, failed, unranked and legacy rows never acquire a fabricated rank. Other views, Simple decisions and authorities remain unchanged. Exact pager and cohort replay: 44/44 versus 43/44. Live publisher, WinUI and AUTO NOT RUN.

Base `ff92ca1e0`.

## 2026-12-18 — Incognito: block OkHttp replay of a private prompt

The Android private request preserves its content type, size and body while forbidding post-send library replay. Exact production Kotlin plus OkHttp 4.12 on synthetic loopback: 16/16 versus 14/16; a private HTTP 503 with Retry-After zero transmitted once, ordinary positive control still retried. App-level connection routing is unchanged. Android device, paired PC and Windows native NOT RUN.

Base `427d5c209`.

## 2026-12-18 — BIC-09: navigate directly to an exact saved diff match

A one-based match number jumps within the bound saved search and retains its query, file, side, case and context. Invalid numbers do not act; the search does not open source files or apply changes. Actual saved snapshot and wiring tests: 93/93 versus 91/93. Native WinUI and live editor review NOT RUN.

Base `59fbdcb87`.

## 2026-12-18 — BIC-16: recheck the completed job before showing the shortlist

A Simple comparison displays its result only after reobserving the exact completed evaluation and ownership scope following the shortlist read. This adds one bounded read-only status check and no dispatch or authority change. Exact source-linked comparison and cohort regressions: 200/200 versus 196/200. Live Core, Windows and GPU measurements NOT RUN.

Base `2ec66133f`.

## 2026-12-18 — BIC-10: resolve Java static wildcard imports to the unique owner

Java static on-demand imports now track their exact unambiguous owner type rather than member names; package wildcards remain excluded. An incremental topology-only refresh preserves entity IDs and manual links. Actual index and disposable SQLite test replay: 30/30 versus 29/30. Native editor, Java LSP, 50k benchmark and full build NOT RUN.

Base `25799f76d`.

## 2026-12-18 — PRX-AUTO: keep saved workflow inspection headers literal

Saved step and role labels escape exceptional line and formatting controls rather than drawing extra metadata rows. Ill-formed text refuses inspection. Valid multiline goals and saved data are unchanged. Exact source-linked editor and saved-version regressions: 73/73 versus 67/73. Native WinUI and live workflow NOT RUN.

Base `5dd1b60de`.

## 2026-12-18 — BIC-16: bind NoWinner to the current measured pair

The Simple manual adoption review accepts a measured negative only with the exact challenger pin and matching negative interpretation, after reobserving unchanged recommendation state on the same Core. Positive promotion, confirmation and AUTO are unchanged. Exact source-linked review replay: 54/54 versus 49/54. Live Core, WinUI, GPU and actual pair measurement NOT RUN.

Base `1e22cfa1f`.

## 2026-12-18 — BIC-08: honor cancellation before managed search fallback

Managed search observes caller cancellation before fallback, between provider-specific rows and during scoring. A keyword-only fallback without searchable terms no longer opens the index. Exact extracted retrieval replay: 11/11 versus 8/11 against inert SQLite admission. Native-inference and ANN operations are not preempted; live RAG, Windows and full build NOT RUN.

Base `ab071e52a`.

## 2026-12-18 — BIC-13: keep private launch details out of prewarm status

Unexpected synchronous and asynchronous ComfyUI prewarm failures now expose a fixed outcome; known launch outcomes, cooldown and timing remain unchanged. Actual service/coordinator with inert launches: 24/24 versus 22/24. Live launch, Windows, physical GPU and 4B eviction NOT RUN.

Base `48c488f9f`.

## 2026-12-18 — BIC-16: bind evaluation start replies to HTTP status

Simple and Trending share the exact start response parser. Only HTTP 202 with one canonical nonzero job ID is accepted; exact conflict and attested unavailable replies use separate refusal lanes. Malformed or ambiguous replies remain unconfirmed. Exact production transport and in-memory HTTP replay: 58/58 versus 48/58. Live Core, Windows, GPU and AUTO NOT RUN.

Base `9e227eab9`.

## 2026-12-18 — STL from Chat: accept hundredths in build-volume inspection

The local fit check accepts two decimal places with dot or comma, remains strict about grouping, preserves unrounded decisions for the two orientations and displays signed per-axis clearance. Source-linked comparison and real synthetic geometry: 27/27; the three new positive fit cases fail on the starting code. Native WinUI, slicer and printing NOT RUN.

Base `6b6e4cb94`.

## 2026-12-18 — Media catalogue: isolate ancillary publisher-tree metadata

Across paged repository listings, ancillary files keep inventory names but do not supply a checkpoint pin or invalidate an unrelated one. Runnable safetensors, GGUF and ONNX remain under exact path/size/hash rules. Exact provider and inert paged HTTP replay: 24/24 versus 21/24 at the starting code. Live publisher, download, Windows and rendering NOT RUN.

Base `3d3b8b5ce`.

## 2026-12-18 — BIC-16: preserve unconfirmed Simple evaluation dispatch

The Simple evaluation entrypoint requires a nonzero exact job GUID without refusal for acceptance. Mixed replies and refusals for a retired review stay unconfirmed without a repeat dispatch. Exact production entrypoint replay: 45/45, versus 41/45 at the starting code. Live Core, Windows, GPU and AUTO NOT RUN.

Base `aa90d4ffb`.

## 2026-12-18 — Playnite: align Switch visibility and controller focus with review

Launcher Switch now uses the same exact session review for visibility, enablement and existing focus rescue. Older Core and invalid exact session identity do not offer an action guaranteed to refuse. Exact entrypoint extraction and focus wiring replay: 10/10 versus 6/10 with inert controls. Native WinUI, Playnite, Core and physical controller/TV NOT RUN.

Base `7038999c8`.

## 2026-12-18 — Same-chat comics: preserve typographic spacing in literal ending edits

Literal ending edits accept horizontal Unicode spaces without rewriting the preceding narrative or panels. Ambiguous punctuation and vertical separators are still refused. Independent exact source-linked replay: 23/23, versus 20/23 on the starting code. Native Chat and live rendering NOT RUN.

Base `7aefd5dfc`.

## 2026-12-18 — BIC-16: isolate ancillary metadata during exact model discovery

Exact discovery no longer drops a verified GGUF over unrelated README or non-runnable companion size/hash metadata; contradictory runnable file metadata still refuses the lookup. Exact source-linked discovery replay 46/46 versus 44/46 with inert HTTP. Live Hugging Face, Windows, model Use and AUTO NOT RUN.

Base `fb7f9669f`.

## 2026-12-18 — PRX-AUTO: refuse malformed saved goals before preview and enqueue

The normal saved workflow and draft paths now share goal encoding checks, including per-step previews. Independent exact editor and contracts replay: 28/28 versus 26/28 on the starting code. Native WinUI, live Core and workflow execution NOT RUN.

Base `e098f2a06`.

## 2026-12-18 — BIC-11: refuse nonpositive exact input token counts

The input-count API falls back to the existing estimate and basis when the runtime returns zero or a negative number. Independent exact endpoint extraction with in-memory ASP.NET response: 10/10 versus 8/10. Real tokenizer, provider and Windows NOT RUN.

Base `ab246a3a0`.

## 2026-12-18 — BIC-16: isolate ambiguous optional publisher ranking fields

Exact duplicate optional recency or popularity fields no longer discard independently verified file metadata. Identity, architecture and permission checks remain unchanged. Independent source-linked discovery replay: 43/43 versus 41/43 with inert HTTP. Live provider, Windows, exact Use and AUTO NOT RUN.

Base `08713ebf3`.

## 2026-12-18 — BIC-13: preserve independently valid Gallery metadata

Invalid-type, negative or nonfinite artifact measurements no longer discard unrelated valid metadata or display an invalid number. Independent source-linked Gallery mapper replay: 5/5 versus 0/5 at the starting code. Native WinUI, file inspection and rendering NOT RUN.

Base `a1b26820c`.

## 2026-12-18 — Corporate: audit revision-scoped indexing pause and resume

Corporate audit recognizes the exact pause-run and resume-run route templates with fixed outcomes and no request data. Independent source-linked middleware and regressions: 14/14 versus 12/14 at the starting code. Full HTTP and Windows NOT RUN.

Base `fe2bc5690`.

## 2026-12-18 — BIC-10: recover whitespace-separated Java static imports

The existing JVM import graph canonicalizes legal horizontal whitespace in named Java static imports and refreshes the topology without reprojection. Independent source-linked JVM and C++ topology replay using real SQLite: 29/29 versus 28/29 with aligned epoch expectations. Native Windows and 50,000-file benchmark NOT RUN.

Base `82baaf07a`.

## 2026-12-18 — BIC-06: do not claim modified workspace navigation arrows

Both window routing paths now reserve sidebar navigation for unmodified arrows. Independent exact extracted handlers with inert focus checks: 12/12 versus 6/12. Physical keyboard, WinUI and DPI NOT RUN.

Base `110bbca7a`.

## 2026-12-18 — BIC-16: require a whole publisher architecture value

Discovery no longer accepts a terminal line break as valid architecture evidence. Independently verified file metadata stays separate. Independent source-linked discovery replay: 41/41 versus 40/41 with inert HTTP. Live publisher, native profiling, exact Use and AUTO NOT RUN.

Base `a881a1ae9`.

## 2026-12-18 — BIC-08: revalidate pinned-document source admission after reading

Project pin resolution now uses the existing enabled-document registry generation before and after the bounded index read. Independent replay with actual SQLite registry and controlled index callback: 3/3 versus 2/3 previously. The checked-in integration regression, native UI and live retrieval were not run here.

Base `49a312a04`.

## 2026-12-18 — BIC-04: distinguish a telemetry abort from transition cancellation

The Gaming VRAM verifier treats provider-local cancellation as unavailable unless the actual sampling token was cancelled. Independent managed verification replay: 16/16 versus 14/16 on the exact starting code. Native Windows, VRAM and Playnite NOT RUN.

Base `581ea875f`.

## 2026-12-18 — BIC-13: refuse unapplied deformation in exact GLB preview

Selected-scene paths now refuse unsupported deformation and GPU instancing before returning exact dimensions. Independent source-linked preview and conversion fixtures: 53/53 versus 49/53. Native WinUI, actual renderer and saved copies NOT RUN.

Base `57c224de3`.

## 2026-12-18 — Playnite: refuse incomplete hot-plug display rows

The TV observation gate and final live check treat missing display information as unknown, not as an absence or a trigger. Independent managed gate replay: 127/127 versus 125/127 at the start. Native Windows display, TV hot-plug and Playnite launch NOT RUN.

Base `ac68d3309`.

## 2026-12-18 — BIC-08: honor cancellation while extracting JSON documents

The JSON extractor checks cancellation after encoding detection and stream reads and while parsing lines and tokens. Independent production extractor and sink replay: 7/7 versus 5/7; both last-read JSONL/NDJSON cases failed before. Live indexing, native Windows and full build NOT RUN.

Base `afc1072d6`.

## 2026-12-18 — Windows preflight: distinguish installed RAM and reported interconnect

Opt-in inventory separates installed and Windows-visible memory, and records the cable type only as an operator report. Build, dedicated VRAM, driver and runtime remain unobserved by this helper. Ten PowerShell checks cover inert inventory and the actual non-Windows entry. Native host and acceptance NOT RUN.

Base `7cc565f1a`.

## 2026-12-18 — BIC-16: require a usable local model observation

Discover speed and shortlist share the local observation check before accepting a managed model pin. Independent source-linked Model Discover policy replay: 296/296 versus 292/296 at the start. No provider, native profiling, exact Use or AUTO run.

Base `f2faf7f0b`.

## 2026-12-18 — BIC-09: opt-in case-insensitive saved diff search

The saved diff viewer adds a local Ignore case option that clears old results and preserves selected file, side, page binding and original lines. Independent source-linked replay: 91/91; prior exact parser with compatible inert UI fixture: 90/91. Native WinUI, project files and Apply NOT RUN.

Base `e18ca9b33`.

## 2026-12-18 — BIC-07: require a whole MSI response before staging

The signed MSI download path checks the response envelope before opening its body. Existing signed size/digest checks and staged promotion are unchanged. Independent extracted production policy replay: 9/9 versus 4/9, using inert HTTP responses. Live download, cert, installer and Windows NOT RUN.

Base `b39c11dd7`.

## 2026-12-18 — BIC-16: align individual speed eligibility with exact publisher identity

Discover refuses auxiliary and split-looking files and local basenames that differ from the publisher leaf. Independent focused policy replay: 40/40 versus 34/40. Broader isolated policy replay: 289/292 versus 283/292, with three identical baseline assertion failures; not a full suite certificate. No provider, native profiling, exact Use or AUTO run.

Base `eed91078d`.

## 2026-12-18 — Incognito: refuse hidden predecessors in desktop retained writes

Desktop branch preservation now checks the existing row's privacy boundary before deserializing it. Ordinary retained predecessors and new conversations remain supported. Independent replay of the exact previous-load method and privacy parser against isolated SQLite: 11/11 versus 8/11 previously. Native history UI, portable backups and physical device pairing NOT RUN.

Base `65bfce1b6`.

## 2026-12-18 — BIC-11: price boolean tool schemas without indexing scalar nodes

The XML-style estimate and intact compact tool schema now coexist for boolean schemas rather than failing before dispatch. Independent source-linked estimator and planner replay: 10/10 versus 7/10 at the starting code. Live provider, full project build and Windows NOT RUN.

Base `f8938635b`.

## 2026-12-18 — PRX-AUTO: highlight changed indirect prerequisites in saved review

The bounded saved comparison reports indirect-only prerequisites whose stored text or wiring changed, alongside existing direct notices and without exposing values by default. Independent source-linked saved-version comparison: 26/26 versus 21/26 at the start. Native WinUI, actual Core workflow and execution NOT RUN.

Base `03210bc12`.

## 2026-12-18 — BIC-05: refuse contradictory buffered thinking

Requested buffered thinking must have canonical typed provider fields without conflicting trace values. Errors expose no trace text; opt-out, equal aliases and streaming are unchanged. Independent source-linked endpoint replay: 207/207 versus 203/207 at the starting code. Native clients, live provider, inference and Windows NOT RUN.

Base `0b49f8995`.

## 2026-12-18 — BIC-16: prepare disposable file custody fixtures

Trusted local validation can prepare a known reviewed digest, a one-byte mismatch with identical metadata, and a synthetic file held by a local writer. Independent PowerShell replay passed eight local filesystem and cleanup checks. The production route, actual GGUF, Windows filesystem behavior and AUTO were not exercised.

Base `08f776307`.

## 2026-12-18 — Normal Chat: replace only the comic ending

The ordinary saved conversation accepts a bilingual literal final-sentence edit without adding a Story control or requiring inference. Local checkpoint validation binds the exact prior draft and permits only the new request and text revision, preserving previous material. Independent source-linked parser and suffix tests: 16/16; the six comparable parser cases were all red before. Native WinUI, actual UI checkpoint integration and rendering NOT RUN.

Base `8c2e3e264`.

## 2026-12-18 — BIC-13: require valid transforms for selected-scene GLB dimensions

Preview and conversion reject malformed transform component counts, nonfinite values, invalid unit rotations, nonaffine matrices and simultaneous matrix/TRS before presenting exact bounds for the selected scene. Independent source-linked preview and conversion replay: 49/49 versus 42/49 at the start. Native WinUI, renderer and save NOT RUN.

Base `6b06025cd`.

## 2026-12-18 — BIC-16: reject ambiguous passive revalidation fields

Passive revalidation rejects case aliases of a previously present field before deserializing and validating the stored request. Independent exact-store replay using temporary files: 4/4 versus 1/4 at the starting code. Live provider, Windows file custody, activation and promotion NOT RUN.

Base `5096fd7f0`.

## 2026-12-18 — BIC-10: qualify exact ranked hits in the 50k benchmark

Benchmark precision now checks the same row's repository, path, rank, positive line and identifier boundary. Cohort receipt version three refuses historical substring-scored results. Independent managed scoring replay: 7/7, versus 1/7 for the exact prior score logic; PowerShell verifier: 82/82 synthetic receipt checks. The 50,000-file corpus, parser workers, performance and native Windows are NOT RUN.

Base `f22b5759a`.

## 2026-12-18 — Corporate: audit Computer Use approval requests

Corporate audit records the same fixed outcome for the two exact Approve once paths, pseudonymizes actors and does not read request data. Independent source-linked ASP.NET middleware and category replay: 26/26, versus 21/26 on the exact starting code. Full HTTP handler, paired transport, Windows and signed action receipts NOT RUN.

Base `81471556e`.

## 2026-12-18 — BIC-16: require a complete publisher metadata response

The exact and cohort publisher metadata reader rejects unsolicited partial or contradictory byte envelopes before accepting a file pin. Independent source-linked discovery replay with inert HTTP responses: 39/39, versus 35/39 on the exact starting provider. No network request, model download, Windows custody, promotion or AUTO acceptance was run.

Base `015a0cff5`.

## 2026-12-18 — BIC-08: preserve UTF-8 at the bounded text sample boundary

The standard fast UTF-8 validator checks the complete sample, with a bounded incomplete-scalar proof only on invalid partial samples. BOM, binary and legacy fallback stay intact. Independent exact managed extractor with real isolated files: 6/6 vs 2/6 exact base. This does not migrate cached rows or claim native Office, full RAG or Windows performance.

Base `4b63c2b95`.

## 2026-12-18 — BIC-16: reject contradictory Advanced comparison receipts

A reviewed file pin alone is insufficient to render a positive policy margin or fetch review evidence. Capability and canonical result, reason, interpretation and authority must agree; ordinary NoWinner remains available. Independent exact managed presentation policy: 9/9 vs 4/9 comparable prior guard. Live Core, native UI, candidate custody, promotion and AUTO NOT RUN.

Base `5597a8db9`.

## 2026-12-18 — BIC-13: reobserve the Gallery video source before presenting a thumbnail

Both cache-hit and newly extracted thumbnail paths now reobserve the source after awaited work. The managed policy refuses replaced/deleted metadata and does not claim cryptographic byte custody. Root replay of exact policy with disposable local files: 9/9 (8/9 comparable prior behavior). Native WinUI, Windows thumbnail provider and actual decoder NOT RUN.

Base `bf68b6b88`.

## 2026-12-18 — Controller Live: use a baseline before announcing a new button press

A pressed first sample or changed raw button count updates current held state but cannot create a last-touch event; valid same-layout transitions still do. Independent exact managed model and wiring replay: 77/77 vs 75/77 exact base. Native WinUI, physical controller, HID and Playnite NOT RUN.

Base `b88ca72a1`.

## 2026-12-18 — Android Incognito: refuse shared route metadata in the private stream

The dedicated private parser rejects any shared routing/context event before consumer delivery or [DONE] acceptance. The ordinary parser and supported raw local frames are unchanged. Independently replayed exact managed Kotlin/JUnit: 10/10 vs 9/10 comparable base. Live Core, physical Android/Windows pairing, private records and backup NOT RUN.

Base `a51c88ca3`.

## 2026-12-18 — BIC-16: pause discovery result publication when Gaming becomes active

Gaming is reobserved after provider completion and immediately before successful publication; refused/failure/cancellation branches do not touch cooldown while Gaming is observed active. This does not recall an already-admitted request. Independent actual discovery service and JSON store replay: 9/9 vs 4/9 exact base. Native Gaming, actual publisher/HTTP, SHA-at-Use and AUTO NOT RUN.

Base `8f7e71a9f`.

## 2026-12-18 — BIC-07: isolate concurrent MSI staging attempts and retain prior verified output

Each attempt reserves one random sibling with CreateNew and cleans only its own pending file. The signed verifier and final name stay unchanged, and cancellation is rechecked after verification before replacement. Independent exact extracted staging and real portable-file/digest fixture replay: 5/5 vs 2/5 exact base behavior. Native Windows sharing, live HTTP, MSI elevation/install/signing and release NOT RUN.

Base `4f7d2721a`.

## 2026-12-18 — BIC-16: do not certify ambiguous publisher identity or ranks

The broad feed does not look up objects with ambiguous identifier fields. Exact candidate details refuse ambiguous identity and declared architecture; optional ranking ambiguity is displayed as unknown without invalidating independent file proof. Independent actual discovery replay with inert HTTP: 55/55 vs 47/55 exact base. Live publisher, download, hardware, SHA-at-Use and AUTO NOT RUN.

Base `e994851c6`.

## 2026-12-18 — BIC-08: index only verified PowerPoint speaker-note drawing owners

Structured Office extraction now shares the existing checked drawing traversal for speaker notes, preserving visible authored text and omitting hidden or unverified pieces. A versioned prior projection requires rescan rather than being presented as current. Independent actual OpenXML SDK focused replay: 10/10 vs 8/10 exact base. Full SQLite migration, native Office and WinUI NOT RUN.

Base `f1d9ff12f`.

## 2026-12-18 — Gaming: honor the VRAM release observation deadline

A stalled async GPU probe no longer holds the verification wait open, and an observation after the deadline cannot certify VRAM release. Independent owner cancellation and final owned-process checks remain. Independent exact managed verifier replay: 14/14 vs 10/14 exact base. Native GPU/probing, actual orchestrator and gaming FPS acceptance NOT RUN.

Base `6e8b76dda`.

## 2026-12-18 — Chat media: preserve local intent for incomplete storyboard comparisons

Plain or malformed exact comparison stems keep the guidance route without admission. Valid comparisons, unrelated general questions, longer words and quoted examples are unchanged. Independent complete managed comparison test class: 42/42 vs 34/42 on the exact base. Native WinUI, actual media bytes, renderer and live provider NOT RUN.

Base `88f1e5093`.

## 2026-12-18 — BIC-03: bound successful response stream acquisition by its existing benchmark deadline

Successful stream acquisition and line reads reuse the existing budget, with prompt return even when a transport neglects cancellation. Non-redirect error and redirect handling are unchanged. Independent exact production transport with inert handlers: 17/17 vs 16/17 exact base; existing scoped comparison/evidence fixture suite 267/267 reported separately. Real provider, GPU and native Windows campaigns NOT RUN.

Base `bfda40b5c`.

## 2026-12-18 — BIC-06: admit only a current plain Enter in Documents Search

Search now marks an admitted plain Enter handled without stealing modified, repeated, stale or already busy input. Existing Click remains independent. Independent actual extracted handler replay: 20/20 vs 1/20 exact base; exact xUnit source-wiring 4/4 vs 3/4. Native WinUI, keyboard/IME, DPI and actual search transport NOT RUN.

Base `6b6501ee1`.

## 2026-12-18 — BIC-16: document the exact reviewed candidate Windows acceptance gate

The existing validation guide now separates exact reviewed selection from ordinary local selection and defines isolated positive, refusal, cancellation, superseding Manual choice and old-Core controls. It explicitly stops at NOT RUN until the dedicated route ships and gives metadata-only evidence guidance. Documentation only; native Windows, candidate custody, inference, promotion and AUTO NOT RUN.

Base `da1832d59`.

## 2026-12-18 — BIC-13: bound memory during selection-only transcription review

Reviewing a Create result for Speech now hashes the same admitted held file in chunks of at most 64 KiB, rather than loading up to 45 MiB just to discard it. Existing byte/EOF/visit checks and explicit transcription authorization remain. Independent exact managed contract replay: 16/16 vs 12/16 exact base. Native WinUI, audio decoding, local ASR and real output NOT RUN.

Base `8204517af`.

## 2026-12-18 — BIC-10: project named Java static imports to their owner type

The existing unique same-language leaf resolver now receives the owner type for explicit named Java static imports. Wildcards, ambiguous owners and commented or malformed directives stay unresolved. The additive JVM topology epoch refreshes on unchanged sync without rebuilding or mutating saved identities/manual links. Independent exact managed SQLite-backed replay: 28/28 vs 26/28 exact base. Native WinUI, LSP and the 50,000-file benchmark NOT RUN.

Base `6dc95991d`.

## 2026-12-18 — Workflows: remove an exact selected output before drafting a combined step

Combine retains the chosen order, lets the removed input be re-added, and requires the same expanded editor visit for add, remove, move and final local draft mutation. No dispatch or saved changes. Independent managed editor and actual extracted handler replay: 95/95 vs 94/95, and two handler scenarios passed versus both failing exact base. Native WinUI, saved/run workflows and external actions NOT RUN.

Base `7c8bf1633`.

## 2026-12-18 — BIC-04: strengthen the managed DXGI freshness and adapter witness regression

The exact Discover AMD/Intel test class now exercises the current sampler witness path for zero, original snapshot time, stale observations and wrong adapter identity. The obsolete inline guard string is replaced by a stricter source handoff check; production code unchanged. Independent full scoped class replay: 9/9 vs 8/9 exact base. Native DXGI, GPU and WinUI NOT RUN.

Base `d11991630`.

## 2026-12-18 — Release evidence: display valid throttled foreground diagnostics without gate credit

Diagnostic display now accepts the optional canonical invocation ID emitted by the existing foreground wrapper. Malformed and alias fields are rejected, legacy summaries are compatible, and no private ID or additional release credit is emitted. Independent actual CLI suite: 36/36 vs 35/36 exact base. Full throttled Windows suite, native acceptance, packaging and signing NOT RUN.

Base `befada215`.

## 2026-12-18 — BIC-16: bind Discover and onboarding headroom to a matching DXGI adapter

The shared managed estimator now uses the existing runtime-advisor adapter matcher before consuming a fresh Vulkan observation. Missing, mismatched, duplicate or software inventory falls back instead of certifying live dedicated headroom. Independent exact estimator and mapper replay: 76/76 vs 69/76 exact base. Native GPU/DXGI/Vulkan, model inference, SHA-at-Use and AUTO NOT RUN.

Base `13d4518ef`.

## 2026-12-18 — Chat GLB: refuse incomplete geometry from invalid selected hierarchies

Selected explicit scene preview and conversion now fail closed on invalid hierarchy paths instead of silently omitting their geometry. Scene-less malformed numeric behavior and inactive scene isolation remain unchanged. Independent exact converter and preview replay: 38/38 vs 29/38 exact base. Native Windows preview, renderer, actual export and printing NOT RUN.

Base `7cc494489`.

## 2026-12-18 — Corporate: reject ambiguous CPU runtime directory aliases

Offline startup and readiness reject case-equivalent entries at the selected CPU bundle position before probing their metadata or leaves. A higher unambiguous bundle and Standard discovery are unchanged. Independent exact managed selection/readiness replay with ordinary local files: 11/11 vs 10/11 exact base. Native Windows, real runtime, archive assembly and managed corporate acceptance NOT RUN.

Base `0d3216e2d`.

## 2026-12-18 — BIC-16: decline contradictory completion counts in candidate speed evidence

The local candidate text measurement parser no longer certifies contradictory completion subsets. Missing/null detail fields and supported zero placeholders remain compatible. Independent exact parser and production reader replay of framing cases and saved captures: 142/142 vs 136/142 exact base. Native GPU/model performance, inference, promotion, SHA-at-Use and AUTO NOT RUN.

Base `76b26d250`.

## 2026-12-18 — BIC-08: automate the portable archive portion of the paired Incognito checklist

The opt-in offline helper checks only explicitly authorized synthetic archive markers in bounded in-memory logical SQLite rows. Missing controls never prove privacy, observed private markers fail, and output contains no paths, markers or history. Independent real synthetic SQLite/ZIP CLI tests 6/6; existing paired V3 assessor 12/12. Actual export, restore, Windows and physical pair NOT RUN.

Base `872d88a25`.

## 2026-12-18 — Playnite: do not auto-launch for ambiguous unidentified TV relocation

The chosen-TV connection gate consumes an ambiguous arrival if a previously unidentified active endpoint disappears as the selected identity arrives. Unchanged companions and a verified detach and reattach retain the usual behavior. Independent exact gate and binding replay: 125/125 vs 123/125 exact base. Native Windows, hot-plug, Playnite and actual display/controller acceptance NOT RUN.

Base `7cd02538c`.

## 2026-12-18 — BIC-05: do not certify replies with unrepresentable assistant output

Buffered and SSE native Ollama translation now declares unsupported assistant refusal/audio as an error without exposing provider content; omission, null and empty refusal remain compatible. Independently replayed exact managed endpoint, translator and production pump paths: 201/201 buffered and 82/82 streamed, versus 196/201 and 79/82 on exact base. Native SDK, actual providers/runtime, inference and Windows NOT RUN.

Base `8bce41742`.

## 2026-12-18 — BIC-08: fence pre-restore folder scans against an identical restored registration

After registry replacement commits, the existing singleton RagStore refuses stale scan writes even when a backup restores identical source ID, folder and registration time. An unrelated registration mutation does not advance this restore generation. Independent exact managed/classic RagStore plus real SQLite replay: 6/6 vs 4/6 exact base. Native Windows, real embeddings, Office and backup archive import NOT RUN.

Base `1dd034afc`.

## 2026-12-18 — BIC-16: reject duplicate quality invocation identities before retention

V3 quality proof uses case-insensitive GUID identity for duplicate detection and rejects the empty GUID. A replay is refused before retention can discard its original record. Independently replayed exact managed store and real local JSON: 6/6 vs 1/6 exact base. Native Windows, runtime inference, promotion, candidate file custody and AUTO NOT RUN.

Base `fe9eba2fc`.

## 2026-12-18 — BIC-09: navigate saved additions and deletions in diff search

Saved snapshot search and navigation now recognize canonical ordinary additions and deletions, with matched absent-side markers, index values and exact complete ranges. Selective Apply and unsupported whole-view fallback stay unchanged. Independently replayed exact managed parser with real isolated Git fixtures: 90/90, versus 88/90 on the exact base parser. Apply integration, native WinUI and full build NOT RUN.

Base `58a134681`.

## 2026-12-18 — Chat media: keep invalid pinned animation requests on the local guidance path

Explicit pinned-reference animation stems with a malformed delimiter or a line break now return local usage guidance and no admitted motion. Correct single-line motions, ordinary plural text and quoted examples retain their routes. Independently replayed exact managed route and policy: 47/47 (40/47 exact base with the same tests). Native WinUI, Android, GPU, actual media dispatch and renderer acceptance NOT RUN.

Base `6499ce6f8`.

## 2026-12-18 — BIC-16: bound reviewed Trending cohort comparison rereads

Reviewed completed cohorts use the same exact receipt validation as continuation. An unconfirmed receipt does not admit comparison or start any evaluation; a bounded explicitly requested retry can recover, while contradictory exact terminal evidence retires the batch. Independent source-linked managed replay: 142/142 (138/142 comparable baseline). Windows UI, live Core/HTTP, inference, SHA-at-Use, promotion and AUTO acceptance NOT RUN.

Base `e7a6a98ba`.

## 2026-12-18 — Stage only pinned offline retrieval engines in Corporate Lite

The builder uses a fresh engine destination, permits only exact configured ONNX, tokenizer, config and vocabulary files, and checks the digest on the same exclusive staged stream before continuing. Rejects linked or deferred source evidence at preflight, occupied engine output and length/digest mismatches. Pin inventory matches the four Core manifests and existing license packaging is unchanged. Actual builder slice with inert fixture assets: 12/12 independently replayed; starting wildcard copy includes unrelated entries. The fresh Corporate CPU regression also passed. This is not a native payload/archive identity proof. Real package, native Windows, ONNX, signing and installation remain NOT RUN.

Base `2f5a8a209`.

## 2026-12-18 — Keep offline saved discoveries from becoming automatic first-model choices

The Core may retain a hardware-fit recommendation ID for cached discovery, but Chat and onboarding now distinguish that hint from an admitted local default when offline. Cached rows retain their date and explicit inspection while empty Chat opens Model Hub and onboarding keeps its local picker. No transfer or promotion authority changes. Full presenter, exact scoped selection dependencies and startup source wiring: 69/69 independently replayed versus 67/69 on the starting presenter. Native WinUI, actual offline startup and exact SHA custody at Candidate Use remain NOT RUN.

Base `0b7479a69`.

## 2026-12-18 — Retire Android private composer callbacks with their screen visit

The private edit/send/scroll admission requires the continuous mounted composition and exact composer token in addition to the prior private chat ID, display and current device identity. A former callback cannot borrow a reopened or replaced private composer. No changes to ordinary saved drafts, already accepted sends, history, backup or transport. 16/16 Kotlin/JUnit (4 exact extracted callback cases, 12 visit/wiring cases) independently replayed; exact prior predicate passes 2/4. Three whole Kotlin files parse with PSI. Android app runtime, paired phone and Windows remain NOT RUN.

Base `754464a89`.

## 2026-12-18 — Read current Word DOCM content in local folder RAG

Only the classic folder and existing managed-provider indexing path opt into reading the current Word projection of DOCM. Direct extraction and recipe allowlists do not broaden. Legacy raw rows are withheld from retrieval and evaluation until reindex; current visible text becomes searchable, removed/hidden content and an inert VBA part do not, and input bytes are unchanged. Actual linked RagStore and partials with SQLite and the Open XML SDK: 5/5 independently replayed versus 4/5 on the exact starting implementation. No real user files, macro execution, Office, native Windows, managed-model inference or complete build were run.

Base `09d7620c3`.

## 2026-12-18 — Keep a known exhausted VRAM pool distinct from unknown capacity

Optional preloads now respect a zero usable byte budget when the original pool is known positive. A reservation equal to or above that pool cannot admit optional warm models or a manual warm pin. The required model and prior raw-zero unknown fallback keep their existing behavior. Real managed planner and HotModelPoolCatalog build/preset cases with bounded temporary marker files: 12/12 independently replayed versus 9/12 on the starting planner. No GPU, loaded model, Windows or coordinated physical resource acceptance was run.

Base `ae1471b53`.

## 2026-12-18 — Keep a delayed workflow discard tied to its original visit

A continuously visible, loaded workspace and originating button, exact root and same draft slot are required for an explicit discard. Hiding or unloading the origin permanently retires the pending prompt, even on return; reentrant clicks are refused while the prompt owns the button. The kept draft remains available for a fresh explicit review, and no saved workflow, Core request or dispatch changes. Actual extracted desktop handler with inert delayed confirmation: 8/8 versus 4/8 on the starting handler, plus 1/1 actual wiring test; independently replayed. Native WinUI and full build remain NOT RUN.

Base `348454762`.

## 2026-12-18 — Bind the official GGUF review to current Internet and Gaming admission

The official owner-only exact publisher file path now honors default-off Internet and binds one captured enabled period through publisher metadata, the initial and redirected HEAD checks, and final new job insertion. Reopening Internet after revocation cannot revive that review. New admission reobserves Gaming; already queued lifecycle and separate Corporate model-download authority are unchanged. Settings displays localized typed denial with a safe generic fallback, no raw error text. Exact extracted service/transfer methods with inert HTTP and peripheral fixtures: 25/25 independently replayed versus 17/25 exact starting behavior; nine additional typed-desktop parser checks. No external HTTP, real download, hardware, native Windows or AUTO changes. Exact SHA custody at Candidate Use remains held.

Base `b0f9da75b`.

## 2026-12-18 — Bind active Corporate role writes to the reviewed pairing and policy

Reuse the staged role commit and its lock order. Under the role gate, compare the pre-write review's exact explicit/default decision and rule revision; around final publication only, check the exact healthy, unexpired pairing registry generation and creation identity. Detach and audit remain outside the pairing gate. The desktop uses a distinct owner-only route and never falls back to the legacy write; existing generic handling is unchanged. This covers the pre-write review, not the initial displayed list or crash durability. Exact role store, registry, managed edit and temporary fixture files: 56/56 independently replayed; baseline generic write passes only one of seven comparable concurrent-change cases. Real HTTP hosting, WinUI and physical Corporate pairing remain NOT RUN.

Base `05aa86d54`.

## 2026-12-18 — Keep Playnite controller selection bound to its first image path

The first fully qualified, lexically normalized image path binds the observed game PID and start generation under the tracked Playnite root. A contradictory or currently unreadable image path is not a controller candidate; no profile is selected through that observation. Previously unknown paths can bind on the first qualified read, and a distinct generation still owns separate evidence. Ordinary Gaming, restoration and the existing immediate controller receipt checks are unchanged. Source-linked tracker and inert process fixtures: 52/52 independently replayed versus 50/52 on the starting tracker. Native Windows, real process observations, Playnite and physical controller remain NOT RUN.

Base `2134364df`.

## 2026-12-18 — Preserve the Ollama thinking-to-answer stream transition

An upstream event can carry the last visible reasoning fragment and the first answer fragment together. Keep the two separate native frames and emit them in the order expected by the official Ollama streaming examples (https://docs.ollama.com/capabilities/thinking#stream-the-reasoning-trace). Chat and Generate preserve enabled or suppressed thinking, answer text and probabilities, and terminal metadata. Actual managed translator and extracted production SSE pump: 79/79 independently replayed versus 75/79 on the starting translator. Live clients, inference, real provider transport, GPU and Windows remain NOT RUN.

Base `9c917ab23`.

## 2026-12-18 — Reject an obsolete signed update before transfer

The existing download action authenticates the reviewed envelope first, then admits only a canonical ProductVersion strictly newer than the running application before staging or HTTP. This is separate from the elevated helper's check of the installation. Actual managed AppUpdateClient and signed-update sources with inert host collaborators: 9/9 scoped cases, independently replayed; the prior entry lacks the action-level guard. No real transfer, signing, MSI execution, elevation or Windows acceptance was run.

Base `9127b6623`.

## 2026-12-18 — Keep a rejected benchmark request from waiting on its body

When response headers already establish a failed status, the campaign records the numeric code and a fixed inconclusive reason without asking the HTTP content for unbounded or sensitive diagnostic text. Redirect and success handling and winner rules are unchanged. Actual embedded transport with inert handlers: 15/15, independently replayed, versus 12/15 on the starting script; 267/267 cell and comparison regressions in the worker review. Real providers, same-host timing and hardware remain NOT RUN.

Base `1da5f8a39`.

## 2026-12-18 — Keep keyboard shortcuts and Help handoff on their exact paths

Only exact admitted Ctrl+N, Ctrl+M and F1 shell commands are claimed. Ctrl+M keeps the Gaming-only guard even if toggle visibility is stale. F1 cannot disturb an already-owned modal; the existing Help secondary action releases its own overlay first, then rechecks the original root and normal modal gate. Plain Close keeps its existing focus path. Source-linked handlers with inert controls and actual source wiring: 20/20, independently replayed; stale visible Gaming and failed-show retry reproduced against the earlier intermediate, and the old Help ordering fails two targeted checks with the new gate. Native keyboard, WinUI/FlaUI and 100/125/150 percent DPI acceptance remain NOT RUN.

Base `4d450d8ba`.

## 2026-12-18 — Reach saved diff matches beyond the first 128

The existing Previous and Next buttons can navigate every admitted literal match including #129 and later in the same file. Each 128-result page uses the same immutable snapshot, exact side and scope; the ordinal, old/new line and context belong to the selected record. No Git operation, workspace file read or Apply. Source-linked managed checks: 80/80 plus one exact dialog-handler replay with inert controls, independently replayed. That handler previously stopped at #128. Actual WinUI, project review and keyboard acceptance remain NOT RUN.

Base `81ad48e04`.

## 2026-12-18 — Keep tokens unknown when a stream reports ambiguous usage aliases

Distinguish a missing usage object from an alias-only or conflicting report. A contradictory usage envelope or count field neither hides the answer nor becomes trustworthy after a later canonical envelope in the same route. A different route retains its own accounting eligibility. Exact shared reader and bounded SSE replay: 55/55 cases, independently replayed, versus 50/55 on the starting sources. Native provider behavior, full build and Windows remain NOT RUN.

Base `3883c74b8`.

## 2026-12-18 — Record paired Incognito exclusion from portable backups

The V3 metadata-only operator checklist adds the actual Windows portable export pathway in an isolated synthetic profile after ordinary phone and Windows turns reach the desktop. Both ordinary controls must appear in the same test archive; observing a private turn from either origin fails even when a control is unavailable. Old records keep their findings but do not cover the added phase. Python CLI and fixtures: 12/12, independently replayed. The assessor neither opens an archive nor authenticates any observations. Real pairing, Windows export, archive inspection and restore remain NOT RUN.

Base `f1b1b6de9`.

## 2026-12-18 — Navigate to exact Go package variable declarations

Extend the bounded Go projection to supported standalone and grouped package variables and each actual physical name, not local or blank names. This is a conservative syntactic projection, not Go type checking or LSP. Refreshing an unchanged file at the previous Go epoch appends new symbol rows without replacing older IDs or manual relations; editing the file withdraws the obsolete location. Actual saved-symbol reads over SQLite and exact source-linked matcher: 31/31, independently replayed, versus 29/31 on the starting sources. Native WinUI, real LSP and 50,000-file benchmark remain NOT RUN.

Base `732b767d4`.

## 2026-12-18 — Exclude case-censored attempts from quality reliability wins

A profile-matched saved evaluation with a per-case truncation flag or length finish can no longer raise General Chat reliability because the aggregate omitted truncation. It stays in the attempt denominator; an ordinary noncritical failure can still meet the preset threshold. Exact cohort methods, real temporary JSON ledger and current quality contracts: 3/3 focused cases versus 2/3 against the starting method body. No change to discovery, authority, launch or schema. Native Model Hub, real inference, promotion, speed and provider acceptance remain NOT RUN.

Base `e8b82d57c`.

## 2026-12-18 — Let embedding followers cancel a shared cold-load wait

The ordinary embedding and strict batch entry points carry the original token through admission and shared cold-load wait. A follower releases its own borrow without settling the shared task; the service keeps ownership of an admitted load. An ordinary absent-engine failure still returns the normal fallback. Exact source-linked methods and inert native seams: 2/2 focused cases, independently replayed, versus 0/2 on the exact starting source. Native ONNX, API/RAG integration, GPU, Windows and the full suite remain NOT RUN.

Base `1de92f4e8`.

## 2026-12-18 — Extract fetched Corporate CPU runtime from the checked opened archive

The fetched packaging path does not trust a prior tag-named expansion. It holds one read stream for the existing recognized digest and exact extraction into a fresh verified scope, then observes the selected source and cleans only the owned temporary folder subject to local metadata checks. Inert exact builder/source checks passed 27/27, including a neutral held-path replacement and changed digest refusal; full PowerShell/C# syntax and release-plan contracts passed 7/7. This is not a Windows sharing or atomic identity proof. No native package, download, install, runtime, signing or publishing ran.

Base `904321edc`.

## 2026-12-18 — Bound Vulkan reuse by elapsed time as well as UTC evidence

The ordinary listing and DXGI inventory retain existing UTC guards and have an additional monotonic upper bound. An in-window wall-clock value cannot resurrect elapsed expiry, while exact populated and empty lifetime boundaries remain admitted. Seven scoped real selector fixtures passed; the prior policy with only test-specific wall clock injection passed four. Complete C# syntax and release-plan contracts passed 7/7. No native Windows/Vulkan/eGPU, hardware control or full build ran.

Base `c4f613b8e`.

## 2026-12-18 — Do not reuse a Vulkan cache observation from the future

The ordinary listing and DXGI inventory share a nonnegative UTC-age check. A clock rollback behind the observation no longer reuses an obsolete populated or empty listing. Existing lifetimes, cooldowns and separate native evidence are unchanged; this is not a full monotonic time refactor. Four exact selector/cache cases passed vs two on base, both C# files parsed cleanly and release-plan contracts passed 7/7. No physical Windows, Vulkan runtime, eGPU or full suite ran.

Base `c3d69048b`.

## 2026-12-18 — Verify complete JPEG frame metadata before using its dimensions

The existing shared JPEG reader refuses incomplete frame segments, contradictory component counts or a scan preceding the frame. Valid baseline/progressive header examples and PNG/WebP behavior are preserved. Fifteen scoped exact source-linked cases passed vs nine on base; both full C# files parsed cleanly and release-plan contracts passed 7/7. No actual user image, pixel decoding, device or native rendering ran.

Base `a34779cf8`.

## 2026-12-18 — Bind Android release badging to the exact PaRuX package identity

The existing release verifier checks a successful aapt2 exit and one canonical package row containing the release ID, version name and code. Repeated or aliased identity fields are refused and ordinary optional fields are preserved. Seventeen inert parser/wiring checks and three complete PowerShell syntax checks passed, as did 7/7 release-plan contracts. The existing native test shim now emits the stable ID. No Windows SDK, APK execution, install, signing or publication ran.

Base `3716bc1a5`.

## 2026-12-18 — Inspect exactly which upstream steps feed a local draft card

The existing per-card draft review now exposes ordered direct inputs and unique indirect-only prerequisites in addition to consumers. It requires the exact current step and whole canonical graph; invalid or repeated edges do not produce a partial view. Twelve scoped source-linked cases passed, including seven new checks and five unchanged downstream regressions; complete C# syntax and release-plan contracts passed 7/7. No native WinUI, operation, provider or external content ran.

Base `7bb3e010e`.

## 2026-12-18 — Keep Ollama process identifiers aligned with their reusable alias

The existing process response exposes the configured public alias consistently for name and model, as shown by the [Ollama process response contract](https://docs.ollama.com/api/ps). It does not expose a physical GGUF filename or infer VRAM, digest or expiry. Twelve scoped source-linked row cases passed vs nine on base, three complete C# files parsed cleanly and release-plan contracts passed 7/7. No native client, actual endpoint, model, network or Windows ran.

Base `aa70d3114`.

## 2026-12-18 — Keep RAG Stop responsive during baseline retrieval

The ordinary keyword path and managed baseline preserve cancellation through SQLite row observation, BM25 construction and scoring; already in-progress native work can settle. Stopword-only lexical queries return before corpus loading. Exact scoped source/SQLite and ranking checks passed 27/27 vs 18/27 on base with unchanged active scores. Whole C# files parsed cleanly and release-plan contracts passed 7/7. No actual provider, full Core or Windows-native acceptance ran.

Base `4d50f90dd`.

## 2026-12-18 — Retain dated evidence for a failed repository detail within an otherwise healthy feed

The existing provider reports bounded repository/cohort detail failure witnesses to the catalogue reconciler. It keeps matching previously admitted history stale, while unaffected fresh rows and genuinely omitted repositories retain their separate behavior. Broad authority, public schema and explicit reviews are unchanged. Actual source-linked provider/store cases passed 64/64 vs 62/64 using fixture transport and temporary JSON, three complete C# files parsed cleanly and release-plan contracts passed 7/7. No live publisher, download, model, UI or hardware ran.

Base `fc6f9490d`.

## 2026-12-18 — Keep conflicting queue rows out of Android Gallery

One current client-owned projection filters out blank and duplicate job identities, including case aliases with contradictory status, before either existing grid keys or preview selection. The original order and nonblank legacy receipts remain valid. Five Kotlin source-linked checks passed at repository root and again using the Android app directory, all three full Kotlin files parsed and release-plan contracts passed 7/7. No APK, Compose, actual pairing, media or provider ran.

Base `5b2f2114d`.

## 2026-12-18 — Classify the documented Radeon AI Max UMA adapters correctly

The existing AMD classifier recognizes Radeon 8050S, 8060S and 8065S as integrated for budget decisions ([Ryzen AI specifications](https://www.amd.com/en/products/processors/consumer/ryzen-ai.html), [AI Halo platform](https://www.amd.com/en/products/processors/desktops/ryzen/ryzen-ai-halo.html)). Raw reported memory is unchanged and remains diagnostic, not independent dedicated VRAM. Nine scoped source-linked cases passed vs six on base; both C# files parsed cleanly and release-plan contracts passed 7/7. No physical Windows DXGI/driver/eGPU or actual offload benchmark ran.

Base `6b5bf9570`.

## 2026-12-18 — Keep comic panel edits bound to their visible story button

The existing modal requires the same visible attached story button, composer visit, XamlRoot and conversation revision. Hidden or detached origin, conversation replacement or Gaming retires and clears its local review before primary confirmation can save through the existing route. Twelve inert and source-wiring cases passed vs one on base, three complete C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI, actual media, model, history write or full suite ran.

Base `e5bf56ab2`.

## 2026-12-18 — Check decoded audio coverage in the existing video evidence tool

An optional encoded-audio pass requires the existing bound/time/cadence checks and enough actual decoded samples. A one-second container duration over 0.1 seconds of decoded samples no longer passes; the exact one-video-frame lower allowance remains valid. The local synthetic FFmpeg/ffprobe suite passed 26/26, including the reproduced false positive; both scripts parsed and release-plan contracts passed 7/7. No native Windows/ComfyUI generation or perceptual sync was verified.

Base `906a660f6`.

## 2026-12-18 — Make the opt-in Chat STL probe verify the exact emitted mesh

The existing native UI test no longer trusts just the signed header count and length. It reads one bounded local sample, checks complete nonempty triangles and exact production topology, and saves the same validated bytes by exclusive creation. Eleven scoped synthetic/source cases passed vs three on base; whole C# syntax and exact UI/server Compile link inventory verified, and release-plan contracts passed 7/7. This does not certify design, target dimensions, base, printability, native inference or Windows; those were NOT RUN.

Base `3531ce58f`.

## 2026-12-18 — Reconcile RAG scans against the exact indexed path spelling

The two completed scan lanes reuse the same transactional prune and supply exact enumerated paths. Reconciliation follows SQLite ordinal row identity, retiring only the stale prior spelling and preserving unrelated sources and rollback. Seven scoped real SQLite cases passed vs six on base; four complete C# files parsed cleanly and release-plan contracts passed 7/7. No native Windows rename or full server suite ran. The same canonical plan records the separate discovered BIC-16 candidate digest-at-save gap; no candidate authorization or routing change was made.

Base `ddb8af237`.

## 2026-12-18 — Keep local workflow draft finder labels on their intended row

The finder neutralizes single-line control characters and explicit Unicode display-order controls before existing bounded display truncation. Ordinary RTL text and emoji joins, literal query matching, exact selected step and draft content stay unchanged. Thirty-three scoped source-linked cases passed vs 27 on base, both C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI, edits, execution, permissions or external content were used.

Base `d7e4e5e11`.

## 2026-12-18 — Keep explicit provider token subsets coherent with relayed output

The existing external stream independently records relayed text and reasoning. Explicit counts claiming no reasoning when relayed, or all completion tokens as reasoning despite visible text, cannot certify exact usage. Empty/omitted details, reasoning-only and stream content behavior are preserved. Source-linked selected accounting, SSE and source contracts passed 207/207 vs 205/207 on base; three complete C# files parsed cleanly and release-plan contracts passed 7/7. No actual endpoint/provider, runtime, native UI or full build ran.

Base `4530278fd`.

## 2026-12-18 — Preserve whole Unicode scalars in new RAG chunks

The shared chunker adjusts only a boundary bisecting a valid surrogate pair. Its neighboring overlap retains the whole scalar and ordinary chunk sizes/strides do not change. Exact method and repository assertions passed 4/4 vs 1/4 on base; complete source and test syntax passed and release-plan contracts passed 7/7. Already indexed content is not rewritten automatically. SQLite, actual embedding calls and Windows remain NOT RUN.

Base `e14331bd2`.

## 2026-12-18 — Retire a GLB copy review when exact angle input changes

Any unapplied exact angle changes the review visit before a previous copy can be saved. Both geometry and color review wait for a valid applied or cleared input, with the existing explicit review and save requirements. Eight scoped exact and adjacent cases passed, with six new behavior/wiring cases failing on base. Both C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI, GLB files, renderer, actual Save or full suite ran.

Base `4ee8efcba`.

## 2026-12-18 — Do not credit a lifecycle report replaced during a subsequent read

The existing standalone reader makes a final metadata sweep after the last admitted content read. An observed replacement of a previously checked summary invalidates the applicable lifecycle result and dependent repair credit. Synthetic standalone and package collector tests passed 110/110; exact base wrongly passed both late replacement scenarios. Both Python files compiled and release-plan contracts passed 7/7. No native Windows, MSI lifecycle, repair, package or signing ran.

Base `b773378b5`.

## 2026-12-18 — Keep Android media dialog actions inside the exact ordinary visit

Create Media list and submit callbacks now require the same bound ordinary route, composer, conversation and paired client. A retired view or private-mode round trip cannot rebind the dialog. An already authorized result can settle only on its original route. Kotlin exact scope and view checks passed 11/11 vs 10/11 with prior view/model; four whole files parsed and release-plan contracts passed 7/7. No APK, physical devices, actual media jobs, providers or files were used.

Base `bb9de4776`.

## 2026-12-18 — Bind aggregate measured phases to their exact TRX case window

The existing semantic index evidence rejects measured phase totals longer than the exact admitted case duration, without rounding away a submillisecond contradiction or overflowing large counters. Zero and exact equality remain valid. The full isolated PowerShell fixture suite passed 81/81 including five new checks; exact base accepted the contradicted duration. Both scripts parsed and release-plan contracts passed 7/7. No actual 50k benchmark, native LSP, VSTest, UI or hardware ran.

Base `d0f9ec583`.

## 2026-12-18 — Preserve unrelated offline catalogue entries during a targeted lookup

The exact repository refresh reserves existing rows outside its scope before applying the catalogue cap. It may replace entries in the requested repository or refuse publication if the full result cannot fit, keeping the previous valid catalogue. Broad discovery, opt-ins and provider behavior are unchanged. Actual source-linked catalogue/service tests passed 62/62 vs 60/62 on base, including two synthetic disk cases; release-plan contracts passed 7/7. No live publisher, download, model, hardware or WinUI ran.

Base `44056710e`.

## 2026-12-18 — Check every local ancestor before opening a DPI receipt

The native DPI evidence parser validates ordinary local input and each ancestor before reading its bounded TRX snapshot. A linked or deferred input cannot become physical evidence. The actual synthetic suite passed 111/111 vs 110/111 on base, including ordinary relative input and an inert linked ancestor; both scripts parsed and release-plan contracts passed 7/7. This is not a filesystem-identity lease or proof of native Windows, WinUI or DPI acceptance.

Base `80cf25f77`.

## 2026-12-18 — Keep a newer identical composer draft after still comparison

The existing read-only still comparison clears only the unchanged command from the exact composer visit. An edit followed by the same text, a changed composer or stale ownership preserves the newer draft. Seven exact scoped cases passed vs four on base, both C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI, rendered media, saved history or file writes ran.

Base `5a6ed0ffe`.

## 2026-12-18 — Refuse contradictory saved historical quality evidence

The exact prepared-evidence view will not accept an empty or entirely passing counted cohort if its latest same-scope quality attempt did not pass. Missing accounting and coherent records remain readable. The source-linked presenter, DTOs and assertions passed 36/36 vs 33/36 on base; complete changed C# compiled in the scoped harness and release-plan contracts passed 7/7. No full build, runtime, native UI or hardware evaluation ran.

Base `ce2592d43`.

## 2026-12-18 — Reject duplicate named methods in strict coverage recount

The existing branch evidence checker rejects duplicate branch-bearing method name/signature pairs within one class. Genuine overloads, legitimate shared source lines and legacy unnamed diagnostic rows retain their existing handling. The actual Python fixture suite passed 14/14 vs 13/14 on base; both files compiled with Python and release-plan contracts passed 7/7. No instrumentation, actual coverage run, package or physical Windows validation ran.

Base `a1c634c50`.

## 2026-12-17 — Retire a pending image crop gesture before changing shape

The existing rectangle/oval/lasso control invalidates an in-progress pointer gesture before invoking capture release. A late or synchronous callback cannot commit its discarded geometry after a change, including returning to the earlier mode. Existing settled fields and lasso reset behavior stay separate and no save/decoder behavior changes. Four inert exact method scenarios passed vs one on base, and 18/18 geometry/source cases vs 17/18; both C# files parsed cleanly and release-plan contracts passed 7/7. No physical WinUI pointer, media or actual save ran.

Base `169c29682`.

## 2026-12-17 — Reject provably different cache conditions with a missing denominator

The existing cache comparability check now uses the disjoint timed and cache counts to bound reuse when exactly one whole prompt count is missing. It rejects strictly disjoint conditions without inferring cold state or a difference from overlapping evidence. Nine exact source-linked cases passed vs six on base, each checking both orientations; both complete C# files parsed cleanly and release-plan contracts passed 7/7. No persisted end-to-end evaluation, provider, hardware, runtime, promotion or native benchmark ran.

Base `54c3a2daa`.

## 2026-12-17 — Reject terminal interruptions in local TRX evidence

The shared TRX counter reader refuses malformed or aliased terminal counters and never marks explicit nonzero aborted-after-pass, not runnable, disconnected, pending or in-progress counts as a green result. Already-accounted skips and legacy omission retain their meaning. The full actual PowerShell fixture suite passed with 11 added assertions; exact base wrongly passed a contradictory completed summary. Both scripts parsed and release-plan contracts passed 7/7. No native Windows VSTest, DPI or package validation ran.

Base `5b8ff90cd`.

## 2026-12-17 — Bind the observed GGUF weight total to the exact reviewed plan

Manual GGUF review checks that a positive listed weight aggregate matches the exact reviewed weights, excluding the projector. A coherent known-part subtotal is allowed for sparse listings, and legacy absent totals remain compatible. This is a review guard, not a transfer or runtime action. Source-linked selected checks passed 30/30 vs 25/30, two complete C# files parsed cleanly and release-plan contracts passed 7/7. No live provider, files, download, WinUI, hardware or AUTO ran.

Base `f0755f676`.

## 2026-12-17 — Bind the strict Corporate package receipt to the exact child invocation

The existing wrapper passes its non-secret random suffix to the exact child and verifies the returned receipt's bound run ID. Same package, source and recent time alone are insufficient. Standalone run IDs, collector result shape and host actions are unchanged. The production helper suite passed 93/93 and adjacent collector 69/69 with inert inputs; the exact prior reader admitted the foreign same-window receipt. Three scripts parsed cleanly and release-plan contracts passed 7/7. No process, package or physical Windows validation ran.

Base `87e4f8a42`.

## 2026-12-17 — Keep shared tokenizer accounting in the exact model route

The tokenizer cache no longer uses an unrelated active marker when a selected path is missing or a bounded router snapshot cannot prove the alias, default or file. Known router absence keeps the existing single-model fallback; an unknown identity only allows per-call measurement. Exact inert selection and metadata cases passed 20/20 vs 4/20 on the prior fallback through the differential harness. Three complete C# files parsed cleanly and release-plan contracts passed 7/7. No live model, files, process, network or native inference ran.

Base `2685c9855`.

## 2026-12-17 — Distinguish a partially observed Gallery from a complete refresh

The existing Gallery reports a bounded localized partial outcome when the local directory, artifact list or version-detail observations fail. It retains the current request fence and collected cards without exposing raw exception details. Five inert exact method scenarios passed vs 1/5, and six source wiring cases passed vs 5/6; two complete C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI, actual Core, file scan or decoder ran.

Base `da4f2e0e7`.

## 2026-12-17 — Keep precise standalone JSON citation locations

The structured extractor distinguishes literal dotted/bracketed and empty property names from actual nested paths and arrays. JSONL/NDJSON locations count physical blank lines. An over-budget location does not fabricate a shortened path and preserves readable values. An explicit same-byte standalone rescan updates the cached projection; archive refresh and duplicate-field semantics are unchanged. Five focused source-linked JSON parser and SQLite cases passed vs 0/5 on base, plus two adjacent JSON regressions. Four C# files parsed cleanly and release-plan contracts passed 7/7. No native UI or actual user files were opened.

Base `f139ff54a`.

## 2026-12-17 — Review the full exact publisher path for visual media checkpoints

The existing Core visual discovery review projects its saved publisher-relative path as a distinct optional field. The owner review displays safe complete paths and binds the full value to confirmation instead of deriving an assumed path from a URL or basename. Legacy omission and music handling are preserved. Source-linked selected policy, approval and wiring cases passed 79/79; four edited C# files parsed cleanly and release-plan contracts passed 7/7. No live Core/publisher, download, model or native WinUI ran.

Base `0d87ed147`.

## 2026-12-17 — Correlate saved owner evaluation status with its exact run coordinates

The existing status renders canonical evaluation and optional quality invocation IDs and admitted UTC times only. It distinguishes a recorded interruption from an ended run. Focused source-linked checks and a neutral job-store round-trip passed 20/20 vs 13/20; four complete C# files parsed cleanly and release-plan contracts passed 7/7. No path, prompt, new network action, promotion or native model evaluation ran.

Base `d28b20fcb`.

## 2026-12-17 — Keep a saved video frame request bound to the exact mark

The existing frame review uses the clicked field snapshot, reading the playhead only once and only when that field is blank. It rejects a changed mark, decoder duration or owner instead of reusing an earlier frame. Existing copy, lease and export paths are not enabled or changed. Source-linked selected policy, delegate and wiring cases passed 201/201; the new wiring guard fails on base. Four complete C# files parsed cleanly and release-plan contracts passed 7/7. No native WinRT, player or export ran.

Base `bd4b3ede7`.

## 2026-12-17 — Retire a pending game-save restore when its exact view changes

The existing restore preview and owner consent now require the same loaded, visible view, XamlRoot, ancestor chain and target. Editing and changing back, hiding or collapsing the panel cannot revive consent. Already dispatched known/unconfirmed receipts remain unchanged; no new restore route exists. Source-linked selected checks passed 38/38 vs 36/38, with 10 inert witness probes, two full C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI or actual save operation ran.

Base `d176662c4`.

## 2026-12-17 — Keep GGUF advice tied to the exact inventoried adapter

Model Hub uses the existing discrete selected-adapter observation before counting AMD/Intel live headroom. Complete conflicting or ambiguous inventory cannot supply a fallback estimate for that disputed adapter; incomplete inventory is labeled estimate only. A matching observed zero and explicit manual choice are unchanged. Source-linked selected checks passed 37/37 vs 31/37, both edited files parsed and release-plan contracts passed 7/7. No native GPU, WinUI, downloads or model ran.

Base `a6ef84bcb`.

## 2026-12-17 — Keep the STL revision handoff tied to the clicked control and center

The existing STL preview captures the exact hole/height choice and projected hole center in the clicked button event, then uses that immutable view within the same review scope. Missing or invalid picks do not fall through to a default position. Existing explicit revision consent and saved copy checks stay separate. Source-linked selected cases passed 46/46, four complete C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI, slicer, real STL modification or save ran.

Base `952dfc435`.

## 2026-12-17 — Validate the complete exact plan before claiming a backup matches

The existing folder-match and restore-confirmation paths use the same immutable and bounded preview, matched on backup ID and canonical fingerprint. Unknown, duplicated, unsafe, missing and over-budget rows are refused. Zero-byte files remain valid and the existing explicit restore confirmation and Core request are unchanged. Source-linked selected cases passed 36/36 vs 22/36, three complete C# files parsed cleanly and release-plan contracts passed 7/7. No native Windows, live save data or restore operation ran.

Base `3aaf7d0ad`.

## 2026-12-17 — Allow counterbalanced same-device comparison runs

The owner can opt into a separate competitor-first run using the existing identical per-stack workload and optional manual handoff. Default PaRuX-first, benchmark evidence and winner rules remain unchanged. The v13 summary binds the actual order and explicitly does not certify thermal state, residency or order independence. Four inert exact orchestration cases passed; the selected matrix/clock/report fixture passed 267/267 and in-memory transport 12/12. Both scripts parsed and release-plan contracts passed 7/7. No live stacks, hardware, process handoff or benchmark measurements ran.

Base `e8a73ca4b`.

## 2026-12-17 — Keep a Gallery preview bound to its exact visible card

The existing Gallery Preview checks the same issuing card and visible attached page revision before entry and when publishing. Rebuild, unload or changed ancestors retire its existing dialog scope. Pager behavior, preview rendering and file actions stay separate. Exact inert route, layout and wiring cases passed 21/21; four new exact-method cases failed on base. Five whole C# files parsed cleanly and release-plan contracts passed 7/7. No WinUI, actual player or file operations ran.

Base `75a9ea3b7`.

## 2026-12-17 — Explain the numerical historical quality gap in the prepared evidence review

The existing owner review uses the same matched policy and saved cohort to show missing run count or the exact historical reliability floor comparison. Truncated basis points match Core and do not round a failure into success. No current eligibility, automatic authority, live measurement, job or comparison is added. Source-linked selected checks passed 30/30 vs 23/30, three complete C# files parsed cleanly and release-plan contracts passed 7/7. Native WinUI, actual quality runs and hardware remain NOT RUN.

Base `bedc92082`.

## 2026-12-17 — Disambiguate Fullscreen candidates in the Windows prerequisite report

The read-only preflight counts distinct candidate folders without printing any path or probing a live process. Empty, unique, multiple, explicit-invalid and capped observations remain separate; the owner can supply an exact local folder rather than assuming ordinary discovery picked one. Seven isolated fixture checks passed vs 0/7 on base along with the existing prerequisite suite; both script ASTs parsed and release-plan contracts passed 7/7. Physical Windows, Playnite, controls and startup remain NOT RUN.

Base `de6de719e`.

## 2026-12-17 — Review mixed saved diffs containing canonical spaced paths

The existing saved diff picker and literal search now handle mixed ordinary and canonical tab-marked paths with internal spaces. Each complete section must pass its existing exact read-only parser; caps and case uniqueness are retained and unsupported sections refuse the whole structured projection. Raw diff and Apply behavior are unchanged. Source-linked selected cases passed 77/77 vs 76/77, and four inert real Git fixture assertions passed. Both C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI or actual user workspace/apply ran.

Base `d0fcef775`.

## 2026-12-17 — Confirm Simple recommendations only against exact active publisher bytes

The existing owner-only recommendation status advertises exact readback, including when inactive, and exposes the validated saved Active publisher hash and byte count. Simple checks protocol support before its dialog and matches exact SHA-256 and size twice-fenced after the existing explicit decision. Missing or contradictory readback stays unknown; there is no retry, AUTO, audit, Advanced or runtime change. Source-linked selected checks including strict serializer cases passed 53/53 vs 44/53. The inert exact producer projection passed 1/1 vs 0/1; seven whole C# files parsed cleanly and release-plan contracts passed 7/7. No native UI/Core integration, actual transition or model acceptance ran.

Base `5b9236c3f`.

## 2026-12-17 — Retire shared image review when cached Chat is hidden

All existing image edits using the shared review scope now lose that exact visit if cached Chat is hidden or unloaded. The scope rechecks visibility, loading, conversation, source and Gaming before work and a hide/show cannot revive stale confirmation. The production scope and source wiring passed 14/14 inert cases vs 9/14 on base; both complete C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI, decoder or file saving ran.

Base `10714d71f`.

## 2026-12-17 — Preserve late-existing unsigned candidate output bytes

The unsigned Corporate ZIP writer never deletes or truncates a candidate that arrives after initial admission; it creates the destination exclusively. The MSI and Corporate checksum sidecars also refuse replacement and both builders recheck package metadata before computing the unsigned digest. The existing noncandidate behavior and receipt checks remain separate. The complete inert pre-signing suite passed, including five script ASTs, seven metadata cases, masked source checks, ordinary/existing output and exact receipt fixtures. The base fails the new builder wiring check. Plan contracts passed 7/7. No actual archive build, MSI, Windows, signing or publishing ran.

Base `ab64d918d`.

## 2026-12-17 — Jump to the highest observed sample peak in saved speech review

The existing bounded PCM review can select the earliest highest nonzero interval in its exact current timeline. Silence offers no jump; negative full-scale and tied partial intervals remain correct. No playback, source read, save or native measurement is triggered. Four source-linked selected cases passed (3/4 with the previous view), three complete C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI or actual audio runtime ran.

Base `3d8364abf`.

## 2026-12-17 — Check local candidate metadata before writing a pre-signing receipt

The unsigned receipt helper verifies an ordinary fully qualified local path and observes each ancestor before reaching the candidate leaf. Linked, offline and deferred metadata is refused before receipt hashing; existing expected artifact digest and no-overwrite checks remain. Seven inert metadata checks passed vs 0/7 on base, the existing pre-signing tests and 7/7 plan contracts passed and both changed scripts parsed cleanly. The earlier build's own reads, physical Windows, real packages, installation, signing and publication were not executed.

Base `684182892`.

## 2026-12-17 — Expose the matched immutable file in saved model evidence review

The existing owner review displays file label, byte count, publisher revision and SHA-256 only after the current exact file, policy and ownership match. The text is selectable with no programmatic clipboard or new action. Focused source-linked cases passed 24/24 vs 21/24, three edited files parsed and release-plan contracts passed 7/7. No live WinUI, downloads, model, performance, hardware or AUTO action ran.

Base `f631a0490`.

## 2026-12-17 — Review the latest saved storyboard reorder without changing it

An explicit normal Chat instruction shows the previous and current positions and titles affected by the last undoable reorder. Exact saved owner, visit and checkpoint remain required; duplicates are distinguished by internal scene identity, and prompts/media never appear. The separate Undo action is unchanged; no file changes, model or render are triggered. Source-linked selected suites passed 138/138 (137/138 with the previous handler); four edited files parsed cleanly and release-plan contracts passed 7/7. No native WinUI or media acceptance ran.

Base `2d4bbbf29`.

## 2026-12-17 — Review an exact UTC date range in existing Corporate audit windows

The existing verified audit review filters its current recent window or earlier page by exact inclusive UTC dates. This intersects category and exact entry number and never treats unobserved timestamps or invalid ranges as findings. Earlier redacted copy remains bound to its existing selected paged rows; no additional audit is fetched and clipboard/authority rules are unchanged. Source-linked selected tests passed 74/74 vs 72/74, three edited files parsed cleanly and release-plan contracts passed 7/7. No native WinUI, clipboard or actual audit data was run.

Base `0b382ba4d`.

## 2026-12-17 — Keep Vulkan tuning advice tied to the selected inventoried adapter

Runtime Advisor and the resource mapper share the existing physical vendor/name, memory topology and capacity match before positive AMD/Intel Vulkan advice. Contradictory or ambiguous observations keep dedicated budget unconfirmed. Proven shared memory advice, observed zero, CUDA and older policies retain their separate meaning. Source-linked cases passed 148/148 vs 142/148, three C# files parsed cleanly and release-plan contracts passed 7/7. No live DXGI, Windows device or tuning action ran.

Base `c864dcb03`.

## 2026-12-17 — Bind Android chat Stop to the visible turn

Android normal and Incognito Stop commands must still belong to the same visible paired client, conversation, composer visit, privacy route and adjacent active message IDs before cancelling. Visible text updates do not retire a still-current command. Pairing cleanup and storage/scope policy remain unchanged. Exact Kotlin fixtures and view/source checks passed 8/8 (7/8 with the previous view/model); four complete Kotlin files parsed and release-plan contracts passed 7/7. No APK, physical pairing, device or live transport was run.

Base `4783bcd5b`.

## 2026-12-17 — Keep MCP token claims tied to relayed output

The chosen MCP accounting phase no longer certifies exact completion and combined counts when selected audio or rejected prediction subtotals are nonzero, malformed or ambiguous. Missing, null and canonical zero remain compatible. Displayed text, rates and independent valid prompt/cache counts are unchanged. Inert exact source-linked checks passed 116/116 vs 110/116, both edited files parsed cleanly and release-plan contracts passed 7/7. Live providers and Windows remain NOT RUN.

Base `ea1d3ed0b`.

## 2026-12-17 — Read exact saved section levels from Word paragraph styles

The structured standalone DOCX/DOCM extractor uses exact style-defined or inherited outline levels, preserving direct paragraph overrides and rejecting ambiguous or cyclic evidence. Optional style XML is independently bounded and cannot suppress readable body text or cause a guessed heading when unavailable. The existing read model withholds superseded v4 citations until a successful explicit v5 rescan. Focused OpenXML and disposable SQLite cases passed 18/18; extractor comparison 8/8 vs 2/8 pristine. Four changed C# files parsed cleanly and release-plan contracts passed 7/7. No native Office or WinUI ran.

Base `ab50367db`.

## 2026-12-17 — Propagate request cancellation through direct ONNX reranking

The owner rerank endpoint forwards cancellation into its exact request and checks before publishing. Batch and score checks prevent observed cancellation from admitting another score; waiting on another caller's shared load may stop without cancelling that load. An admitted service-owned load or already-started native Run can settle and the borrow is released. Focused cases passed 7/7 vs 1/7 on base, plus six existing telemetry checks and 7/7 plan contracts. Three full C# files parsed cleanly. Native endpoint/runtime and actual hardware were NOT RUN.

Base `b06643181`.

## 2026-12-17 — Align known container details in Ollama tags and process rows

The existing Ollama process projection now reports the configured GGUF container where known, mirroring tags and retaining the existing show envelope. It does not change aliases, size, residence proof, or file access. Inert source-linked checks passed 134/134 vs 133/134, three edited files parsed cleanly and release-plan contracts passed 7/7. No native Ollama client, model runtime or hardware ran.

Base `021f36c70`.

## 2026-12-17 — Separate manual discovery results from the displayed catalogue status

The existing Media refresh shows a bounded localized receipt for its own request and exact visit. A deferred or failed local reload retains its separate status. Cooldown, offline and incomplete results are not presented as current listings and raw exception text is omitted. Presenter and actual view wiring checks passed 21/21 (20/21 with the old view); three complete C# files parsed cleanly and release-plan contracts passed 7/7. No live Hugging Face request, runtime, renderer or Windows UI was run.

Base `5155649db`.

## 2026-12-17 — Index exact nested local locations in static initializers

The C# syntax-only projection appends one named local level below an exact unique local in a static constructor. Anonymous or ambiguous scope is omitted. Physical lines, direct-parent identity across the C#-only projection epoch, and removal of a stale child after a source edit were verified in disposable SQLite. Selected tests passed 15/15 vs 12/15, all three full C# files parsed cleanly and release-plan contracts passed 7/7. No native WinUI, LSP or 50,000-file benchmark ran.

Base `caac539e1`.

## 2026-12-17 — Bind a saved model update advisory to its installed basis

Update Manager no longer presents saved managed update advice as a current inventory match when its optional producer-recorded installed basis is stale or malformed. Absent/null basis remains backward compatible. The display is still read-only and does not attest bytes, refresh online, install anything or change authority. Source-linked cases passed 39/39 vs 33/39, both edited C# files parsed cleanly and release-plan contracts passed 7/7. Live WinUI, Core, inference and transfer remain NOT RUN.

Base `6f1b77417`.

## 2026-12-17 — Review dependency order before saving a workflow draft

The unsaved editor can inspect its current dependency levels and downstream-free outputs without revealing goals or saving, resolving a model or dispatching a workflow. Invalid or repeated edges produce no partial result. Graph edits, closing and saving retire the preview; existing saved-review behavior is unchanged. Source-linked cases passed 105/105, including six new draft cases absent on base, three complete C# files parsed cleanly and release-plan contracts passed 7/7. Native WinUI, actual workflow execution and gaming pause remain NOT RUN.

Base `8d3203cac`.

## 2026-12-17 — Show projected ruler angles in the existing STL review

The existing STL ruler computes an unsigned angle from two distinct finite projected positions and labels the exact displayed horizontal axis. Reversed selections and opposite views keep the same angle; invalid points do not produce an angle. The tool does not infer a 3D surface slope or printability and no file writes change. Source-linked cases passed 41/41 (prior selected set 37/37; old view with new checks 40/41), three edited files parsed cleanly and release-plan contracts passed 7/7. Native WinUI, slicer and printing remain NOT RUN.

Base `3f435cdba`.

## 2026-12-17 — Date the recorded passive 4B idle observation

The read-only Media status shows the exact UTC instant of recorded terminal observations, including a skipped observation. Busy, armed or idle status never gains a terminal timestamp. The separate ComfyUI acknowledgement, assistant exit and unmeasured VRAM labels are unchanged. Source-linked cases passed 20/20 vs 15/20; both changed C# files parsed cleanly and release-plan contracts passed 7/7. No process, timer, settings or resource action occurred. Native WinUI, idle behavior and VRAM measurement remain NOT RUN.

Base `05f58293e`.

## 2026-12-17 — Search changes and context together in a saved diff

The read-only native review offers an opt-in All saved lines search over the exact snapshot, preserving saved order, result budget, file scope and coordinates. Existing changed-only behavior stays the default. Source-linked cases passed 71/71 and inert UI-handler checks 7/7; the 68/68 prior cases passed on the base, whose UI had no combined option. All four changed C# files parsed cleanly and release-plan contracts passed 7/7. No source was opened, applied, or executed. Native WinUI remains NOT RUN.

Base `cfe213a6d`.

## 2026-12-17 — Keep the GLB comparison frame while rebuilding the review

The GLB preview carries the comparison frame setting through the temporary original panel and restores it in each newly verified geometry or color review. Fit and Reset retain that setting; the verified revised model still opens first and no file writes change. Source-linked camera/direction checks passed 22/22 (20/22 with the prior panel); all three complete edited C# files parsed cleanly and release-plan contracts passed 7/7. Native WinUI, GLB rendering and save remain NOT RUN.

Base `0b40f75ff`.

## 2026-12-17 — Find exact challengers in the existing measured shortlist

The existing read-only measured shortlist now searches complete revision and SHA-256 pins, or a publisher path fragment. Matching pins remain separate choices. The selected-file detail shows the publisher path, not the local file or URL. Focused source-linked checks passed 10/10 vs 3/10; three edited C# files parsed cleanly and release-plan contracts passed 7/7. Live WinUI, downloads, benchmark and hardware remain NOT RUN. AUTO unchanged.

Base `2261ff8e7`.

## 2026-12-17 — Find exact saved storyboard scenes by title from general Chat

The current saved text storyboard can be searched by a quoted part of a title in the general Chat. The exact current-history checkpoint is rechecked and results show only saved positions and titles. Invalid Unicode requests are refused and malformed saved titles do not suppress valid matches. There is no model request, rendering, or new button. Source-linked checks passed 134/134 vs 132/134 with the new Unicode guard removed; all four complete C# files parsed cleanly and release-plan contracts passed 7/7. Windows UI, history and actual rendering remain NOT RUN.

Base `2eea56f81`.

## 2026-12-17 — Require strict UTF-8 for competitive inference response evidence

The existing competitive inference stream reader validates UTF-8, accepts an optional UTF-8 preamble, and does not auto-switch encodings. Three corrupt synthetic responses that previously produced exact credit are now inconclusive. The embedded production transport passed 12/12 in-memory cases (base 9/12), the offline matrix/clock checks passed 263/263, and release-plan contracts passed 7/7. No live model, provider or hardware benchmark was run.

Base `8eb93b41e`.

## 2026-12-17 — Rescue Playnite launcher focus when a command becomes busy

The Playnite launcher captures a currently focused Home command before disabling its busy action controls. The existing deferred rescue keeps a replacement focus and never activates another action. Exact-method inert tests passed 7/7 vs 6/7 on base; both source-wiring tests and the 7/7 release-plan contracts passed. Whole edited C# syntax verified. Native WinUI, controller and Playnite operation remain NOT RUN.

Base `e58a3e47c`.

## 2026-12-17 — Require the two exact signed Windows provenance assets

The signed Windows provenance reader admits only the two exact producer entries for the MSI and envelope. Reverse order still verifies; unrelated rows and case-aliased extras are rejected. The exact production preflight passed 52/52 inert PowerShell checks vs 50/52 on the base. Acceptance-prerequisite fixture checks and the 7/7 release-plan contracts passed. No signing, package extraction, installation or publishing was executed; native acceptance remains NOT RUN.

Base `1045171f1`.

## 2026-12-17 — Keep Corporate validation inside the exact extracted package directory

Replace the old package path-prefix test across existing sampling, inventory and cleanup with an exact lexical descendant check that excludes sibling lookalikes and rejects drive/share roots. No host action was performed or broadened. Ten new inert checks passed, including generated child-script parsing and actual helper wiring; the prior predicate admitted a sibling. Eighty-four neighboring Corporate assertions passed. Release-plan contracts: 7/7. Live Windows, cleanup, package and no-admin acceptance: NOT RUN.

Base `81fdd6539`.

## 2026-12-17 — Keep an advanced manual variant bound to its exact reviewed listing

Advanced search uses a session-only witness for repository, revision, full variant location and listed roster/size/digest metadata. A same basename in another directory or changed listing cannot preselect itself for the owner. Missing/ambiguous matches require a fresh manual choice; existing transfer verification and first-run defaults are unchanged. Exact linked managed and wiring: 43/43 versus 31/43 name-only/old wiring, six whole-file syntax checks and actual project links verified. Release-plan contracts: 7/7. Live WinUI/provider/transfer: NOT RUN.

Base `65172da0b`.

## 2026-12-17 — Keep Incognito viewport metadata out of the ordinary saved Android view

Private transcript scrolling is held only in its exact in-memory visit and reset across private visibility/chat changes. It never uses the saveable ordinary list state. Current private ownership gates auto-scroll; history, Core and sync are unchanged. Exact JUnit: 10/10 versus 9/10 previous source, and two full Kotlin files parsed cleanly. Release-plan contracts: 7/7. Live Compose UI, rotation and phone-PC pairing: NOT RUN.

Base `9d4e1d721`.

## 2026-12-17 — Withhold exact paired EXL3 usage for unrelayed terminal text

Only delta and reasoning records relay content. A nonempty terminal content field or alias cannot serve as evidence that the measured aggregate describes the exact relayed answer; absent, null and empty canonical content remain compatible. Prompt-only proof and visible streaming unchanged. Exact engine/parser fixture checks: 64/64 versus 61/64 before; two complete C# files parsed cleanly and real project reference verified. Release-plan contracts: 7/7. Actual EXL3, model and Windows UI: NOT RUN.

Base `db876e628`.

## 2026-12-17 — Keep two-image idle acceptance bound to consecutive activity

Existing operator-side passive evidence accepts two busy image receipts only with the coordinator's exact release/acquire sequence. Missing or extra transitions may hide another job and remain NOT RUN; one-image behavior and all authority remain unchanged. Exact PowerShell production AST helpers and inert polling: 137/137 versus 132 original and new false acceptance on prior. Full scripts parse. Release-plan contracts: 7/7. Live 4B, Windows and VRAM: NOT RUN.

Base `18ee7ade8`.

## 2026-12-17 — Center the existing rectangular crop selection in Chat

The new existing-dialog action centers the exact valid selected rectangle and retains pixel dimensions, with at most a one-pixel difference in opposite margins. Stale, opaque cover, oval/lasso, active pointer and gaming paths cannot use it, and no bytes are written. Exact managed and wiring: 117/117 across seven classes incl five new; three whole C# files parsed cleanly and the real source link verified. Release-plan contracts: 7/7. Live WinUI/decoder/save: NOT RUN.

Base `2bc154404`.

## 2026-12-17 — Index parenthesized literal Ruby relative dependencies

Extend the existing exact local require_relative syntax to one quoted literal in balanced parentheses without running code or accepting expressions, extra arguments, chaining or malformed syntax. Ruby-only topology witness refresh preserves existing IDs and exact .rb resolution. Actual linked parser/SQLite fixtures: 69/69 versus 65/69 on the parent, including the changed epoch expectation; three changed C# files parsed cleanly and actual project links verified. Release-plan contracts: 7/7. Live WinUI, LSP and native 50,000-file benchmark: NOT RUN.

Base `11216e753`.

## 2026-12-17 — Require unambiguous method joins and output in DPI evidence

The existing synthetic DPI checker now uses the shared canonical TRX evidence guards for the independent reported run, definition, execution and result-output vocabulary. Unrelated extensions and legacy diagnostics remain separate. Exact PowerShell synthetic receipts: 109/109 versus 97/109 on the parent, original 97 retained; full scripts parse. Release-plan contracts: 7/7. Actual WinUI/FlaUI/native DPI runs: NOT RUN.

Base `24085086f`.

## 2026-12-17 — Find draft workflow steps by requested role

The existing editor's EN/IT finder can opt into bounded local role search, keeping ordinary title and ordinal behavior. It displays the current requested role rather than model or goal, refuses retired/changed results, and does not resolve or dispatch anything. Actual source-linked managed and wiring: 97/97; all three edited C# sources parse and existing actual test link verified. Release-plan contracts: 7/7. Live WinUI/workflow runs: NOT RUN.

Base `6368f6a32`.

## 2026-12-17 — Use a fitting listed variant for the online Model Hub advisory

The pre-selection manual online gallery prefers its complete estimated-runnable preferred quantization, or another complete sized variant when the preferred set is estimated too large or unknown. Without a known runnable listed set, it retains the genuine nonfit/unknown fallback. This is advisory, not a byte pin or measured runtime proof; owner selection, transfers, curated/default cards and AUTO unchanged. Exact linked managed policy and wiring: 271/271 versus 266/271 scoped prior. Three full C# files parsed cleanly and actual test link verified. Release-plan contracts: 7/7. Live publisher/hardware/WinUI: NOT RUN.

Base `01a23761c`.

## 2026-12-17 — Require real Corporate network-log evidence before crediting zero

The existing sampler's valid header-only log can establish zero recorded non-loopback events, but empty, malformed, truncated or untyped evidence cannot. Positive recorded non-loopback observations still fail; no scan/host/authorization behavior changed. Exact production AST evaluator: 8/8 versus 1/8 before, plus seven reader fixtures and 84 neighboring Corporate checks. Release-plan contracts: 7/7. Live Windows, actual package and network observations: NOT RUN.

Base `0e9f5b956`.

## 2026-12-17 — Bind text-only storyboard outlines and ranges to exact saved history

Existing show/checklist/single/range instructions require the same durable current board and recheck its checkpoint before display. The selected ordinals and empty-board guidance remain precise; unsaved, stale and foreign evidence is not displayed. No media or write. Exact managed parser/projection and wiring: 128/128 across four classes; three complete changed C# files parsed cleanly and actual test link verified. Release-plan contracts: 7/7. Live WinUI/Windows: NOT RUN.

Base `04295b066`.

## 2026-12-17 — Search exact saved single-file diffs with spaces in the path

A saved canonical single-file diff can use literal changed/context search even with internal path spaces. Exact symmetric headers, tabbed markers and position checks use the existing read-only admission; it creates no picker and does not broaden Apply. Actual managed planner/path/search and wiring fixtures: 43/43 versus 41/43 before. Release-plan contracts: 7/7. Live WinUI/workspace: NOT RUN.

Base `1ae7dc4d1`.

## 2026-12-17 — Report progress in the exact saved text-only storyboard

The existing bilingual progress instruction reports current durable scene count and available positions after rechecking the same board, checkpoint and visit. It explicitly reports that no media or character reference is bound and does not save, render or invoke any new route. Exact managed and neighboring wiring: 124/124; three complete changed C# files parsed cleanly. Release-plan contracts: 7/7. WinUI/app acceptance: NOT RUN.

Base `e9649c152`.

## 2026-12-17 — Keep a Corporate summary bound to exact artifact evidence

The redacted summary cannot report exact artifact/member verification without the exact package hash, source commit, and Boolean member evidence. Enforced PASS also rejects contradictory recorded failures and type-coerced flags; intentionally unbound diagnostics stay distinct. Production AST synthetic suite plus eight new evidence cases passed; prior reporter falsely credited missing SHA. Release-plan contracts: 7/7. Live package, Windows, signatures and no-admin Corporate: NOT RUN.

Base `62b4e9f73`.

## 2026-12-17 — Show per-axis clearance in the existing STL volume review

The same full bounds now report signed millimeter spare or excess on X/Y/Z in both reviewed orientations. Exact fit is unchanged, tiny nonzero differences remain visibly signed, and no mesh or output is written/rotated. Exact synthetic geometry, BedProjection, viewport and wiring fixtures: 57/57 including representative clip/stand. Four complete changed C# files parsed cleanly; the broad 93-file syntax audit before this slice also found zero errors. Release-plan contracts: 7/7. Live WinUI, slicer and printer: NOT RUN.

Base `51b5e38f7`.

## 2026-12-17 — Reject ambiguous consumed fields in each retained Android message

The existing predecode snapshot check now extends descriptor-derived canonical member evidence to saved turns. A duplicate or aliased Role, Content, action or attachment field cannot overwrite typed history; unknown nested extensions stay inert. Exact Kotlin serialization/JUnit fixtures: 10/10 versus 9/10 on earlier source, with the six ambiguity fixtures in the new rejection test. Release-plan contracts: 7/7. Live Android, APK and phone-PC pairing: NOT RUN.

Base `492eb8e2c`.

## 2026-12-17 — Reject temporally impossible dedicated-memory observations

The existing nullable budget bridge only admits UTC device rows that belong to their containing snapshot. Missing, non-UTC or future-to-assembly evidence cannot return used/free or timestamp evidence. Exact DXGI/NVIDIA/Vulkan synthetic checks: 74/74 versus 68/74. Genuine measured zero and fresh Vulkan capture floors are unchanged. Release-plan contracts: 7/7. Live hardware/Windows: NOT RUN.

Base `87381a645`.

## 2026-12-17 — Keep continuous WinUI dimensions in their intended layout tier

Use next-tier exclusive thresholds for fractional DIPs without rounding or changing any established whole-DIP tier. The narrow rail stays compact at 640.75 DIPs; other width/height tiers follow the same rule. Existing WinUI handlers remain unchanged. Actual linked policy tests and source/XAML fixtures: 86/86 versus 81/86 on the parent. Release-plan contracts: 7/7. Actual WinUI/DPI/display sizes: NOT RUN.

Base `37b412536`.

## 2026-12-17 — Require canonical assistant evidence in buffered Ollama compatibility

The existing buffered adapter now applies the canonical response-field rules already used for streamed evidence. Aliased or conflicting message/role/content fields cannot relabel a nonassistant reply as a successful response. Canonical and legacy genuinely omitted role behavior remain. Exact linked managed/inert endpoints: 194/194 versus 188/194 before. Release-plan contracts: 7/7. Live Ollama caller/provider/Windows: NOT RUN.

Base `1cd5e3f3b`.

## 2026-12-17 — Review requested model roles in the local workflow draft

The existing editor exposes a read-only role overview by exact current step ordinal and label. It is not model routing and does not resolve or dispatch any role. Editing/reordering and visit retirement clear the view; malformed or control-bearing labels are refused. Exact managed and neighboring wiring: 22/22. Release-plan contracts: 7/7. Live WinUI/workflow runs: NOT RUN.

Base `50f5fb088`.

## 2026-12-17 — Nudge the reviewed video playhead without editing output

Add accessible EN/IT Back/Forward 1 second buttons to the existing current decoder's preview. Both use the existing bounded pause/recheck/seek and leave marks, audio and exports unchanged. Forward refuses EOF and backward can return inside the timeline. Exact managed and neighboring source contracts: 221/221, including ten new policy cases; a stale centering assertion was bounded to its actual preexisting handler. Release-plan contracts: 7/7. Live WinUI/decoder/playback: NOT RUN.

Base `f4f552b50`.

## 2026-12-17 — Align the dry-run network observation plan with the assessor

The existing defensive owner-only dry-run plan normalizes its observation labels and describes the already-required matching control and disjoint intervals. No capture is started and no owner command dictionaries or triggers changed. Generator fixtures: 7/7 versus five original; new canonical-label test fails before the fix. Adjacent inert assessor: 15/15. Release-plan contracts: 7/7. Live traffic, capture and Windows: NOT RUN.

Base `5da06efa2`.

## 2026-12-17 — Retire a measured shortlist once its evidence changes

Observed replacement or withdrawal of a reviewed receipt invalidates the existing comparison and its manual handoff, even if an equal snapshot later returns. Unrelated inventory changes remain inert. Exact scoped policy/xUnit fixtures: 14/14 versus 8/14 before the fix. Release-plan contracts: 7/7. Live WinUI, provider, benchmark and AUTO: NOT RUN and unchanged.

Base `fbc2c3a3c`.

## 2026-12-17 — Navigate exact direct local functions in C# static constructors

The bounded syntax projection adds physical locations for direct local functions in unique static initializers after existing declarations, without evaluating code or publishing nested/lambda locals or case aliases. The C#-only epoch backfills compatible unchanged files and preserves IDs. Exact Roslyn and temporary SQLite: 13/13 versus 11/13; existing conversion controls unchanged. Release-plan contracts: 7/7. Live WinUI, LSP and native 50,000-file benchmark: NOT RUN.

Base `a9d252186`.

## 2026-12-17 — Preserve Markdown headings when an initial metadata probe fails

A leading horizontal rule without a bounded confirmed front-matter closing line now replays the original physical fragments through the normal heading/fence path and continues beyond the lookahead cap. Confirmed metadata handling stays separate. Exact extraction and synthetic temporary-file fixtures: 26/26 versus 23/26 before. Release-plan contracts: 7/7. Live Office/RAG runtime and Windows: NOT RUN.

Base `955cc9acc`.

## 2026-12-17 — Require a canonical signed manifest version literal

Signed source-proven manifest version text must be the same exact major.minor.patch spelling used by its installer and release URLs. Prefixes and whitespace remain acceptable only in the existing external tag discovery normalization, not signed metadata. Exact managed validation and inert discovery/asset/envelope checks: 147/147 versus 142/147 before. Release-plan contracts: 7/7. Live download, signing and Windows install: NOT RUN.

Base `a6c9e8dfb`.

## 2026-12-17 — Require typed Corporate sampling evidence

The existing acceptance evaluator accepts only a true sampler flag, positive integer sample counts and a nonnegative integer error total. A coerced string such as false or a missing error total cannot produce a clean PASS. No sampler, host settings or deployment behavior changed. Exact production AST evaluator passed the original suite and ten added inert cases; the earlier evaluator reproduces the false PASS. Release-plan contracts: 7/7. Live Windows, no-admin Corporate and actual network measurement: NOT RUN.

Base `7e1b21e87`.

## 2026-12-17 — Keep original-image comparison read-only while editing in Chat

Original comparison pauses the existing image edit controls and does not append to pending undo/redo history. Returning to the edited preview resumes the reviewed draft and existing save gate; original bytes remain untouched. Exact managed and neighboring source contracts: 19/19, expanded comparison contract fails on prior source. Release-plan contracts: 7/7. Live WinUI/image save: NOT RUN.

Base `ac7287d09`.

## 2026-12-17 — Retire incompatible historical speed in Model Hub

Apply the shared General Chat task gate to the unique exact desktop speed binding. The passive existing custody drops the prior result on a conflicting observed task; equivalent optional legacy metadata can offer a new review, not restore retired evidence. Exact scoped production and managed fixtures: 50/50 versus 46/50 before. Release-plan contracts: 7/7. Live WinUI, provider, benchmark and AUTO: NOT RUN and unchanged.

Base `73a816b57`.

## 2026-12-17 — Honor an explicit model ignore across all reviewed bindings

The existing desktop exact managed bindings now require an active row without an explicit ignore marker, so a stale active disposition cannot revive the Speed/Comparison/General Chat review. No transport, model ordering, download or authority change. Exact scoped production-method fixtures: 46/46 versus 43/46 on prior behavior. Release-plan contracts: 7/7. Live WinUI, provider and model performance: NOT RUN.

Base `476f36a55`.

## 2026-12-17 — Fit the GLB frame without changing the existing review

The GLB preview can fit and center the model without rotating it or switching the comparison. The camera policy is isolated from WinUI. The real server test project now explicitly compiles the pure camera, direction and goal-preview ownership types; MSBuild item evaluation verified source inclusion without the panel. Focused exact production-source managed/wiring: 22/22. Release-plan contracts: 7/7. Live WinUI/renderer and complete solution build: NOT RUN.

Base `58c9f6447`.

## 2026-12-17 — Reject ambiguous outcome and counter identities in shared TRX evidence

The common bounded TRX reader rejects alternate case/namespace representations of consumed result-summary, counter and result-row evidence. Unrelated extensions and legacy missing identity are unchanged. Existing suite plus eight new synthetic cases passed; six false passes reproduce on the prior parser. Adjacent DPI evidence: 97/97. Release-plan contracts: 7/7. Live VSTest execution, Windows and native acceptance: NOT RUN.

Base `b52f4f777`.

## 2026-12-17 — Navigate standalone Go constants in Saved Symbols

The existing bounded constant-spec projection now publishes unambiguous top-level standalone declarations at their physical lines as well as grouped declarations. It does not evaluate source. A Go-only refresh preserves graph identities and manual relationships and withdraws invalidated entries. Focused exact parser/index/real temporary SQLite: 14/14 versus 12/14 before. Release-plan contracts: 7/7. Live WinUI, LSP and native 50,000-file benchmark: NOT RUN.

Base `1f32fa5c0`.

## 2026-12-17 — Require a strictly typed release asset byte length

GitHub discovery no longer treats a quoted number, fraction, exponent, Boolean, null or overflow as an authoritative package or envelope length. Invalid data does not grant secure installer readiness, while an otherwise valid published release remains visible. Existing size/hash/signature and installation consent are unchanged. Exact linked managed fixtures: 141/141 versus 134/141 before. Release-plan contracts: 7/7. Live release endpoint, package verification on Windows, signing and install: NOT RUN.

Base `81e884a6c`.

## 2026-12-17 — Compare two exact text storyboard scenes in normal Chat

The saved-board comparison uses exact numbers or unique quoted titles in the same current text-only conversation, checks its durable history again before display and reports only changed text fields. Nothing is saved, opened or rendered; pinned media comparisons retain their existing formatter and behavior. Managed parser, projection, JSON and wiring: 120/120. Release-plan contracts: 7/7. Live WinUI/Windows history: NOT RUN.

Base `44bb44bc9`.

## 2026-12-17 — Refuse exact external usage when a heartbeat contradicts identity

An otherwise compatible empty SSE envelope does not count as a reply but its declared ID/model must agree. Malformed or contradictory evidence before or after usage cannot certify exact accounting; anonymous and consistent heartbeats are accepted. Visible contents/finish are unchanged. Exact SDK/Roslyn offline provider usage fixtures and wiring: 202/202 versus 195/202. Release-plan contracts: 7/7. Live providers and Windows: NOT RUN.

Base `8c00b1f2f`.

## 2026-12-17 — Do not certify empty partial Corporate footprint scans

The existing defined-scope before/after observations carry a strict Boolean coverage result. Inaccessible or missing scans cannot certify absence of changes; counts remain diagnostic and private enumeration errors are not serialized. Scope and host action policy are unchanged. Exact PowerShell AST-linked inert fixtures: 53/53; prior original 38/38 and expanded incomplete-empty case fails before the fix. Release-plan contracts: 7/7. Live files/registry, Windows and no-admin Corporate: NOT RUN.

Base `87e7ea8af`.

## 2026-12-17 — Keep Android history responses on the latest exact open

A new local open ticket retires the previous open before cancellation and gates its eventual response, errors and existing media lookup. A same-route rapid A/B/A selection cannot recover an earlier reply. New sidebar Chat, Incognito entry and paired Core replacement retire the local ticket. No new transport or saved visibility. Exact offline Kotlin/JUnit: 29/29 and three PSI checks. Release-plan contracts: 7/7. Live paired devices and APK: NOT RUN.

Base `0cf5ac369`.

## 2026-12-17 — Keep historical General Chat speed bound to the current eligible publisher task

Initial capture and locked final publication apply the existing General Chat task exclusions. Corrected embedding, similarity or text ranking observations cannot borrow a previous chat measurement at the same byte pin. Exact linked managed synthetic file/plan fixtures: 37/37 versus 34/37 before; unrelated desktop wire fixture excluded. Release-plan contracts: 7/7. Live model, benchmark, provider or AUTO: NOT RUN and unchanged.

Base `752b679fc`.

## 2026-12-17 — Confirm exact Playnite HotPlug placement before accepting evidence

The final dwell is only a candidate. The same fullscreen HWND is checked around fresh identities and topology; replaced, stale, malformed or missing observations are NOT RUN, not success. No app, setting, startup or placement behavior changed. Exact PowerShell synthetic policy/source fixtures: 141/141; prior fixture set 130/130 and direct PASS fails the new wiring assertion. Release-plan contracts: 7/7. Live Playnite/TV/Windows: NOT RUN.

Base `499dc9292`.

## 2026-12-17 — Inspect the exact saved text-only scene by title

Use the same-chat durable storyboard and exact view to resolve the existing quoted-title EN/IT instruction for text-only scenes. Ambiguity yields candidate numbers, no text or media; no saved history is modified. Focused managed parser, projection, JSON and source wiring: 114/114. Release-plan contracts: 7/7. Live WinUI, OS history and renderer: NOT RUN.

Base `9764aafaf`.

## 2026-12-17 — Reject ambiguous timing identities in native DPI evidence

Dated TRX cannot qualify when a known run or case timing field is present under a contradictory case or namespace alias. Unrelated XML extensions and legacy undated diagnostics remain compatible. Exact PowerShell synthetic receipts: 97/97 versus 93/97 before; all four added defects were missed by the old checker. Release-plan contracts: 7/7. Live Windows and display scaling: NOT RUN.

Base `56d2f1b4d`.

## 2026-12-17 — Move a saved storyboard scene after an exact anchor from Chat

Before/after scene ordering uses the same exact reviewed source/anchor and saves only the existing resolved ordinal. Both story modes retain their exact checkpoint and undo; no media is changed or rendered. Focused managed parser, projection, JSON roundtrip and wiring: 110/110; seven C# syntax checks passed. Release-plan contracts: 7/7. Live WinUI and rendering: NOT RUN.

Base `11de29eef`.

## 2026-12-17 — Bind Trending shortlist comparison to exact publisher observations

The read-only server shortlist freezes compatible publisher metadata and feed position alongside the same Standard byte pin. Equivalent tag reorder remains accepted, while changed cohort facts retire the comparison without changing ranking or authority. Exact managed and inert publisher fixture checks: 100/100 versus 96/100 before. Release-plan contracts: 7/7. Live provider, Windows and benchmark: NOT RUN.

Base `03643a8c0`.

## 2026-12-17 — Refuse multiple outward shells at final STL export

The final welded-coordinate export check tests signed volume only when multiple closed shells survived. It refuses more than one outward winding, while an inward-oriented cavity fixture remains accepted and the imported-mesh inspector is unchanged. This is not a containment or self-intersection claim. Exact focused geometry and actual synthetic CSG clip/stand checks: 13/13 versus 11/13 on the parent. Release-plan contracts: 7/7. Live Chat, Windows, slicer and printer: NOT RUN.

Base `634ff4ea4`.

## 2026-12-17 — Ground Corporate close-window evidence in the same live app

The existing shutdown scenario requires a starting app window, an accepted close request, and the same surviving process generation without a main window after the existing observation interval. A similarly named Core process or unaccepted close cannot satisfy it. This does not claim independent tray-icon visibility. The exact AST-grounded synthetic suite passed including seven inert transitions and typed evidence checks; the prior parser falsely accepted the Core-only fixture. Release-plan contracts: 7/7. Live Windows, actual shutdown and no-admin Corporate acceptance: NOT RUN.

Base `d143a408a`.

## 2026-12-17 — Reject ambiguous consumed fields in Android retained history

The existing history admission derives its consumed fields from the actual typed document and rejects conflicting duplicates or case aliases before projection. A substituted final Messages array cannot silently override an earlier one. Private markers and identity remain independently checked; nested/unrelated extensions do not become evidence. Exact Kotlin/JUnit: 28/28 versus 27/28 before; two Kotlin PSI checks. Release-plan contracts: 7/7. Live pairing, APK build/storage and Android restart: NOT RUN.

Base `af96fcdeb`.

## 2026-12-17 — Confirm guided analog mapping only after an observed release

The existing wizard keeps direction/range as a candidate after three matching travel frames and commits the draft step only after the same axis has two stable rest observations. Gapped, stale, invalid, known conflicting or changed-layout observations cannot finish that candidate. Digital buttons/hats, explicit save, TV hot-plug and Playnite are unchanged. Exact linked synthetic and view wiring: 95/95 versus 85/95 with the prior immediate-advance behavior. Release-plan contracts: 7/7. Live Windows, physical controller and Playnite: NOT RUN.

Base `8b8f6467d`.

## 2026-12-17 — Keep surrounding saved context with the selected diff match

Existing literal saved-diff search resolves surrounding lines again from the exact selected match when an already opened context follows Previous or Next. Hidden context stays hidden and a change of search or panel ownership still clears it. No access to files, Git, permissions or Apply. Focused managed and wiring: 60/60 plus two syntax checks, and exact extracted event handler passed with inert controls; the old handler lost context on Next. Release-plan contracts: 7/7. Live WinUI/actual workspace: NOT RUN.

Base `8cd748c14`.

## 2026-12-17 — Keep reviews bound to exact Standard publisher metadata

Standard candidate comparison carries the same saved publisher access flag, declared task, architecture and value-copied ordinal tag set in addition to the prior file/license evidence. New metadata cannot reuse an old review, while reordering identical tags remains compatible. Exact focused managed and source wiring: 255/255 versus 251/255 before. Release-plan contracts: 7/7. Live WinUI, publisher, benchmark or promotion: NOT RUN. No authority, download, model ordering or runtime change.

Base `3064c3587`.

## 2026-12-17 — Reject ambiguous known fields in read-only Computer Use receipts

The presenter and dispatch summary reconcile only unambiguous canonical consumed fields; an aliased optional evidence set cannot look like absence. Unrelated nested and legacy extension fields do not affect presentation. Exact inert focused checks: 98/98 versus 90/98 on the prior parser; seven separate key-producing tests were not run. Release-plan contracts: 7/7. Live verifier, key/signing, actual actions and Windows UI: NOT RUN.

Base `593ad6f88`.

## 2026-12-17 — Review the opposite GLB directions in normal Chat

Add bottom, rear and opposite-side choices through the existing orthographic projection and shared exact comparison camera. Existing camera indices and file/edit behavior are unchanged. Invalid directions no longer fall back to orbit and retired/detached previews cannot publish queued frames. Focused managed direction/ownership and wiring checks: 15/15; four C# syntax checks passed. Release-plan contracts: 7/7. Live WinUI, actual GLB preview and renderer performance: NOT RUN.

Base `d9f6f8824`.

## 2026-12-17 — Navigate exact Go grouped constants in Saved Symbols

The syntax projection adds physical declaration navigation for valid bounded grouped package-level constant names, rejecting ambiguous alias/local/lexical decoys without evaluating values. A Go-only epoch refresh preserves file, older symbol and manual relation IDs and withdraws invalid edits. Focused exact parser, index and real temporary SQLite tests: 28/28 versus 26/28 on the parent. Release-plan contracts: 7/7. Live WinUI, LSP and native 50,000-file benchmark: NOT RUN.

Base `abcf31c53`.

## 2026-12-17 — Normalize inline Ollama image wire data without changing decoded bytes

The existing Chat and Generate translation re-encodes validated image bytes without caller-inserted whitespace and confirms complete PNG/GIF media type signatures. Byte order, visibility, model/tool permissions and file bounds are unchanged. Exact managed and inert HTTP entry-point checks: 135/135 versus 125/135 before the fix; two C# syntax checks passed. Release-plan contracts: 7/7. Live Ollama clients, image decoding and provider runtime: NOT RUN.

Base `a43a85df4`.

## 2026-12-17 — Bind Vulkan budget admission to the fresh capture's timestamps

The planning capture now binds the selected adapter row to its UTC start, the assembled snapshot and the decision time. Recent but pre-capture or contradictory observations cannot drive allocation; zero and existing unknown-capacity fallback remain distinct. Exact synthetic planning and budget checks: 68/68 versus 59/68 on the prior implementation. Release-plan contracts: 7/7. Live DXGI/PDH/AMD/Intel/NVIDIA and Windows acceptance: NOT RUN.

Base `3a55670f3`.

## 2026-12-17 — Compare exact saved before-and-after scene prompts in normal Chat

The existing bilingual comparison now also supports text-only stories, using the durable selected story and same-view revision. Missing, stale, private and cross-chat history cannot be compared. Existing pinned-media behavior is unchanged; no media is displayed, rendered or modified, and no new history write occurs. Focused managed and wiring checks: 110/110 including seven plan contracts. Prior comparable 106/107; three helper cases were unavailable before. Live WinUI and native history interaction: NOT RUN.

Base `955ee545a`.

## 2026-12-17 — Reorder a proposed combination of existing draft outputs

Move earlier/later in the existing Combine outputs editor only changes the reviewed selection order. Exact step/slot, canonical edges and open editor ownership are checked; a separate existing Add action can still append just a blank final draft step with undo. No network, publication, run or tool dispatch. Exact managed and source wiring: 95/95 versus 84/84 seeded parent; extracted handler checks and three C# syntax checks passed. Release-plan contracts: 7/7. Live WinUI and any workflow execution: NOT RUN.

Base `b5a960cda`.

## 2026-12-17 — Preserve authored hash signs in Markdown citations

Markdown extraction distinguishes a whitespace-separated closing ATX delimiter from authored trailing hashes. Existing fences and positive scope remain unchanged; an unchanged historical index must be rebuilt or re-imported. Exact managed extractor and real temporary SQLite RAG tests: 102/102 versus 97/102 on prior source, including exact file, heading and citation evidence beside a decoy. Release-plan contracts: 7/7. Live Office, inference and Windows acceptance: NOT RUN.

Base `c75d9c29a`.

## 2026-12-17 — Require a direct complete release response for availability

The latest-release check cannot confirm an update from a redirect, HTTP partial success, or a range-marked 200 reply. Signed package and detached-envelope CDN transfers continue to use their separate existing transport; no verification, authorization or install change. Exact linked managed discovery, asset and envelope fixtures: 134/134 versus 127/134 before the fix. Release-plan contracts: 7/7. Live release endpoint, package verification on Windows, install and signing: NOT RUN.

Base `4a1fa8e26`.

## 2026-12-17 — Keep Corporate audit paging on its verified Core

Earlier-page reads and manual retries use the exact Core pinned to the recent verified Corporate checkpoint. A changed or unavailable peer cannot dispatch, publish rows, react to another Core's denial, or rearm retry. No account, role or privilege change. Exact focused extracted-handler and source-wiring checks: 14/14 versus 8/13 comparable prior. Release-plan contracts: 7/7. Live WinUI, actual Core and Corporate environment acceptance: NOT RUN.

Base `be2fea0aa`.

## 2026-12-17 — Resize Chat image copies by exact width or height

The existing Resize copy dialog supports longest edge, exact width and exact height, keeping proportions within deterministic pixel rounding and preserving the source image. Choice and exact visit retire the old preview after any axis change and still gate preview, confirmation, PNG dimensions, pixel readback and separate publication. Focused managed pixel, geometry and wiring checks: 136/136 versus 129/129 baseline; three C# syntax checks passed. Release-plan contracts: 7/7. Live WinUI, encoding/save, and native media acceptance: NOT RUN.

Base `0406a7e34`.

## 2026-12-17 — Reject contradictory publisher bytes at a saved immutable model pin

Both broad and exact refreshes preserve the last valid observation if a complete public Standard publisher claim changes the SHA-256 or size at the same immutable revision and file path. A true new commit and loss of metadata still use their existing paths. Exact service/catalogue and inert publisher HTTP checks: 60/60 versus 56/60 on the parent. Release-plan contracts: 7/7. Live provider/download, hardware, runtime and promotion: NOT RUN. AUTO unchanged.

Base `18768ed5c`.

## 2026-12-17 — Distinguish estimated capacity from measured memory in Model Hub

Standard text discovery now labels known capacity-only results as estimates, contrasting them with dated selected-adapter memory evidence. Unknown, media and advanced case wording is preserved and no admission, download, model ordering or authority changes. Exact managed and source-wiring checks: 250/250 versus 246/250 on the original code with the same tests. Release-plan contracts: 7/7. Live WinUI, device memory and native model validation: NOT RUN.

Base `6443939b0`.

## 2026-12-17 — Admit only the exact retained conversation when reopening Android history

Before an ordinary saved chat is displayed, the existing paired response must have the selected ID both outside and inside the document. Explicit private markers, malformed values, duplicates and case aliases are refused before restoring chat or media; legacy omission and canonical false remain valid. User-visible refusal does not include decoder fragments. Exact focused Kotlin/JUnit: 26/26, including five new test methods plus three Kotlin and two Android XML syntax checks. Release-plan contracts: 7/7. Gradle/APK, actual paired devices and restart isolation: NOT RUN.

Base `b1e161271`.

## 2026-12-17 — Check serial case timing in dated native DPI evidence

Within each native 100/125/150 scale run, checked case intervals must be positive, remain inside the run, and not overlap after clock normalization. Back-to-back cases and unordered TRX rows are valid; legacy undated reports stay incomplete. Exact PowerShell synthetic evidence checks: 93/93; 89/89 old fixture set and three expanded cases reproduce false acceptance with the old checker. Release-plan contracts: 7/7. Actual WinUI, monitor/scaling and full native DPI matrix: NOT RUN.

Base `01df56814`.

## 2026-12-17 — Check diagonal clearance when verifying a round STL bore

The existing round-bore confirmation now samples diagonal rays near both opening bounds. Synthetic CSG proves that equal-volume oblique ellipses which matched all old cardinal witnesses are refused, while the circular control is accepted. Focused builder/geometry checks: 26/26 versus 24/26 exact prior. Production managed resize/restoration for centered/offset plates and a two-hole raised stand: 4/4 on both versions; flat-bed cable clip: 1/1 from unchanged builder. Release-plan contracts: 7/7. Live Chat/3D UI, Windows, slicer and printer: NOT RUN.

Base `1a48d759d`.

## 2026-12-17 — Reject explicit provider stream errors in benchmark evidence

The existing comparison scanner now withholds valid-cell evidence for dispatched data-bearing SSE error events, including case aliases, after DONE or when the stream ends before dispatch. Ordinary diagnostics and timing still exclude these payloads. Exact embedded PowerShell scanner and cell fixtures: 263/263; prior suite 254/254 and the expanded suite reproduces the earlier false-positive. Release-plan contracts: 7/7. Live providers, model benchmarks and native Windows: NOT RUN.

Base `c623752da`.

## 2026-12-17 — Review shared input changes between saved workflow versions

Default comparison shows where the exact literal shared-input marker was added, removed or repeated by saved step position. It uses the same ordinal nonrecursive match logic as expansion without supplying an input, reading values by default, dispatching, or changing authorizations. Exact focused saved/draft, comparison and wiring tests: 74/74 versus 68/71 comparable prior, three new helper-specific cases not applicable before. Release-plan contracts: 7/7. Live WinUI and workflow execution: NOT RUN.

Base `e47ad3d83`.

## 2026-12-17 — Compare the original image with the current Chat canvas edit

The existing canvas dialog offers Show original from the same bounded oriented bitmap and preserves its fit, placement and background selections. The original does not acquire save authority, and returning to the canvas redraws it under the existing exact visit and choice checks. Managed pixel, geometry and wiring checks: 112/112 (110 prior plus two new); three C# syntax checks passed. Release-plan contracts: 7/7. Live WinUI, file decode and save: NOT RUN.

Base `7c016cccb`.

## 2026-12-17 — Find exact matching files beyond the saved-diff result limit

Count matching files over the already-admitted snapshot before the 128-row display cap. Selecting a result group narrows the existing saved-file scope and reruns the same literal query and side only while its review owns the panel. No new access to files, Git, permissions or Apply. Focused managed planner, read-only and wiring tests: 60/60; extracted real view callback against inert controls: 2/2. Release-plan contracts: 7/7. Live WinUI and actual workspace interaction: NOT RUN.

Base `d75fd1a5a`.

## 2026-12-17 — Protect Corporate Portable paths under inherited cmd settings

All three generated launchers disable delayed expansion locally before deriving the package path. Finished ZIP validation checks the required preamble and path resolution order; existing Offline, permitted model-transfer, and CPU-only settings are unchanged. Static PowerShell AST and wrapper-policy fixtures: 11/11; the old wrapper fails the inherited-mode check. Release-plan contracts: 7/7. Windows cmd invocation, ZIP production build, no-admin launch and clean-Corporate-machine acceptance: NOT RUN.

Base `b65d8dee1`.

## 2026-12-17 — Require complete awake slot evidence before passive 4B retirement

The existing passive probe now binds full quiet slot coverage to the exact launch's explicit parallel count. With missing or incompatible descriptor metadata the awake path returns unconfirmed; the existing authenticated sleep path, stop scope, lease, time budget and foreground behavior are unchanged. Focused exact managed tests with inert local dependencies: 59/59; 46/51 comparable prior checks, with eight new descriptor API cases not expressible before. Release-plan contracts: 7/7. Live llama.cpp runtime, Windows, timeout and measured VRAM recovery: NOT RUN. No held path was enabled.

Base `a8a88a7f9`.

## 2026-12-17 — Check reasoning as a bound subset of MCP output accounting

Within the selected accounting phase of each streamed MCP round, a positive reasoning subtotal must agree with the completion count in its own report. Contradictions no longer certify output or combined totals, while valid prompt/cache counts, visible text and existing tool dispatch remain unchanged. Actual managed loop with inert in-memory SSE: 13/13 new cases versus 5/13 before the fix, plus 39/39 selected regressions on both sides using equivalent in-memory transport. Release-plan contracts: 7/7. Live providers and Windows: NOT RUN.

Base `e09530569`.

## 2026-12-17 — Navigate exact Go array fields with arithmetic lengths

Recognize bounded decimal/qualified-name arithmetic in syntactic Go array lengths without executing code, resolving constants or turning generic embeddings into named fields. Reobserve affected unchanged Go files using the Go epoch without rebuilding unrelated language projections. Focused source and real temporary SQLite tests: 26/26 versus 24/26 before the change, with stable IDs and withdrawal of invalid edits. Release-plan contracts: 7/7. Live WinUI, LSP and 50,000-file benchmark: NOT RUN.

Base `42f2c9ade`.

## 2026-12-17 — Require dated guided media cache evidence for conditional refresh

A prior local search response with a future, unspecified or missing timestamp cannot carry its validator into a guided catalogue refresh. Fresh response bodies can replace it; same-page valid dated conditional reuse and multi-page safeguards are unchanged. Exact managed service/store and publisher fixture tests: 29/29 versus 26/29 before the fix. Release-plan contracts: 7/7. Live publisher, ComfyUI, Windows guided setup and image/video acceptance: NOT RUN.

Base `6ebc072c3`.

## 2026-12-17 — Insert scenes into a text-only storyboard from normal Chat

The existing EN/IT natural-language insertion command adds new scene text before the selected scene, including in a reopened text-only storyboard. The saved anchor and checkpoint prevent a concurrent edit from changing what was selected. Existing scene identities and text are preserved; no character media, provider, or render is involved. Focused managed and source-linked checks: 107/107 including 7/7 plan contracts, versus 103/107 before the fix. Live WinUI, Windows history, image and video generation: NOT RUN.

Base `25fd47acc`.

## 2026-12-17 — Confirm exact Playnite startup placement before accepting evidence

A successful placement dwell now produces a candidate only. Fresh process and topology inventories are bracketed by the same visible Fullscreen window on the selected monitor; a changed, stalled, late or unavailable final sample cannot certify success. PowerShell policy, fixtures and source wiring: 130/130; the earlier suite was 118/118 and the prior direct PASS fails the first new assertion. Release-plan contracts: 7/7. Windows, actual Playnite startup and HDMI/TV placement: NOT RUN. No settings or Playnite launch behavior changed.

Base `8fdac56a4`.

## 2026-12-17 — Re-attest a reviewed GGUF runtime before transfer

A fresh exact publisher lookup must retain the reviewed task and GGUF architecture along with the existing license and byte pin before the transfer. Also distinguish case-only aliases from repeated basenames in distinct paths in the publisher fixture; no assertions were removed. Focused managed provider/discovery tests with inert HTTP fixtures: 52/52, versus 48/52 with the earlier service on the repaired and expanded fixture set. Release-plan contracts: 7/7. Live provider/download, hardware, runtime and promotion: NOT RUN.

Base `11c013c22`.

## 2026-12-17 — Shorten the lifetime of the Incognito request buffer

Private HTTP parsing now clears its dedicated byte buffer before forwarding to the existing text path or sending a rejection. Only parsed input survives for inference; the change does not claim to erase all application or framework memory. Focused endpoint checks with ASP.NET DefaultHttpContext and instrumented request/response streams: 31/31 versus 29/31 on the prior endpoint with identical tests. Release-plan contracts: 7/7. Live runtime and physical phone/PC pairing and restart: NOT RUN.

Base `9fb69998a`.

## 2026-12-17 — Keep Playnite Console support during game-exit grace

Core now projects confirmed game-session activity independently of process count. The existing watcher consumes both before it declares owned or external Playnite settled or confirms early support-app cleanup. Focused managed policy, watcher and Core wiring tests: 42/42, versus 37/42 with the earlier policy and an inert property on the old DTO. Release-plan contracts: 7/7. Live Playnite, WinUI, a physical TV/controller and native resource restoration: NOT RUN.

Base `e9a9e8584`.

## 2026-12-17 — BIC-11 native Ollama usage evidence

Native Ollama exact output counts now require a coherent reasoning subset and completion total in the same report. Exact managed buffered and streaming fixture checks: 176/176 versus 170/176 before the fix. Seven outer handler/pump integration cases were excluded from the focused harness. Release-plan contracts: 7/7. Live SDK/provider, native Windows and benchmarks: NOT RUN.


## 2026-12-17 — PRX-AUTO goal preview ownership

Opening a new preview or hiding/unloading the workspace retires the previous local dialog chain. Both existing scope choices still require live ownership of the exact review. Managed visit and source-wiring checks: 2/2; three C# syntax checks passed. Release-plan contracts: 7/7. Live WinUI, external actions, game-triggered pause and stop/recovery: NOT RUN.


## 2026-12-17 — BIC-08 explicit document evidence

The selected filename now scopes search without counting as content evidence. The named subject must occur as a whole term in a passage or its heading before passing the relevance gate. Focused SQLite/FTS, citation and scoped failure regressions: 78/78 versus 76/78 before the fix. Release-plan contracts: 7/7. Live Office, inference and Windows acceptance: NOT RUN.

## 2026-12-17 — Preserve recorded publisher identity during managed update discovery

- BIC-16: The existing managed GGUF update check retains the exact publisher and path pin even when the display inventory omits a stale provenance observation. A missing observation is not permission to change directory or basename identity; the installed file is rehashed before a verified update offer. Unreadable ownership refuses; true legacy absence remains distinct. No settings, update launch or download behavior changes.
- Validation against the patch on source matching 2e126e9: 83/83 focused exact managed source/store cases with synthetic local files and in-memory metadata replies, plus seven plan contracts. Native, live publisher requests and actual managed updates: NOT RUN.

## 2026-12-17 — Keep Create result actions reachable at narrow widths

- BIC-06: The measured Gallery action layout also serves Create's result actions, stacking them when they do not fit rather than extending beyond the result viewport. Captions wrap and controls retain names, action order and handlers. Collapsed controls do not occupy space. This does not start a picker or change media, settings or permissions.
- Validation against the patch on source matching 2e126e9: 10/10 committed managed width/wiring tests plus three exact-panel tests using inert control primitives; the new Create wiring assertion failed against the original. Seven plan contracts and changed source syntax passed. Real WinUI/DPI, keyboard, media and Windows playback: NOT RUN.

## 2026-12-17 — Do not mark incomplete structured Ollama-compatible replies as successful

- BIC-05: When the caller requests a structured format on compatible [Chat](https://docs.ollama.com/api/chat) or [Generate](https://docs.ollama.com/api/generate), the translator requires one complete bounded JSON response before clean completion. Duplicate keys, partial values and text outside the JSON cannot produce success. Existing tools-only and ordinary text behavior remain; an already exposed partial stream ends in an error. This validates JSON shape, not full JSON Schema conformance.
- Validation against the patch on source matching 86dcbb2: 19/19 exact managed buffered and stream translator/wiring cases versus 11/19 substituting prior buffered behavior with a compile-only adapter. Seven plan contracts and changed source syntax passed. Actual Ollama SDK/provider, hosted transport and native inference: NOT RUN.

## 2026-12-17 — Compare direct saved input wiring between workflow versions

- PRX-AUTO: When a step retains the same direct dependencies, the exact version comparison distinguishes changed saved text in those inputs from a change in their own dependency positions or order. Output is bounded and labels direct evidence only. No raw detail, transitive runtime inference, save, dispatch or mutation was added.
- Validation against the patch on source matching 4dd57c1: 34/34 exact managed saved comparison, view wiring and policy checks versus 32/34 on the prior implementation. Seven plan contracts passed. Native WinUI, actual authoring and live workflows: NOT RUN.

## 2026-12-17 — Rebuild ordinary history for every portable Chat import

- BIC-15: Every portable Chat restore first reconstructs the known retained-history schema instead of trusting a plain legacy database whose private tables happen to be absent. Private or ambiguous rows, unrelated references and historical deleted fragments do not enter the new DB. The result count reflects admitted rows, not the manifest's raw declaration. Local-only rollback remains byte-preserving.
- Validation against the patch on source matching e884566: 43/43 focused exact managed cases including actual restore into both synthetic SQLite history targets, corrupt/unknown layout refusal and seven plan contracts. Prior restore behavior passed 38/43 through a return-type adapter and kept the older unprojected history. No private data used. Physical paired devices, Windows restore and full installation: NOT RUN.

## 2026-12-17 — Keep Vulkan planning on the selected discrete adapter

- BIC-04: Standard adaptive Vulkan planning obtains a current budget only after the existing complete device listing identifies the selected ordinal and the same exact discrete DXGI topology still holds before and after the sample. Unknown or ambiguous evidence retains baseline launch parameters; an observed zero remains a real value. No reclaimed memory is credited without an exact adapter. Existing Corporate and adaptive CUDA behavior are unchanged. This is planning evidence, not native runtime selection proof.
- Validation against the patch on source matching 3d2bba1: 15/15 focused exact linked selector/topology/telemetry checks, versus 14/15 prior launch wiring with the additive helper. Seven plan contracts passed. Windows driver, eGPU, physical measurement/launch and resume: NOT RUN.

## 2026-12-17 — Compare signed update issue times in explicit UTC

- BIC-07: The shared update verifier now accepts the explicit UTC issue timestamp emitted by the release tool and refuses missing or localized timezone declarations before evaluating the existing future-time bound. The signature, release package identity, consent and install policies are unchanged.
- Validation against the patch on source matching 3d2bba1: 63/63 focused managed cases in each of UTC, Honolulu and Auckland process-local timezones with ephemeral synthetic RSA, versus 56/63 prior in Honolulu. A signed future offset reproduced inconsistent earlier acceptance. Seven plan contracts passed. Actual certificates, real installer/UAC, Windows and publication: NOT RUN.

## 2026-12-17 — Keep exact provider token counts off contradictory response frames

- BIC-11: An OpenAI-compatible stream can no longer certify exact usage when a canonical non-null error or ambiguous error alias appears before or in the final report. The parsed usage report requires the explicit empty choices envelope. Earlier visible output, model/ID binding and existing transport behavior are unchanged; missing or contradictory accounting is not a measured zero.
- Validation against the patch on source matching 3d2bba1: 208/208 focused exact stream/UTF-8 reader, usage and plan checks versus 196/208 substituting the prior accounting. Live provider, account, model inference and Windows: NOT RUN.

## 2026-12-17 — Keep exact-file symbol navigation on its reviewed Core

- BIC-10: File outline and in-file search reached from an attested Saved Symbols match now go through the same Core and original scope. A replacement process cannot inherit the match even at the same endpoint. Dependent navigation and restore refuse stale sources; ordinary legacy whole-repository browsing remains read-only. No source body or live index is loaded through this change.
- Validation against the patch on source matching 36e9275: 110/110 exact managed cases including temporary SQLite, peer and exact UI/transport wiring, with 101 prior managed regressions and seven plan contracts. Native WinUI/Core sockets, exact on-device LSP and 50,000-file benchmark: NOT RUN.

## 2026-12-17 — Keep queued inpainting bound to the reviewed image and mask

- BIC-13: Inpainting retains checksums of the validated source and mask across the queue. The dispatcher refuses changed bytes or workflow before entering the GPU lane, then uses the same prepared bytes for the built-in runner. Source and mask are bounded; exact accepted geometry and the direct runner path remain supported. This does not certify pixels or native output.
- Validation against the patch on source matching 36e9275: 12/12 focused managed fixtures including replacement of either source or mask with the same geometry, versus 11/12 substituting prior generation wiring. Seven plan contracts and changed source syntax passed. Actual GPU/ComfyUI/Windows, image decoders and renderer: NOT RUN.

## 2026-12-17 — Keep known GGUF listing evidence through manual review

- BIC-16: Both search surfaces hold the displayed repository revision and an immutable part selection through the exact final review. The same filename with changed known bytes, size, revision or malformed ordering cannot silently replace the reviewed part. Missing legacy evidence may acquire newly verified pins and the separately displayed projector remains independent. No download or authority is added.
- Validation against the patch on 36e9275: 263/263 focused exact managed presentation, onboarding and wiring cases including seven plan contracts. Prior review with additive fixture signatures passed 253/263. Both changed WinUI files parsed. Live publisher, download and Windows: NOT RUN.

## 2026-12-17 — Compare cache conditions across the exact measured shortlist

- BIC-16: Two measured challengers with known contradictory cache conditions cannot enter the same visible rank merely because the older incumbent's cache accounting is unknown. The existing per-repetition accounting also permits equal fractions where tokenizer totals differ. Single-challenger policy, execution and routing authority are unchanged.
- Validation against the patch on e4f9233: 127/127 focused exact evaluator, shortlist, on-disk fixture and plan cases, compared with 125/127 prior; both known contradictory scenarios were previously accepted. Actual model, runtime, network and Windows benchmark: NOT RUN.

## 2026-12-17 — Recheck Playnite closure before confirming the foreground return

- The passive ControllerSwitchReturn observation treats the first focus match as a candidate. The same exact PaRuX foreground window must bracket a fresh Playnite closure and unchanged monitor topology before the deadline. Replacement, timing, unavailable or changed observations cannot certify return. No startup, focus, input or TV-setting behavior is changed.
- Validation against the patch on e4f9233: 118/118 synthetic and source/PInvoke declaration compilation checks (no native call) versus 105 existing cases on prior source; seven plan contracts. Present Playnite, real TV, controller and Windows foreground return: NOT RUN.

## 2026-12-17 — Keep live result finalization within one bounded opened artifact

- BIC-13: Live media now admits the length of one opened result against the existing profile and common 512 MiB inline ceiling, then reads exactly that length and an EOF probe. Built-in video, including one clip, verifies a complete MP4 envelope over the same returned bytes. Larger live output remains an explicit inline result limit; the separate recovery path-only rule is unchanged. No unrelated file is modified.
- Validation against the patch on e4f9233: 13/13 focused exact C# bounded reader, harmless real temporary files and structural MP4 cases, versus 12/13 substituting original generation wiring. Seven plan contracts passed. Real large renderer output, decoder/content quality, Windows and native workflow: NOT RUN.

## 2026-12-17 — Keep transcription language and elapsed time truthful

- BIC-13: The built-in Parakeet path uses the documented text result from [Transformers ASR](https://huggingface.co/docs/transformers/main/en/main_classes/pipelines#transformers.AutomaticSpeechRecognitionPipeline) rather than an arbitrary string conversion or the supplied language hint as detection. Create labels a valid elapsed measurement as processing time. Missing legacy timing and silent speech remain valid; malformed or contradictory results cannot become transcripts or trigger a replacement run.
- Validation against the patch on source matching 25d40b4: 19/19 exact managed parser and wiring cases versus 5/19 using earlier response and wiring behavior, plus seven plan contracts. Changed C# and embedded Python syntax parsed. Actual voice runtime, native microphone/ASR and Windows: NOT RUN.

## 2026-12-17 — Bind 50,000-file metrics to the exact passing execution

- BIC-10: The verifier now joins the exact named VSTest result, method execution and one test entry, then accepts only its single flat output. Missing or detached identities and contradictory nested failures cannot become benchmark evidence. Workload, current metrics and scheduling are unchanged.
- Validation against the patch on 25d40b4: 76/76 synthetic PowerShell evidence cases versus 64/76 with the prior verifier and seven plan contracts. Prior retained managed VSTest evidence was used only to confirm producer structure. Full 50,000-file workload, actual AST/LSP workers, benchmark numbers and Windows: NOT RUN.

## 2026-12-17 — Recheck exact local discovery advice after licence consent

- BIC-16: Before pinned admission, the same attested Core must still offer the reviewed repo, revision, file sizes and digests, quantization and licence through its existing local advice. A different top recommendation does not suppress the reviewed file if it is still eligible. Withdrawn or ambiguous evidence cannot admit a replacement. This does not start a provider refresh, claim an atomic publisher-policy lease, or change AUTO.
- Validation against the patch on 25d40b4: 200/200 exact managed and wiring cases including seven plan contracts, versus 188/200 substituting prior behavior with a compile-only adapter. Changed client and view parsed successfully. Live Core, publisher, download and Windows: NOT RUN.

## 2026-12-17 — Bound audio transcription input before local preparation

- BIC-13: Core refuses empty, malformed and oversized Base64 before it prepares a speech script, stages incoming audio or calls the local worker. The existing shared 45 MiB decoded limit now also protects server-side entry points; the accepted audio and fallback behavior are unchanged. Stage retirement after interrupted writes is a separate open issue.
- Validation against the patch on source matching 0a7154d: 12/12 focused exact managed decoder and wiring cases versus 11/12 substituting prior SpeechService wiring with the additive helper available, and seven plan contracts. Native microphone/audio, actual ASR, interrupted staging and Windows: NOT RUN.

## 2026-12-17 — Keep DPI reports scoped to one declared test computer

- BIC-06: The three-scale evidence checker requires compatible declared VSTest host labels on the exact measured rows and rejects aliases, mixed omission and contradictions. Entirely hostless historical reports remain diagnostic and cannot say complete. Output does not reveal the label and a reported match does not authenticate a machine or certify native DPI.
- Validation against the patch on source matching 0a7154d: 89/89 synthetic PowerShell evidence cases plus seven plan contracts. Targeted prior/new comparison saw the old verifier accept the mixed-host fixture and current reject it. Windows WinUI and physical 100/125/150 percent tests: NOT RUN.

## 2026-12-17 — Keep exact non-Chat publisher tasks out of guided Standard advice

- BIC-16: The existing negative publisher task rule now applies to each exact selected Standard Chat publisher part and to an unassigned installed model only when fresh publisher evidence matches its exact verified observation. A separate compatible artifact remains selectable. Legacy missing data and manual assignments do not acquire a new veto; there is no download or authority change.
- Validation against the patch on source matching 0a7154d: 117/117 focused actual advisor, quantization, catalogue and plan cases, compared with 112/117 from the prior Advisor. Live publisher network, downloads, inference and Windows: NOT RUN.

## 2026-12-17 — Keep guided onboarding receipt and role checks on the original Core

- BIC-16: Publisher-pinned admission refuses an unattested Core; subsequent exact transfer reads, current preference and role assignment use the same attested process transport and saved nonsecret identity, including a zero-job already-verified selection. A replacement at the same address cannot receive or confirm the pinned operation. Missing or unreadable preferences cannot authorize pinned assignment; legacy unpinned routing remains available. This does not claim atomic preference mutation or change AUTO authority.
- Validation against the patch on source matching 4a66410: 187/187 focused managed/wiring checks including seven plan contracts, versus 180/187 using prior orchestration with a compile-only adapter. Changed client and view parsed successfully. Live Core, actual sockets, Windows, downloaded models and role behavior: NOT RUN.

## 2026-12-17 — Keep plugin IDs and versions within ordinary storage leaf rules

- The existing plugin ID and version selectors now share the established portable storage leaf validator. Ordinary identifiers keep their normalized spelling and supported versions keep their case and SemVer spelling. Nonordinary names cannot be used for a storage leaf. There is no new install route, path mutation mechanism, or claim of current ownership, safe rollback or completed approval binding.
- Validation against the patch on source matching 4a66410: 18/18 pure exact-source plugin name-policy cases with the actual portable validators, plus seven plan contracts. Native filesystem behavior, any install/uninstall and Windows acceptance: NOT RUN.

## 2026-12-17 — Derive plugin inspection from one bounded archive snapshot

- The existing read-only plugin inspection derives the digest, manifest/permissions and signer from one bounded local ZIP snapshot, refuses duplicate normalized JSON entries and validates actual per-entry size against the declaration. Inspection grants no approval or installation authority. No new route, installation, trust, rollback or extraction-to-disk behavior is included. The separate exact-reviewed installation route remains held pending owned staging, no-replacement and rollback safety.
- Validation against the patch on 4a66410: 3/3 exact-source cases using harmless local ZIP fixtures, compared with 1/3 on the exact prior service. Seven plan contracts passed. Real plugin action, Windows and live endpoint: NOT RUN.

## 2026-12-17 — Undo the most recent text-only storyboard prompt edit in Chat

- An explicit Italian or English instruction can restore the exact previous text of a scene within the active, saved text-only storyboard. The current edit receipt and exact history must still match. The new text revision does not touch title, ordering, other scenes, pinned media or any renderer. The existing pinned-story undo remains separate and there is no permanent button.
- Validation against the patch on source matching ffcd4c9: 104/104 exact managed routing, JSON reopen, storyboard timeline and plan cases, compared with 96/104 using the prior logic and compile-only fixture constants. Native WinUI, durable in-app writing and rendering: NOT RUN.

## 2026-12-17 — Reject ambiguity in the paired benchmark schedule before work begins

- BIC-03: The campaign refuses invalid or duplicate context/concurrency cells, including different labels that expand to byte-identical fixed prompts. The same prompt-shape calculation constructs the admitted workload and leaves valid prompt bytes unchanged. No provider or evidence output is opened for a rejected schedule.
- Validation against the patch on source matching ffcd4c9: 15/15 schedule checks, 254/254 existing cell/report checks, seven transport fixtures and seven plan contracts. Prior and new valid prompt bytes matched in 39 isolated checks. No external traffic, model benchmark, Windows or live provider campaign: NOT RUN.

## 2026-12-17 — Find unchanged context inside exact saved diffs

- BIC-09: The current saved-diff search has an optional context-only scope for unchanged records such as local method or setting names. Both original line coordinates remain visible and the exact result can open its surrounding records in the same hunk. Changed-line search stays the default. No current source, Git, clipboard, replay or Apply.
- Validation against the patch on source matching e10e374: 57/57 focused exact managed cases (55 prior regressions plus new context coverage), seven plan contracts. Changed handler syntax and inert control-shape compilation passed. Native WinUI and actual interactive editor: NOT RUN.

## 2026-12-17 — Keep Runtime Manager controls reachable at narrow widths

- BIC-06: Physical Context, Execution Profile and plugin actions use the existing ordered wrap layout without fixed-wide input minimums. The same permission confirmation is keyboard-focusable and scrollable with default Cancel. Action order, actual install consent, trust semantics and system display preferences are unchanged.
- Validation against the patch on source matching e10e374: 10/10 selected managed layout/wiring and synthetic width checks versus 4/10 with prior view; seven plan contracts. Native WinUI, screen reader, real 100/125/150 percent DPI, picker and plugin installation: NOT RUN.

## 2026-12-17 — Preserve exact guided download recovery without replay

- BIC-16: If a previously reviewed transfer's IDs disappear, setup retains its original publisher manifest and owner rather than choosing a new file. Explicit Retry can only recheck those receipts. Persisted unconfirmed admission cannot resend through resume, Reset or Skip, and points the owner to Model Hub Downloads. A crash while showing the initial confirmation may conservatively require manual review. Legacy non-pinned behavior is unchanged.
- Validation against the patch on source matching e10e374: 179/179 focused managed cases including stored-state roundtrip and seven plan contracts. Prior source with an additive test adapter passed 175/179. Exact live Core peer, transfer, downloads and native WinUI: NOT RUN.

## 2026-12-17 — Retire launcher controller results across observation changes

- The launcher accepts controller inventory, attach and frame inputs only for the same current observation visit. A foreground reset can invalidate a result even if the polling timer is unchanged; stale readings cannot start a new input hold. XInput priority, display/preferences and automatic play-on-TV behavior are unchanged.
- Validation against the patch on source matching 291201b: 41/41 exact source-linked navigator, mapping, edge and wiring cases using an inert dispatcher and injected controllers versus 35/41 with the original navigator. Seven plan contracts passed. Native WinUI, Playnite, real pads and physical TV: NOT RUN.

## 2026-12-17 — Distinguish reported browser response sources from wire evidence

- UAI-06: The read-only response formatter uses the [typed Chromium response fields](https://chromedevtools.github.io/devtools-protocol/tot/Network/#type-Response) to label reported disk cache, prefetch and service-worker responses. Unknown or contradictory flags do not imply a wire verdict. Neither an isolated row nor an empty capture establishes actual network traffic or OS egress confinement. No DevTools commands, browser transport or policy changes.
- Validation against the patch on source matching 36737e9: 46/46 focused managed cases including seven plan contracts. Prior formatter passed 27/46 with the revised truthful labels and source assertions. Actual browser, wire capture and Windows containment: NOT RUN.

## 2026-12-17 — Keep unsent superseded workflow edits as a separate draft

- PRX-AUTO: The workspace can explicitly detach a kept edit only after the same attested Core confirms its exact original basis and one exact successor through both observations. Named steps, goals and ordered inputs remain in the local draft; saved lineage and action authority do not carry over. A changed successor, history, visit or kept slot cannot replace the original. No save, rebase or execution is performed.
- Validation against the patch on source matching 55be1cb: 117/117 focused managed draft/editor cases following the separate stale assertion update, including actual temporary SQLite and exact same-ID successor change refusal. Seven plan contracts and changed WinUI syntax passed. Native WinUI, actual Core transport/save/run: NOT RUN.

## 2026-12-17 — Keep the restore test aligned with the stronger existing save guard

- The restore fixture now asserts both the existing restore lineage check and kept-draft resume check before the outbound save call. It still checks the exact predecessor and receipt verification. The older source assertion threw on unchanged production code because it expected the single-check form; no production view or workflow behavior is changed here.
- Validation against the test correction on production source matching 55be1cb: 1/1 exact targeted test passed; the old assertion failed on the same source. Seven plan contracts passed. Native WinUI, actual save and live workflow: NOT RUN.

## 2026-12-17 — Retain recovery cancellation across resumed video clips

- BIC-13: Startup recovery of an already finished clip passes the combined job and recovery token through extraction, preparation and remaining clips under the existing execution gate. It rechecks admission before completing. A recovery-only stop remains distinct from explicit job cancellation and does not publish late work. The separate already-running reattach route is unchanged.
- Validation against the patch on 55be1cb: 8/8 committed exact managed helper and service wiring cases; a separate extraction of the prior admission body reproduced 3/5 failures versus 5/5 with the linked token. Seven plan contracts and changed source syntax passed. Full service, loopback ComfyUI fixture, native host and actual rendering: NOT RUN.

## 2026-12-17 — Keep the publisher's Trending order in Simple review

- BIC-16: The existing [official Trending sort](https://huggingface.co/docs/huggingface_hub/en/package_reference/hf_api) now retains bounded original repository positions including gaps. Simple reviews eligible ranked rows first instead of treating lifetime downloads as the Trending order. An exact manual refresh of a row never invents or refreshes Trending position, and legacy rows remain reviewable at the end. Rank is discovery evidence, not capability, speed, proof or AUTO authority.
- Validation against the patch on 55be1cb: 177/177 focused exact managed cases including seven plan contracts, real service, cache and chooser through an in-memory provider transport. Prior behavior passed 172/177 using an additive DTO test adapter. Live publisher network, native WinUI, downloads and model inference: NOT RUN.

## 2026-12-17 — Keep all prior exact evidence in Simple's repeat evaluation

- BIC-16: Before accepting another explicitly confirmed repeat job, Simple rechecks all already-earned completions within one 12-second read budget, not only the latest. A contradictory terminal receipt for the exact same job retires the cohort with NoWinner; uncertain, foreign or unavailable status cannot start a job and may be re-reviewed. No substitute, AUTO authority or manual routing change.
- Validation against the patch on 39de7bf: 144/144 focused managed cases including seven plan contracts versus 138/144 swapping in the exact original cohort implementation. Changed WinUI source syntax passed. Live Core, model evaluation and Windows UI: NOT RUN.

## 2026-12-17 — Require a recorded success behind positive final readback evidence

- UAI-07: The worker signer, accepted-envelope verifier and redacted receipt presentation reject any positive verified final readback or distinct controls/windows with no successful check, even when the outcome is cancelled, incomplete or unverified. Honest failures and successful retries are unchanged. No execution, action authority, key policy or independent effect claim changed.
- Validation against the patch on 39de7bf: 179/179 focused managed receipt, ephemeral ECDsa, policy and presentation cases, compared with 171/179 on the exact prior implementation. Seven plan contracts passed. Windows CNG, native receipt UI and independent Windows effects: NOT RUN.

## 2026-12-17 — Release Core's one-shot backup staging handles on failure

- BIC-15: Fourteen existing Core backup stores use one unpooled destination helper, so the destination handle cannot return to a pool when SQLite fails during the copy. Source settings and locks, unrelated pools, restore and Incognito filtering remain unchanged. The static guard now names the replacement helper.
- Validation against the patch on 858cb35: 20/20 focused native SQLite and managed wiring cases, including a real staging-copy failure; the exact prior copy behavior passed 19/20 and held its one-shot destination handle on the failing path. Seven plan contracts and the SQLite pool-isolation script passed. Native Windows sharing/deletion, complete live backup/restore and packet capture: NOT RUN.

## 2026-12-17 — Keep Document Chat local when its final prompt has no passages

- BIC-08: The ordinary or low-latency document turn requires a current indexed passage in the actual budgeted prompt before model dispatch. A previously authorized planning answer cannot justify sending an empty second retrieval. Metadata-only or empty text and history cannot qualify. Explicit saved web documents already indexed under the selected local folders keep their existing untrusted-data classification; no live web or tool discovery is added.
- Validation against the patch on 31e399e: 100/100 focused managed checks, including real local SQLite/synthetic documents, first-plan/second-context transition, local non-model JSON/SSE replies and latency policy. Seven plan contracts passed. Full proxy/native Windows, Office and actual inference: NOT RUN.

## 2026-12-17 — Admit only the exact uploaded update assets

- BIC-07: Both the MSI and signed envelope must declare the numeric ID in the previously validated GitHub asset URL and report the exact uploaded state. An inconsistent ID or leftover starter asset cannot become an install offer; release information remains visible for otherwise valid metadata. The [GitHub assets contract](https://docs.github.com/en/rest/releases/assets) supplements, not replaces, existing signature and install authorization checks.
- Validation against the patch on source matching ef81394: 187/187 exact managed cases including seven plan contracts. Prior selection with a metadata-deserialization adapter passed 168/187. Live GitHub asset, certificate, installer, UAC, actual Windows and publication: NOT RUN.

## 2026-12-17 — Keep the reviewed image-to-video motion prompt active in the submitted graph

- BIC-13: New and resumed Wan/LTX image-to-video clips now refuse zero, invalid or wired prompt guidance before dispatching the graph. The exact starting image, positive-prompt edge and clock alone are insufficient when a zero literal suppresses the conditional branch of the [standard sampler](https://github.com/Comfy-Org/ComfyUI/blob/master/comfy/samplers.py). Shipped positive literal tunings remain unchanged. No claim about rendered motion, identity, scene quality or resident Diffusers.
- Validation against the patch on 31e399e: 65/65 exact managed graph, clock and continuation cases versus 63/65 on the exact parent implementation. Shipped embedded templates were tested through constructed initial and resumed submissions. Seven plan contracts passed. Native rendering, Windows and actual character consistency: NOT RUN.

## 2026-12-17 — View surrounding records for an exact match in a saved diff

- BIC-09: A selected search result can show two nearby records on either side within the admitted saved hunk, with its original nullable old/new coordinates and visible whitespace, oversize and no-final-newline markers. Lookalike matches in another file or snapshot cannot borrow the context. Navigation or search changes clear it. No current source, Git process, rerun or Apply.
- Validation against the patch on f04cc91: 39/39 focused exact-source cases including seven plan contracts. Seven additional event simulations compiled the changed method with inert shaped UI controls; all four changed files parsed. Native WinUI and live editor interaction: NOT RUN.

## 2026-12-17 — Keep the workbook regression fixture exact to its populated cell

- The synthetic Summary sheet in this test explicitly contains only C3; A3 and B3 do not exist. Current indexed metadata names Summary!C3:C3 on both sides of the Document Chat protection change. This test now asserts the exact populated cell instead of a historical wider row span. Extraction, storage and user-visible code are unchanged.
- Validation against the test correction on 31e399e: the expanded source-linked real SQLite and generated XLSX set passed 49/49 (previously 48/49 in current code with only the stale coordinate expectation). Seven plan contracts passed. Actual Office and native Windows: NOT RUN.

## 2026-12-17 — Retire Document Chat retrieval when its source or turn changes

- BIC-08: Both named and ordinary Document Chat, including an optional exact indexed overview, now retain the enabled-source snapshot through retrieval. A disable/re-enable cycle or same-ID root rebind invalidates the recovered passages. Explicit folder intersection remains unchanged and both existing turn entry points propagate cancellation without silently treating it as no match. A separate second-pass prompt issue is still open; slash skills were not changed.
- Validation against the patch on `f04cc91`: 11/11 new real SQLite and offline deterministic retrieval race/cancellation cases passed; an expanded check with the unchanged existing workbook expectation had 48 passes and one failure (the checkout's exact C3 citation disagrees with that fixture's older A3:C3 expectation). Seven plan contracts passed. Windows, actual Office, live inference and real document use: NOT RUN.

## 2026-12-17 — Keep declared embedding and ranking models out of General Chat evaluation

- BIC-16: The [Hugging Face model-card pipeline declaration](https://huggingface.co/docs/hub/model-cards) is negative evidence when it explicitly says feature extraction, sentence similarity or text ranking. General Chat Trending, measured review, evaluation launch and promotion proof refuse those candidates, with the current exact declaration checked again before launch. The relevant official field cannot be aliased or duplicated. Missing declarations preserve legacy behavior, and passing this check does not prove capability. Other catalogue browsing and AUTO authority are unchanged.
- Validation against the patch on `90ad5d1`: 135/135 extended current evaluation, provenance, provider fixture and plan cases, including real on-disk refusal before runtime callback. An overlapping 83/83 focused run with additional null/refusal-wiring cases passed; prior parser/selection behavior passed 74/83. Provider network, actual model, full production build and Windows acceptance: NOT RUN.

## 2026-12-17 — Verify cross-file import rebinding in the 50,000-file benchmark

- BIC-10: The versioned v2 benchmark plants same-length Python and TypeScript import changes in existing edit slots, plus JavaScript in the cohorts that include it. Exact outgoing targets, disappearance of the prior edge and both retained declarations are checked outside the timed sections. File counts and the 500-edit, 50-add/50-remove and no-op shapes are unchanged. The TRX verifier requires the matching cohort and import count, not a relabeled legacy receipt.
- Validation against the patch on `90ad5d1`: 24/24 scoped C# cases, including real small SQLite repointing and stale-edge refusal; 63/63 synthetic TRX proof checks and seven plan contracts. Full 50,000 files, real AST worker execution, native LSP and Windows: NOT RUN. No performance claim.

## 2026-12-17 — Rename a text-only story in the existing Chat

- The generalist Chat accepts `Rename the text-only storyboard: …` or `Rinomina lo storyboard testuale: …` for the exact saved active text-only storyboard. The title change leaves scene identity, detail, order and undo intact; it cannot enter the pinned media projection. A stale, closed, missing or malformed request does not edit anything or start a model. No permanent Chat control is introduced.
- Validation against the patch on source matching `0e8c828`: 96/96 exact managed command, history, projection, wiring and plan cases versus 91/96 substituting the prior planner/policy. Native WinUI, production history store interaction, and actual local rendering: NOT RUN.

## 2026-12-17 — Keep the exact reviewed start image in Create

- BIC-13: Create retains a bounded digest of the local PNG/JPEG/WebP chosen as a first image from the picker or an existing result. A file replaced at the same path with the same header and size, or an unfinished or retired preview, cannot start prompt enhancement or a video job. A matching input uses the exact verified bytes; the separate Gallery proof and renderer are unchanged.
- Validation against the patch on source matching `a882d39`: 52/52 source-linked bounded file/header, review and dispatch cases, including real replacement files, versus 48/52 using the earlier path/header behavior. Seven plan contracts passed. Native WinUI, physical file picker and rendering: NOT RUN.

## 2026-12-17 — Preserve real outcomes when a post-operation audit write fails

- Corporate HTTP audit finalization and already-persisted role transition notification keep the original status, error or cancellation when their audit sink is unavailable. The existing per-Core Settings warning counts the failed write without logging exception details. No replay, authorization change or weakening of required audit receipts. The warning is not a durable audit record; named users remain separate.
- Validation against the patch on `0e8c828`: 115/115 exact-source HTTP, temporary persisted role store, audit and plan cases versus 110/115 using the parent's behavior. Native Windows and real Corporate audit sinks: NOT RUN.

## 2026-12-17 — Keep all Chat tools reachable in a narrow composer

- BIC-06: The existing Chat tools stay in their same order and responsive rows inside a horizontal viewport bounded by the actual composer grid, not the outer window. The scrollbar is automatic and focus requests visibility for the exact focused tool. The text field, Send and Stop remain outside this viewport. No controls, permissions or system scaling preferences changed.
- Validation against the patch on `895bf81`: 79/79 exact-source responsiveness, XAML and wiring cases versus 77/79 on the parent. Seven plan contracts passed. Exact changed partial compiled against inert control types; native WinUI, touch, keyboard/scrollbar behavior and DPI 100/125/150%: NOT RUN.

## 2026-12-17 — Agree on exact dedicated AMD and Intel VRAM in Desktop

- BIC-04: Runtime Advisor and Diagnostics validate the same dedicated Windows usage figure against a complete DXGI snapshot and the exact selected discrete AMD/Intel Vulkan adapter and capacity. Nested, incomplete or contradictory status does not show a number; measured zero is retained. The physical adapter table labels known UMA reservations as system RAM rather than dedicated VRAM. Existing NVIDIA fallback and native telemetry collection are unchanged.
- Validation against the patch on `895bf81`: 140/140 focused source-linked Advisor and Diagnostics mapper cases versus 122/140 on the exact parent. Seven plan contracts passed. Native WinUI, DXGI/PDH, AMD or Intel driver and eGPU measurement: NOT RUN.

## 2026-12-17 — Keep redirected inference out of independent benchmark evidence

- BIC-03: Comparison requests stay at their configured target. Any redirect is inconclusive before its body or destination enters the receipt, so two configured entries cannot silently follow redirects and count one target as two. Exact model, workload, usage and parity on direct requests remain required; disabling redirects does not itself prove independent physical runtimes.
- Validation against the patch on `895bf81`: 7/7 in-memory transport checks versus 1/7 on the exact parent and 254/254 existing cell and receipt regressions. Seven plan contracts passed. No provider, network or model was contacted. Native provider campaign and matched physical hardware inference: NOT RUN.

## 2026-12-17 — Keep an ambiguous display relocation from rearming Playnite

- A newly active endpoint with an unreadable hardware identity can temporarily be the previously seen selected TV. The watcher retains the ambiguity until the endpoint resolves or disappears, instead of counting those observations as a disconnect. An unchanged unknown companion does not prevent two genuine absences from rearming the next connection. Automatic startup and connection preferences, Playnite dispatch and controller behavior stay unchanged.
- Validation against the patch on source matching `360ca01`: 122/122 exact-source observer, gate, launcher and wiring cases versus 118/122 on the parent. Seven plan contracts passed. HDMI hot-plug, native Windows, Playnite and real controllers: NOT RUN.

## 2026-12-17 — Accept the native dimension in Ollama-compatible embeddings

- BIC-05: `/api/embed` now accepts an explicit request for the local encoder's native 384 dimensions. Zero follows [Ollama's default behavior](https://github.com/ollama/ollama/blob/main/server/routes.go); the [documented dimensions field](https://docs.ollama.com/api/embed) does not imply support for arbitrary sizes. The route verifies response width without truncation, padding or changes to coordinates, ordering or token evidence. The legacy route is unchanged apart from field guidance.
- Validation against the patch on source matching `360ca01`: 63/63 focused cases with exact route/delegate logic, actual ASP.NET request handling and a deliberately absent native encoder; parent adapter 52/63. Seven plan contracts passed. Whole build, live Ollama SDKs, actual inference and Windows acceptance: NOT RUN.

## 2026-12-17 — Expire the measured shortlist before saving its manual Chat choice

- BIC-16: The Advanced Model Hub retains the timestamp of the admitted exact comparison. Opening and confirming its existing manual Chat choice require a non-future verified UTC time no more than two minutes old and the same reviewed cohort and peer. Expiry before sending asks for a fresh review; a choice sent while valid can still receive its exact receipt. The ordinary manual file review remains available and comparison proof does not predict later inference speed. No model is downloaded, started or promoted.
- Validation against the patch on `360ca01`: 30/30 exact-source selected managed cases including seven plan contracts; three changed source files passed Roslyn syntax checks. Actual Windows dialog, Core delivery, native inference and automatic routing by measured throughput: NOT RUN.

## 2026-12-17 — Find direct C# top-level local declarations in Saved Symbols

- BIC-10: Direct top-level local functions in a regular C# compilation unit now have exact physical identifier lines in Saved Symbols, including escaped or line-mapped declarations. File scope remains distinct from type/member scopes; nested and ambiguous names do not certify a location. The C#-only epoch refresh preserves file/symbol IDs and manual links without inventing a generated Program type or calling code.
- Validation against the patch on `80ad2c8`: 15/15 exact-source graph/Roslyn/SQLite cases versus 12/15 with parent behavior; separately 33/33 syntax cases versus 31/33 (two overlap), and seven plan contracts. Native Saved Symbols, LSP and real 50,000-file workload: NOT RUN.

## 2026-12-17 — Reject ambiguous first images in the local video adapter

- BIC-13: The local Videos compatibility request admits one canonical `input_reference` or none. Duplicate, aliased, mixed file/text and invalid empty references are refused instead of choosing one, silently dropping it, or throwing on duplicate JSON. A single valid reference reaches the existing aspect/image and media-job checks unchanged, with the original bytes. No change to routes, auth, job ownership, model choice, or rendering.
- Validation against the patch on source matching `67f8713`: 34/34 exact-source parser and start-image validation cases, with real ASP.NET JSON and multipart fixtures; parent parser 25/34. Seven plan contract cases passed. Live HTTP middleware, actual rendering, and Windows acceptance: NOT RUN.

## 2026-12-17 — Keep exact WinML usage off ambiguous completions

- BIC-11: WinML Chat only uses the terminal's optional exact counts when its error and content fields are absent or canonical JSON null. An ambiguous field name, non-null error or unrelayed content cannot certify usage. The completion, Chat output, budget checks and strict benchmark path are unchanged.
- Validation against the patch on `80ad2c8`: 69/69 source-linked managed cases, including 62 actual protocol cases and seven plan contracts. The exact parent passed 64/69; all five new false-exact cases reproduced. Native Windows ML and actual model/accounting performance: NOT RUN.

## 2026-12-17 — Recheck the reviewed media offer against current hardware

- Guided image, edit and video setup rechecks the exact approved publisher file and current estimated fit before transfer and again before committing the active selection. A request that admitted the known portable CUDA setup keeps that scope after dependencies finish; an AMD adapter cannot supply the CUDA estimate after the NVIDIA device is no longer detected. The previous checkpoint is kept if the estimate cannot admit the exact offer. There is no reranking, substitute, or change to manual setup. This is a point-in-time hardware estimate, not a native allocation guarantee.
- Validation against the patch on `0eaca1e`: 105/105 selected source-linked planner/discovery/wiring cases, with 21/25 passing in a dedicated identity-only comparison that lacked the new fit behavior. The exact changed service parsed without errors; seven plan contracts passed. Whole build, physical eGPU disconnect, native ComfyUI transfer/activation, and Windows acceptance: NOT RUN.

## 2026-12-17 — Combine multiple named outputs in one workflow draft

- PRX-AUTO: The existing editor can link two or more prior outputs, in the chosen order, to one new blank final draft step. Step labels and ordered picks remain visible; the last pick can be removed and reselected. A rename refreshes labels without changing the selected identity. The existing limit is 64 total steps, so at most 63 outputs can feed the new step. No existing step is changed; adding and undoing the draft step neither saves nor runs it.
- Validation against the patch on `0eaca1e`: 103/103 exact-source editor and workflow policy cases, plus seven plan contracts. Inert UI simulation checked the compiled exact modified block, not WinUI. Native editor, keyboard and accessibility, actual save against Core and live runs: NOT RUN.

## 2026-12-17 — Bind the Performance receipt to the model that actually loaded

- BIC-16: Ordinary Performance cannot attach a ranking result or speed evidence to a failed or mismatched runtime load. A configured model found only by a post-load lookup is not a ranked winner. The receipt explains when saved history is not used as current speed and distinguishes a fallback without observed file size. Ranking, exact overrides and recommendation/AUTO authority are unchanged.
- Validation against the patch on `0dfed61`: 85/85 exact source-focused managed cases including the existing ranker and seven plan contracts. Both changed full source files parsed without errors. Actual model launch, performance measurement and Windows acceptance: NOT RUN.

## 2026-12-17 — Reject collapsed STL shells before saving

- Chat STL generation and height revisions now apply the existing preview check to the exact transformed mesh before serialization. Every closed surface must have a vertex outside its face plane; XYZ thickness or a second valid solid cannot mask a coplanar shell. Original winding, vertex and fit rules stay in force. This does not certify geometric clearance, strength, nonlocal intersections, or printability.
- Validation against the patch on `f1101c7`: 21/21 actual managed STL builder and topology cases (19/21 with the parent), including synthetic cable clip and phone stand binary output; 28/28 selected preview cases and seven plan contracts. Native UI, actual Chat/model integration, slicer and printer: NOT RUN.
- Cost: an additional near-linear face/vertex traversal and exact per-shell arithmetic. In a shell-heavy optimized Linux microbenchmark (2,500 disjoint tetrahedra, 10,000 faces, 15 repetitions after 10 warmups) the parent and change took median 5.86 ms and 16.33 ms. The 3,874-triangle cable clip produced byte-identical STL across 15 paired whole-builder runs: median 101.66 ms and 103.16 ms, with a paired median change rounding to zero and noise much larger than the difference. These two fixtures do not establish native performance or rule out a regression.

## 2026-12-17 — Confirm the same idle 4B assistant before retiring it

- The passive release re-observes an initially quiet, attested 4B listener within the same five-second budget. A fresh busy slot defers that exact assistant, while missing, ambiguous or retired evidence causes no stop. The existing final retained-process check, foreground swap and ComfyUI handling stay unchanged. Two observations cannot prevent a non-Core request racing the final process stop.
- Validation against the patch on `f1101c7`: 67/67 exact-source focused cases, including deterministic busy/idle, sleep-to-busy, ambiguity, lost ownership, reader-arrival, budget and single-stop checks (60/67 using prior single-observation behavior). Seven plan contract cases passed. Physical Windows, real process exit and same-adapter VRAM recovery: NOT RUN.

## 2026-12-17 — Compare saved decode rates within the same reported settings

- BIC-16: The [upstream JSON fields](https://github.com/ggml-org/llama.cpp/blob/master/tools/llama-bench/README.md#json) for threads, batch and microbatch, offload layer count, main GPU, flash attention and KV offload distinguish same-build benchmarks. An unknown setting does not match an observed one, and legacy samples remain readable. The key stays internal, using the existing nullable history field; reported settings do not attest the physical adapter, driver or live Chat speed. Performance routing and AUTO authority are unchanged.
- Validation against the patch on `f1101c7`: 83/83 focused exact-source checks including populated SQLite history and seven plan contracts. Substituting the parent parser passed 75/83. Native llama-bench, hardware and driver validation, live inference, and Windows acceptance: NOT RUN.

## 2026-12-17 — Search only the selected file in a saved diff

- BIC-09: Search can now combine the exact file selected in the saved diff picker with the additions/removals filter before counting and applying the result cap. Switching the file clears previous results. All-files remains the default; old/new coordinates stay intact and no working-tree file or Git process is opened.
- Validation: 37/37 source-linked checks, including seven plan contracts. The isolated agent also checked semantic compilation of the exact review method before and after the patch using the actual planner and inert WinUI-shaped types, not a native WinUI build. Native editor and Windows interaction: NOT RUN.

## 2026-12-17 — Retire only the exact completed story render selection

- Normal Chat automatically clears a completed storyboard's private resume checkpoint only if the exact ticket still matches in one write transaction. A replacement, changed digest, changed order or mode, malformed content, or retired visit cannot authorize clearing it. If the checkpoint cannot be retired, the app distinguishes already verified clips from unfinished cleanup and does not assemble anything. Deliberate explicit discard remains separate.
- Validation: 21/21 source-linked cases (14 exact SQLite archive and wiring cases, seven plan contracts), compared with 9/14 archive/wiring cases using prior attempt-only behavior. Native WinUI, actual media and restart recovery: NOT RUN.

## 2026-12-17 — Keep different reported benchmark builds out of one speed comparison

- BIC-16: The existing decode frame keeps a bounded build commit/number when present in the [upstream JSON format](https://github.com/ggml-org/llama.cpp/blob/master/tools/llama-bench/README.md). Local history stores it additively, without backfilling legacy rows or changing the public payload. History and explicit Fast-role comparison avoid mixing different reported builds or known and unknown builds. A report is not an executable hash, driver identity, or a current inference result. No automatic routing or authority change.
- Validation: 74/74 source-linked core cases, including exact JSON, populated legacy SQLite migration, history projections and seven plan contracts; 38/38 separate Fast-role cases with disposable model files. Actual llama-bench, runtime/driver measurement and Windows acceptance: NOT RUN.

## 2026-12-17 — Find additions and removals separately in a saved diff

- BIC-09: The current read-only saved diff can search both sides or only additions or removals. The side is applied before counting and the result cap, not to an already clipped list. Switching it clears only the local match state; results retain the saved old/new line coordinates. No source file, Git process, rerun or Apply is involved.
- Validation: 36/36 source-linked checks (including seven plan contract cases). A previous whitespace wiring check still expected an obsolete inline initializer; it now verifies the same nonselectable display, immutable raw text, and owner guard directly on the existing renderer and toggle. Existing whitespace behavior was not changed. Live WinUI and native editor: NOT RUN.

## 2026-12-17 — Freeze one GGUF loader observation per media catalogue response

- Catalogue ranking and availability now share one lazy loader observation across all capabilities in that response. One response cannot recommend a model using one result and declare the loader missing using another, and a safetensors-only response does not trigger the probe. Standalone selection is also coherent; execution still checks its own current gate.
- Validation: 11/11 source-linked card and selection fixtures, 9/11 with prior behavior and an injectable test adapter; both changing-gate cases showed repeated probes on the parent. Seven active plan contract cases passed. Live ComfyUI, WinUI and GPU use: NOT RUN.

## 2026-12-17 — Bind the exact manual route's speed history to its current file

- BIC-16: An exact manual route still loads the owner's choice, but no longer shows a path-only pooled legacy rate. It looks up only the chosen file, requires the current metadata observation again after reading its comparable decode history, and suppresses unavailable, malformed, or unbound evidence. The reported rate remains historical; it does not affect routing, fit, or authority.
- Validation: 49/49 source-linked checks, including actual disposable SQLite/model fixtures, corrupt-store and replacement cases, existing inventory and seven plan contracts. Native Windows inference and an actual benchmark: NOT RUN.

## 2026-12-17 — Explain equal saved Fast-role rates without claiming a unique winner

- BIC-16: The explicit Fast-role assignment keeps the smallest fitting Standard file among candidates tied at the maximum comparable saved rate, and reports the tie rather than a unique winner. A later higher rate displaces a lower tie. Existing eligibility, hardware/custody gates and the size-only fallback remain unchanged. This is not a new inference benchmark or a change to AUTO authority or Performance routing.
- Validation: 35/35 source-linked Fast-role checks with disposable model files (32/35 with exact prior ranking behavior and a result-shape adapter), plus 7/7 plan contracts. Native benchmarks and role assignment in the Windows app: NOT RUN.

## 2026-12-17 — Recheck the file before showing installed-model speed history

- BIC-16: Desktop and paired model lists and explicit candidate inspection require the saved rate to still describe the current ordinary file observation. Inconsistent metadata, missing/comparison-ineligible evidence, invalid dates or ambiguous summaries suppress the rate, not the model or the owner's ability to select it. This is file metadata, not content identity. The explicitly labeled manual path-only history and actual routing and authority remain unchanged.
- Validation: 41/41 source-linked cases (including 13 fresh disposable-file scenarios, duplicate row rejection, all three publication boundaries and seven plan contracts). Actual benchmark, Windows inventory and phone pairing: NOT RUN.

## 2026-12-17 — Keep GGUF media card wording consistent with the loader gate

- Model Hub card reasons now use the same loader gate used for availability and support. A verified loader no longer produces the missing-loader warning. Discovery and manual-selection caveats remain, and a resolver-only family still reports its workflow restriction. No ranking, download, install or permission changes.
- Validation: 8/8 source-linked cases (five repository assertions and three exact card view projections with a fixture gate), vs 2/8 with the exact prior reason logic and an unused signature adapter; 7/7 active plan contract cases. Live WinUI and ComfyUI: NOT RUN.

## 2026-12-17 — Verify the complete MP4 before publishing a Chat story

- Silent and narrated exports now require complete top-level MP4 framing on the same exclusive Desktop staging handle, after length and SHA-256 validation and before publishing the local attachment. Client and existing server assembly share one bounded scanner. A matching digest does not make missing movie/media boxes, malformed lengths or trailing fragments admissible. This does not claim codec, track or frame decoding.
- Validation: 46/46 source-linked checks, including seven plan contract cases, existing concat publication regressions and verified bytes on a disposable exclusive file handle. The exact prior client accepted all six malformed digest-matching fixtures (40/46). Live encoder, WinUI and playback: NOT RUN.

## 2026-12-17 — Keep unsettled receipts when onboarding stops a multipart download

- BIC-16: Cancellation records pending receipts before dispatch. When the original admission Core can be independently reattested, each exact stop has a bounded independent attempt. Only an unambiguous terminal status from that Core clears its receipt; acknowledgment, missing, duplicate or untrusted status is not enough. The explicit check is read-only. Pending receipts block automatic re-admission, not the manual path. The checkpoint stores only nonsecret process coordinates, never connection credentials.
- Validation: 175/175 source-linked checks (163 existing checks on the exact parent; 12 new policy, presenter and wiring cases; totals include 7 active plan contract cases), plus four changed production source syntax checks. Full server suite, native WinUI, live Core transport and model transfers: NOT RUN. No AUTO authority change.

## 2026-12-17 — Retry AI restoration after a verified Playnite exit

- The Playnite watcher can retry AI restoration only for its exact released session, after both providers confirmed their stops. A retry neither restarts the exit sequence nor replays provider stops. Explicit Return to AI invalidates the watcher claim. A Playnite notification cannot close a manual session.
- Validation: 6/6 source-linked restoration cases with fake runtime/provider boundaries (4/6 on the exact prior sources), plus 7/7 active execution-plan contract cases. Full server suite, native Playnite, actual provider stops and AI restore: NOT RUN.

## 2026-12-17 — Distinguish identical citations in Document Search

- BIC-08: Visible duplicate citations receive stable per-list source numbers for known, distinct indexed identities. Missing identity receives a result number, not an inferred source claim. Labels survive local filtering and carry through excerpt comparison; the literal citation copied by the existing action is unchanged. No source path, new search or file read is introduced.
- Validation: 21/21 source-linked cases using the repository test assertions (4 new label/wiring cases, 10 excerpt comparison regressions, 7 active plan contract cases). Native WinUI, clipboard and live RAG retrieval: NOT RUN.

## 2026-12-17 — Preview surrounding context at an exact video cut

- The existing local viewer can preview up to a second on either side of the selected start or end cut, limited by the actual reviewed video bounds. Show the requested bounded interval and preserve the original trim marks, audio and existing export behavior. Recheck exact current source/player/window/marks and duration before pause, seek and play; retirement or same-duration replacement cannot authorize further playback and no automatic replay is introduced.
- Validation: 171/171 linked managed policy/wiring checks (151 existing plus 20 new, with the new route invariant absent on the exact parent), three source syntax passes and active execution-plan contract 7/7. Live WIC/MediaPlayer/WinUI and review timing: NOT RUN.

## 2026-12-17 — Jump from a reviewed match to its exact saved lines

- BIC-10: An already-attested repository-wide saved match with an exact indexed line can open the indexed line window directly. The same Core and immutable match must remain current, and the window must still contain the same declaration. Back restores the original result list without another query. Ordinary legacy browse stays available without the new jump. No worktree file is opened, and neither indexing nor a replacement Core starts.
- Validation: 86/86 source-linked policy/UI wiring and actual disposable SQLite cases, including exact late declaration beyond the first outline and a moved declaration refused. Parent 84 existing checks passed and new UI oracle failed as expected; three production syntax checks and active execution-plan contract 7/7. Live WinUI, Core transport, LSP and Windows benchmark: NOT RUN.

## 2026-12-17 — Pause onboarding role assignment after a verified transfer

- BIC-16: An accepted transfer still completes under its existing admission and receipts. Before the subsequent role mutation, reread the current preference. Manual, unreadable, invalid, interrupted or failed reads keep the verified model files and record a resumable role checkpoint, not Ready or a failed download. After such a pause, only a positively read Auto setting plus explicit Retry resumes the role step; there is no repeat admission, implicit verification or model start.
- Validation: 156/156 source-linked onboarding/presenter checks vs 148/156 exact prior behavior (baseline-only caption constant shim); active execution-plan contract 7/7. Live file transfer, Core, model and WinUI: NOT RUN.

## 2026-12-17 — Preview a local grayscale rectangle in Chat

- Exact rectangular image selection now offers a local grayscale effect without cropping. Require bounded dimensions, unchanged alpha and all outside pixels, and recheck decoded PNG against the exact selected effect before preview. An explicit current-scope Save Copy is the only persistence action; the original is untouched. Oval/lasso and opaque cover remain separate, and this is not redaction or inference.
- Validation: 122/122 focused linked policy and wiring cases (110 existing plus 12 new; the route invariant was absent on the exact parent); six source syntax passes and active execution-plan contract 7/7. Live WIC readback, WinUI and native save: NOT RUN.

## 2026-12-17 — Navigate exact C# static constructors from Saved Symbols

- BIC-10: Add a conservative Roslyn file-local alias for an eligible class, struct or record static constructor at its physical source identifier. Same-file malformed, duplicate and case/partial competitors cannot create an ambiguous alias. The C# declaration epoch refreshes unchanged rows without altering existing symbol identities, manual relations, unrelated languages or ordinary ranking.
- Validation: 19/19 exact linked Roslyn and temporary SQLite cases vs 12/19 exact previous behavior; active execution-plan contract 7/7. This does not execute indexed code or establish project binding. Native LSP, WinUI and Windows 50,000-file benchmark: NOT RUN.

## 2026-12-17 — Guard a fresh onboarding admission after licence review

- BIC-16: The existing fresh setup callback rechecks current Chat preferences after fit and licence review but before contacting the download endpoint. A newly manual, unreadable or inaccessible setting prevents the request and its role path. The current callback clears uncertainty only when it positively stopped before dispatch. Already accepted transfers preserve existing recovery; no automatic retry.
- Validation: 149/149 linked onboarding tests vs 145/149 exact previous behavior, including four post-review refusal situations and existing accepted-transfer recovery. Active execution-plan contract 7/7. Live Core, runtime/download and native WinUI: NOT RUN.

## 2026-12-17 — Fit exact independent GLB dimensions in the viewer

- The existing GLB edit/review surface can accept exact X; Y; Z in millimetres. Compute separate world-axis scales from indexed visible geometry at zero model rotation and verify all extents on the serialized copy within the existing whole/fractional tolerance. Report actual decoded values alongside requested dimensions. Invalid, flat or conflicting edits do not grant reviewed save. Original bytes and mesh payload are preserved and prior proportional/percentage operations stay separate.
- Validation: 108/108 exact linked reader/writer and viewer wiring cases (92 existing and 16 new, exact old new wiring invariant absent), including benign synthetic geometry and offset/ground/unused vertices. Three production sources parse; active execution-plan contract 7/7. Live WinUI, filesystem save, slicer and printing: NOT RUN.

## 2026-12-17 — Find exact changed lines in the saved verified diff

- BIC-09: Search literal case-sensitive text across already admitted saved insertion/deletion records, preserving exact old/new coordinates, bounded result count and explicit EOF markers. An unrenderable row offers the coordinate without clipped text. No additional Git, source, Core, Apply or clipboard action; whole/file snapshot mode stays unchanged.
- Validation: 149/149 source-linked cases (143 existing and six new parser/wiring assertions; the new wiring assertion failed on the exact parent as expected), two source syntax passes and active execution-plan contract 7/7. Live WinUI keyboard, display and saved-diff acceptance remain NOT RUN.

## 2026-12-17 — Respect a manual Chat choice in fresh onboarding

- BIC-16: Fresh guided selection checks the existing preference even when there is no unique installed Standard candidate. An unrepresented manual choice or unreadable settings cannot authorize the quantization, transfer consent or role-assignment path; exact existing manual verification and previously admitted recovery remain separate. Known ordinary automatic setup still uses its existing review.
- Validation: 144/144 source-linked onboarding tests vs 139/144 exact previous logic; five reproduced online-choice fixture bypasses now refuse replacement. Active execution-plan contract 7/7. Live Core, model installation and Windows UI: NOT RUN.

## 2026-12-17 — Guard guided media repair before touching dependencies

- The existing reviewed discovery pin must match admission, the current plan and exact installed bytes/loader, not just the filename or family badge. Pending guided dependency work only uses this held proof; a changed selection retires remaining steps without claiming an earlier step did not start. No user-managed file mutation/replacement. Final explicit Verify remains necessary; no Ready signal is granted by preflight.
- Validation: 119/119 focused exact service/planner/source-linked cases with temporary synthetic data (114/119 exact previous), including a change after the first dependency and honest refusal text. With repaired offline fixtures the independent existing recovery checks passed 13/13. Active execution-plan contract 7/7. Live setup, download, ComfyUI, WinUI and GPU rendering: NOT RUN.

## 2026-12-17 — Repair obsolete guided media recovery test fixtures

- Test-only: Align the inert pre-settlement call with the existing optional discovery pin, and use the exact existing pinned ACE-Step workflow offer for the music case. The SHA, state, recovery and readiness assertions are retained; no skips, relaxed production policy or live provider.
- Validation: 3/13 before repair (10 wrong-arity fixture errors), 12/13 with the settlement fix only (the stale music fixture was then exposed), and 13/13 with both exact source-linked repairs. 13/13 also passed with the separately proposed guided preflight change. Active execution-plan contract 7/7. Live media setup and Windows remain NOT RUN.

## 2026-12-17 — Move a saved storyboard scene relative to its anchor

- BIC-13: `Move storyboard scene 2 before scene 5` and its Italian counterpart perform a structural move in exact saved ordinary pinned or text-only storyboards. Exact unique quoted titles also work. Preserve identities, revisions, other scenes, rendered media and previous order via existing undo. Reject no-op or ambiguous/stale and retired moves, and protect the pinned scope against any concurrent resume admission. No model or media reads/renders.
- Validation: 60/60 focused linked checks including six exact temporary SQLite save/reopen/retirement fixtures; 42 existing passed and new route invariant failed on the parent. Seven production sources parse; active execution-plan contract 7/7. Live WinUI, Android sync and media playback/rendering: NOT RUN.

## 2026-12-17 — Reuse an exact managed document for import retries

- BIC-08: Compare bounded bytes under the current import visit against only the available ordinary same-name file in the managed collection. A match is reported as reused rather than copied; different or inadmissible observations do not grant reuse or overwrite another file. An all-reused batch can retry the existing index registration/acknowledgment flow, not claim completion.
- Validation: 20/20 linked checks (15 existing plus one expected wiring oracle failure on the exact parent), including stable citation ID in real disposable SQLite and same-length different bytes. A separate supplemental synthetic Linux symlink case passed. Two production syntax checks and active execution-plan contract 7/7. Live Core, WinUI and Windows file sharing/no-recall: NOT RUN.
- Separate managed check at exact public `3285cab4361f73eb821f870e8085a88aebf1ba27` (`2afe6e6e477ce1f471f4e1a262b375f0f0e80584`): current tracked Contracts, Intelligence and Core compiled with project resources under managed Linux Roslyn, zero errors and 11 CS1701 framework identity warnings. Actual four focused test classes for EXL3 events, direct bridge, strict SSE and external usage: 244 passed, zero failed. No process/model/provider launched and no native Windows, full suite, coverage or release result.

## 2026-12-17 — Keep the reviewed controller and hiding consent on one device

- Exact controller reorder keeps the active selection, but an absent or duplicated identity retires it until the operator explicitly chooses a uniquely observed device. Unsaved mapping values remain intact. Optional HidHide consent is cleared on selection change and is checked against the exact selected device before forwarding. No changes to Playnite, TV rules, persisted mappings or initial eligible selection.
- Validation: 110/110 linked controller tests (101 existing parent cases; 108/110 expanded on the previous view); active execution-plan contract 7/7. Live device, controller/HidHide driver, Playnite and Windows forwarding: NOT RUN.

## 2026-12-17 — Guard Documents folder intake across navigation

- BIC-08: The native folder selection, folder drops and existing broad-location review stay tied to one current Documents visit. Indexing requests require the exact confirmed locator and source identity. The result distinguishes registered-disabled, index-acknowledged and indexing-unconfirmed. A request already sent may have committed; no automatic removal or rollback occurs. Ordinary file intake and existing local routes are unchanged.
- Validation: 31/31 linked checks, including original temporary file/SQLite coverage and new synthetic directory coordinator cases. Parent 15/15 existing cases, plus expected failure of the new folder-route invariant; two production syntax checks and active execution-plan contract 7/7. Live WinUI picker, Core and indexing remain NOT RUN.

## 2026-12-17 — Reuse one comic visual description with explicit new direction

- BIC-13: An exact saved-chat command reuses one existing panel's visual description verbatim as the prefix plus the user-supplied new visual direction. Only the destination description changes. Captions, order, original rendered images and prior drafts/undo remain intact. Decline missing or duplicate direction/over-limit, unsaved, ambiguous and retired selections. Save against the exact durable predecessor; this is the same local checkpoint used by other literal comic revisions, eligible for the next ordinary complete-conversation sync.
- Validation: 150/150 source-linked checks, including 25 new route/field/undo cases and six real disposable SQLite cases, vs 119 existing plus one expected route invariant failure on the exact parent. Six changed C# inputs parse and active plan contract 7/7. Live WinUI, Android sync and actual images/continuity: NOT RUN.

## 2026-12-17 — Retain read-only access to the exact earlier Simple comparison

- BIC-16: An interrupted status read can keep the previously observed exact completed-job pointer only for the same attested Core, view, catalog and exact file. The view labels it historical; comparison must verify it independently and no recommendation is offered until an explicit fresh status succeeds. Changed, malformed, retired or definitive refusal retires the pointer. No automatic retry or authority change.
- Validation: 65/65 focused linked service/adjacent checks; 61/65 exact prior affordance comparator using a test-only old-flow bridge. Active execution-plan contract 7/7. Live WinUI, transport and model comparison: NOT RUN.

## 2026-12-17 — Distinguish a known restored Simple recommendation

- BIC-16: An exact failure/restored receipt and read-only same-Core status must both confirm the expected generation and exact previous recommendation/state. The view can explain that the previous model was kept or restored and permits only a new explicit review, never a replay or automatic retry. Stopped, pending, contradictory, replaced and late outcomes still remain unknown.
- Validation: 91/91 focused source-linked review tests (88/91 exact previous behaviour with three known cases incorrectly uncertain), active execution-plan contract 7/7. Live Core, model restoration/inference and WinUI: NOT RUN.

## 2026-12-17 — Separate explicit summary and action-set receipt verification

- UAI-07: Command Center polls structure without opening the signing key or promoting a report. On explicit review, check the exact visible terminal task and receipt before and after the existing attested current Core read. A legacy summary can use the existing independent summary signature checker; a supplied action set requires full verification and cannot downgrade. Labels distinguish local signature facts from system effects and goal verification.
- Validation: 99/99 focused linked presenter/command-review tests vs 93 existing parent tests, including six new injected scope/summary/no-downgrade cases. Two affected production sources parse; active execution-plan contract 7/7. Live Windows key, Core transport, signed event execution and OS effect verification: NOT RUN.

## 2026-12-17 — Read the exact current saved comic panel in ordinary Chat

- BIC-13: `Show comic panel 2` / `Mostra la vignetta 2 del fumetto` opens the caption and description as selectable read-only text. It matches the exact latest durable local comic and active conversation; no previous-draft fallback, media open, inference, transcript write, fixed control or private use. Longer sentences remain ordinary conversation.
- Validation: 88/88 focused linked/wiring checks, including four real read-only SQLite cases (exact saved reopen, absent store, later durable edit, stale unsaved edit). Parent 57 existing checks passed; the new route oracle failed as expected. Changed C# syntax and active plan contract 7/7 passed. Native text selection, WinUI and rendering: NOT RUN.
- Independent tooling check on public `728a63c`: competitive initial-scope listing reports 29 planned outcomes across 10 areas, not passed features; 24/24 offline evaluator tests. No matched native competitor performance or breadth claim.

## 2026-12-17 — Keep exact EXL3 input tokens independently of output usage

- BIC-11: The existing owned EXL3 worker can emit a distinct prompt-only receipt from exact enqueued input IDs and one observed same-job EOS when `new_tokens` is actually absent. The managed parser requires its canonical non-competing envelope, and only the EXL3 direct bridge publishes the input count. The current Chat reader receives the exact prompt count without an invented completion or total. Invalid counts, conflicting or legacy carriers and other-engine partials cannot certify usage.
- Validation: 12/12 stock worker AST cases (10/12 parent), 32/32 exact linked worker-parsing, bridge-emission and Chat-reader checks (29/32 parent), and 7/7 plan contract checks. Actual Windows EXL3 worker/inference, GPU and full server suite: NOT RUN.

## 2026-12-17 — Save the exact initial multi-reference character set

- Ordinary Chat initial reference-set pin captures the current visit and exact ordered two or three managed images. Rechecks selected attachment identity, metadata and digest while keeping local read handles through the standard history save. A refused save rolls back the staged pin, title and project and does not announce a saved active reference. Fresh chats and prior unsaved ordinary discussion remain supported. No training, uploading, new multi-image inference or independent durable-history compare-and-swap.
- Validation: 288/288 sealed cases, including eight new selection checks, one route/save wiring check and six handler cases using real synthetic local bytes with inert persistence/UI. Parent comparator 273/274 with the new route invariant absent. Four production syntax checks and active execution-plan contract 7/7. Live WinUI, Windows handle sharing, real cross-process history, visual identity and generation: NOT RUN.

## 2026-12-17 — Decode external chat stream lines without corrupting accounting

- BIC-11: The external compatible stream frames bounded byte lines before strict UTF-8 decoding. Corruption interrupts the stream without certifying usage or replacing invalid bytes with display text, while complete earlier events remain available even in the same transport read. One leading UTF-8 BOM, exact line endings, multilingual content and existing idle/deadline limits remain supported.
- Validation: 188/188 focused offline reader, usage and dispatch cases vs 184/188 exact prior behavior, including two isolated cases for the exact production iterator loop. Active execution-plan contract 7/7. Live provider/network, real inference and Windows acceptance: NOT RUN.

## 2026-12-17 — Find one exact earlier Corporate audit entry

- Corporate Settings can explicitly verify a known older sequence while retaining the current verified head, exact already-running Core peer and current review visit. The existing bounded read-only endpoint response is validated as a complete redacted page; only the selected entry's exact sequence, UTC and fixed category are displayed separately. No unrelated rows kept, new auth or backend route, auto-start, fallback, sequential-cursor change, or named-account decision.
- Validation: 147/147 focused source-linked policy/UI wiring and actual AuditLogService synthetic-checkpoint cases. The exact parent passed 131 existing cases and lacked the new feature/wiring oracle; 15 additional focused cases exercise the new type. Three production source syntax checks and all 7 active plan contract checks passed. Live Core, UI and real Corporate audit records: NOT RUN.

## 2026-12-17 — Keep the reviewed switch on its selected Playnite mode

- Exact reviewed Fullscreen change rechecks the required target before closing the source and after the successor inventory. A TV disconnection cannot quietly start Desktop or its minimized fallback. If discovered before close, preserve the current instance; afterward report that no successor was started. Existing standalone fallback preferences and legacy behavior are preserved.
- Validation: 179/179 focused inert launcher tests (172 existing on the parent; 174/179 on the prior launcher with expanded scenarios); active execution-plan contract 7/7. Live Playnite switching, TV and controller checks: NOT RUN.

## 2026-12-17 — Refuse ambiguous fields in buffered quality evidence

- BIC-16: The existing ordinary buffered quality parser does not count case-aliased consumed evidence fields as omitted legacy metadata. A contradictory model, error, role, tool or terminal claim cannot score as the exact requested response. Genuinely absent optional claims and unrelated metadata retain existing behavior. No scoring threshold, transport, tool diagnostic or AUTO change.
- Validation: 29/29 exact compiler-extracted parser/xUnit checks versus 23/29 on the prior parser; active execution-plan contract 7/7. Full Core integration and live model inference: NOT RUN.

## 2026-12-17 — Keep a reviewed Playnite switch away from competing processes

- After the original reviewed process closes, a competing instance does not receive focus and an unavailable or nonempty process inventory stops the switch. Authorization is also rechecked after the bounded observation and before dispatch. Current and legacy paths retain their separate behavior; this is not a process or window lease.
- Validation: 172/172 focused inert checks (166 on prior suite; 167/172 on the prior launcher with expanded cases); active execution-plan contract 7/7. Live Playnite, Win32 focus, TV and controllers remain NOT RUN.

## 2026-12-17 — Guard the saved storyboard narration commit

- BIC-13: Existing explicit generated narration captures the ordinary visit, exact selected scene/marker and durable history checkpoint before local voice intake. Its receipt uses the existing SQLite store only and rechecks the exact row, staged suffix and live owner inside the write reservation. A concurrent change is not overwritten; no live attachment marker is added on refusal, and only the uncommitted new copy uses the existing cleanup. Existing picked/edited/restore workflows, paired sync and backup policy remain unchanged.
- Validation: 33/33 focused policy/wiring and SQLite cases, including nine real disposable SQLite concurrency/admission cases and an exact old-policy comparator of 19/24; two extra cases refuse a removed store or unrelated replacement schema without creating/migrating it. Active execution-plan contract 7/7. Live voice generation, WAV installation/attachment on WinUI, paired sync and film rendering: NOT RUN.

## 2026-12-17 — Guard Playnite switching against replacing the reviewed session

- Current controller, Launcher and Settings read an exact owned source with a positive capability and send it only to the desktop-owner reviewed switch route. Core compares launcher epoch, before-close counter and current mode under the lock immediately before the graceful close, refuses a duplicate, and rechecks activity/cancellation before launching the successor. Legacy client compatibility is preserved, without fallback from new Desktop. Automatic TV behaviour is unchanged.
- Validation: 166/166 source-linked contract, fake-launcher and wiring checks (156 existing checks on the baseline and a new wiring oracle failed on the parent); active execution-plan contract 7/7. Live HTTP owner transport, Win32 Playnite switching, controller, TV and game activity: NOT RUN.

## 2026-12-17 — Navigate file sections in the saved verified diff

- BIC-09: An optional file chooser shows the original exact section of a fully admitted ordinary multi-file snapshot, with full relative path, whitespace view and an unchanged whole-snapshot option. Quoted/ambiguous, renamed, binary or unsupported diff forms stay in the original whole view. No new Git or Core reads, file edits or apply permission.
- Validation: 143/143 source-linked planner/receipt/UI wiring cases, with 11 new planner fixtures and one new wiring oracle (131 existing checks passed on the parent; the new oracle failed there); two affected source files parsed without Roslyn syntax errors. WinUI remains NOT RUN. Active execution-plan contract 7/7.
- Separate exact main regression on `69a7fd9a6cf64169853e723a39379d10b039a7a8` (`fbc09bfe67b2e0be3eb1905903512555f1728217`): Entire current Contracts, Intelligence and Core source with project resources compiled under managed .NET on Linux with 0 errors, 11 CS1701 framework reference compatibility warnings. 56/56 from three unchanged-on-this-slice test classes: reviewed local connection with temporary JSON, Ruby topology with real temporary SQLite and speech wire/WAV with synthetic PCM. This was not the full project build or suite, a coverage result, WinUI, a physical Windows/Android test or release evidence.

## 2026-12-17 — Repeat the focused offline release tooling regression

- Exact public source checked: `b2e0a12565dece58fa88b0ee9627ce00a27eabdf` (`11270cbcb8e8edf35f8fe79046823f7d521bb4de`). Clean checkout; 143/143 Python tests: 13 Coverlet branch parser, 34 readiness dashboard, 57 FPS evidence evaluator, 29 pre-signing inventory, and 10 paired-incognito synthetic assessor cases. The last suite's hyphenated script was executed directly; generic unittest discovery did not discover it and is not counted.
- Active execution-plan contract 7/7. This run inspected fixtures only. No current critical branch coverage measurement, candidate packages, game capture, device pair, Windows or actual release verification. All remain NOT RUN.

## 2026-12-17 — Repair static Ruby relative import navigation

- BIC-10: Use the same exact Ruby resolver for dependency admission and full indexing topology. Statically admitted bare `require_relative` literals resolve to exact local `.rb` source, not a different-language neighbor, inferred index, load-path module or expanded string. The Ruby-only topology witness refreshes unchanged affected files without changing source/symbol identities or manual relations. Ruby code is not executed and unsupported lexical forms are not newly admitted. See the [Ruby Kernel documentation](https://docs.ruby-lang.org/en/4.0/Kernel.html#method-i-require_relative) for the actual requiring-file-relative rule.
- Validation: 45/45 source-linked resolver and temporary SQLite checks, including neighboring C++/Rust/TypeScript coverage (34/45 exact prior behaviour). Active execution-plan contract 7/7. Ruby runtime, native LSP, WinUI and Windows 50,000-file acceptance: NOT RUN.

## 2026-12-17 — Reject ambiguous continuous speech frame metadata

- BIC-13: The existing bounded client validates required identity and sequence, unambiguous PCM declarations and audio payload counters before handing a frame to any consumer. Reject duplicate/aliased known fields and quoted numeric values; preserve canonical producer frames, benign additive fields, fragment handling and optional terminal counters.
- Validation: 23/23 targeted source-linked in-memory stream checks (10/23 exact prior behaviour). The separate WAV writer test and live Core, audio device, playback latency and Windows voice acceptance were NOT RUN. Active execution-plan contract 7/7.

## 2026-12-17 — Compare measured prompt reuse fairly

- BIC-16: Exact matched repetitions cannot choose a latency/speed winner when both receipts positively show different reused prompt fractions. Preserve explicit zero-versus-positive refusal, compatible equal fractions with differing tokenizer totals, and explicit unknown state when receipt counters are missing. Review explains that the timings cannot be compared; no new ranking, authority, or cold attestation.
- Validation: 76/76 exact evaluator, JSON reopen and proof/shortlist checks (72/76 before); 238/238 discovery/presentation checks (236/238 before); active execution-plan contract 7/7. Live model inference, timings, WinUI and AUTO: NOT RUN.

## 2026-12-17 — Count each reported Coverlet method line once

- Release evidence: Require a canonical positive source line identity and reject duplicates per method in strict branch recount. Different methods may share a line; class summary mirrors remain excluded. This follows the [Coverlet Cobertura reporter](https://github.com/coverlet-coverage/coverlet/blob/master/src/coverlet.core/Reporters/CoberturaReporter.cs), which emits the method's source line dictionary. Aggregate-only diagnostics and the 90% requirement are unchanged.
- Validation: 13/13 branch parser and 34/34 readiness dashboard tests (including the rejection at the CLI even with matching report hash and denominator); five duplicate/missing-line variants incorrectly passed before the fix. Active execution-plan contract 7/7. No candidate coverage, Windows run or release acceptance performed.

## 2026-12-17 — Keep malformed workflow input drafts until explicitly repaired

- PRX-AUTO: Ordinary editor Save now refuses missing or aliases of step cards, missing/oversized input lists and repeated positions before request creation or kept-draft consumption. The existing explicit step repair preserves the remaining ordered inputs, goals and roles. Legacy service normalization and run eligibility paths are unchanged.
- Validation: 27/27 focused source-linked draft/editor checks (22/27 prior behaviour with new cases); active execution-plan contract 7/7. Live WinUI save, real run/recovery, external sources and publication: NOT RUN.

## 2026-12-17 — Expire Simple model consent after a slow review

- BIC-16: Recheck the original displayed UTC deadline after the existing asynchronous evidence checks and before dispatch. A clock regression, invalid UTC or expired display refuses dispatch even with newly observed equivalent evidence. The exact boundary and unchanged valid owner review still work; no change to scoring or AUTO.
- Validation: 78/78 focused source-linked review checks (75/78 exact prior behaviour with new cases); active execution-plan contract 7/7. Live Core, model adoption, inference and Windows UI: NOT RUN.

## 2026-12-17 — Keep delayed Fullscreen focus on the owned Playnite launch

- Exact successful manual Fullscreen launch can carry optional PID, UTC process start and executable identity. Desktop rechecks its current Console lease and exact window owner before trying foreground operations. Existing and TV startup paths retain their existing handling; no process-name fallback. An unavailable or retired process witness does not turn a successful launch into a failure.
- Validation: 134/134 focused inert launcher, contracts and Desktop source checks (113 existing checks at baseline; 3 new witness-loss cases fixed); active execution-plan contract 7/7. Live Playnite, Win32 focus, television, controllers and game launch: NOT RUN.

## 2026-12-17 — Compare reviewed Local-First connection under the save lock

- Local-First Settings requires the current Core's exact source-specific review precondition before submitting. Existing owner-authenticated Core route rechecks the reviewed slot before input resolution and under the persistence lock. An intervening connection/removal retires the absent revision, while unrelated slot changes do not. Older callers without the review header retain compatibility; new Settings cannot use that path.
- Validation: 37/37 source-linked Settings/connection checks, including 19 added checks and temporary JSON persistence; active execution-plan contract 7/7. Live WinUI/Core transport, non-cooperating external settings writers and Microsoft/Google provider sign-in: NOT RUN.

## 2026-12-17 — Guided text model destination collision guard

- BIC-16: The current immutable publisher roster is checked for case-insensitive flattened destination collisions before licence, lane and SHA qualification. A bad or incomplete competing row cannot make a same-destination offer safe by being hidden. Unrelated variants and advisory offline hints are retained; no download, ranking or AUTO change.
- Validation: 103/103 focused advisor/presentation/catalogue checks with temporary persisted catalogue state (98/103 on the exact parent); active execution-plan contract 7/7. Live publisher, download, Windows WinUI, GPU and actual model acceptance: NOT RUN.

- **Windows UAI / exact local-source consent (`Use only the exact reviewed local connector path`):** The existing Settings flow reviews an already attested Core, accepts only the exact shown or selected absolute path, and verifies its receipt for the same row and visit. No null redetection, replacement Core, new endpoint, cloud scope or fallback send. 18 focused linked offline checks passed, zero failed; exact changed client compiled against inert control-plane ports. The existing endpoint still does not provide a concurrent same-source CAS. Native picker, socket and account linking remain **NOT RUN**.

- **Windows Playnite / boot-to-hot-plug bridge (`Carry exact startup TV absence into the first live watcher`):** Only a fresh real confirmed absence for the same strong selected TV can seed the existing first watcher; both opt-ins, the ordinary second observation and attested Core gate remain. Later watchers, weak or changed selections, dry-run, simulated, timed-out and ambiguous states do not inherit startup authority. 75 offline linked checks passed, zero failed (60 existing cases; new exact wiring guard distinguishes the original). Actual Windows login, TV attach and Playnite remain **NOT RUN**.

- **Windows BIC-16 / primary text Trending eligibility (`Keep only primary text weights in exact Trending evaluation`):** Exact reviewed identity uses both the managed filename and exact publisher path before a single-file evaluation slot can be admitted. Known projectors, draft/MTP heads and split members do not consume slots. Ordinary catalogue, serving and promotion authority are unchanged. 291 focused offline checks passed, 0 failed (280/291 exact parent). No actual model, GPU, provider or WinUI was used.

- **Windows/Android paired privacy (`Ask the Android keyboard not to learn from the private composer`):** Only Incognito uses the Android [no-personalized-learning request](https://developer.android.com/reference/android/view/inputmethod/EditorInfo#IME_FLAG_NO_PERSONALIZED_LEARNING). Existing connection options and ordinary Chat/clipboard and sync paths remain. Exact Kotlin/Compose sources compiled against the pinned dependencies; two inert editor/connection cases passed. Physical keyboard behavior, native app and phone-to-PC privacy remain **NOT RUN**; the flag is not an enforcement mechanism.

- **Windows diagnosis (`Record focused DXGI, indexing and runtime regression evidence`):** Recompiled actual Contracts and Core source/resources at public `375277652ae22e7d3cb365c9520db5ba4156c9a6`: 0 errors, 11 portable framework-reference warnings. All 412 selected offline checks in 11 classes passed. Managed SQLite/CSV, PDF, exact reviewed runtime admission and inert DXGI topology tests are scoped diagnostics. Native DXGI/PDH/VRAM, installation, full-suite coverage and Windows acceptance remain **NOT RUN**.

- **Windows gaming / lossless manual controller editing (`Preserve controller mappings the editor cannot represent`):** Raw and per-game editor loading refuse aliases or unavailable outputs instead of displaying a flattened draft. Saving rereads the exact device or game override target, so an unrelated fallback does not block a new explicit game profile, and existing unrepresentable bytes are not silently replaced. 99 focused offline checks passed, zero failed, with disposable real JSON stores and synthetic inputs. No physical device, virtual driver, game or Playnite was used; this does not provide a cross-process file lease.

- **Windows Corporate offline / adapter-specific Vulkan retry (`Keep ordinary Vulkan failures out of exact Corporate adapter selection`):** A new properly admitted Corporate adapter reusing an old ordinary Vulkan ordinal no longer inherits that unrelated failure. Existing exact per-model/adapter cooldown, reliable listing and memory, explicit refusal and CPU fallback remain. 29 source-linked offline cases passed, zero failed (28/29 parent). No actual driver, subprocess, GPU, UAC, runtime or network was exercised.

- **Windows BIC-08 / warm CSV after old cross-format rename (`Reparse warm CSV rows with verified legacy TXT provenance`):** Only a current CSV row with a positively recorded plain TXT filename/projection witness takes the held-byte reparse lane. A fresh structured index commits with new coordinates and IDs only if the previous source row and bytes are still exact; failures retain prior evidence as previous and do not suppress a genuine same-byte CSV elsewhere. 73 disposable SQLite/CSV checks passed, 0 failed (67/73 parent), including contention, same-timestamp replacement and cancellation. No blanket migration, native Office or actual user files.

- **Windows UAI-07 / exact Chat reply for positive receipt (`Verify Chat Computer Use receipts only for the exact saved reply`):** Summary and per-action review both require one canonical current reply and its exact archived scope around the existing verifier. A reply that changes or becomes ambiguous while checking cannot display a verified result. Legacy bytes, other signers and audit paths are unchanged. 64 focused source/SQLite cases passed, zero failed (56/64 parent), with ephemeral test signatures and no platform keys. Native WinUI, CNG and actual Computer Use effects remain **NOT RUN**.

- **Windows BIC-04 / exact live adapter topology (`Discard VRAM samples from stale DXGI topologies`):** The same bounded DXGI factory must remain current before and after complete enumeration and after the matching PDH join. The [native IsCurrent contract](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgifactory1-iscurrent) uses a Win32 BOOL. Unknown budgets and incomplete observations do not masquerade as zero or current; valid zero and original UTC evidence remain. 50 exact linked inert tests passed, zero failed (44/50 parent); no NVIDIA-path change or native probe was made. Actual Windows/GPU hot-plug remains **NOT RUN**.

- **Windows diagnosis (`Record focused runtime admission and offline RAG regression evidence`):** Compiled the actual Contracts and Core with embedded assets at public `9e7bdb3c9dcb264abd1342cc9dbeee790bf4c5de`: 0 errors, 11 portable framework-reference warnings. 355 selected offline cases across nine classes passed, zero failed. Synthetic runtime admission, exact policy, RAG/CSV/PDF, guided catalog and passive timer checks are not a live provider, an install, a Windows build, full coverage or physical acceptance.

- **Windows BIC-07 / exact reviewed ComfyUI variant (`Preserve the exact reviewed ComfyUI variant through install and resume`):** Only explicit Update Manager approval for an exact versioned offer can submit a request to the same attested Core. The job preserves the requirement through durable reopening and rejects alternate variants. Missing or older capability and a replaced Core refuse before mutation. The existing automatic/guided/rollback paths are unchanged. 47 source-linked persistence/admission/receipt cases and 26 client-port cases passed (some receipt cases overlap); seven C# sources parsed. Old binaries restored independently cannot enforce the new persisted field. No actual provider, download, WinUI, installation, signing or UAC was exercised.

- **Windows UAI-07 / portable receipt scope (`Keep scoped Computer Use receipts out of portable profiles`):** Recognize only the known legacy and current local table shapes in portable staging. A fresh projected database copies no non-NULL scope or associated receipt evidence; retained legacy no-scope rows do not hydrate as confirmed. Ordinary history, private automatic rollback and the original source/archive stay unchanged. 31 exact source-linked SQLite/ZIP fixtures passed, 0 failed (22/31 parent); no signing key, live profile, native restore or OS effect was exercised.

- **Windows BIC-08 / exact delimited-file rename citations (`Preserve exact CSV citations when a delimited file is renamed`):** Byte-identical name changes and positively identified warm old labels update the exact filename, body sheet names and synthetic heading/search row together. Existing IDs, rows, offsets and vectors are retained; concurrent destinations and ambiguous projection shape cannot claim a current citation. Healthy delimited files use the existing lookup with no extra connection or hash. 64 source-linked disposable SQLite cases passed, zero failed, including independent target-writer contention. Native Windows sharing/case behavior and historical wrong-format repair are not claimed.

- **Windows BIC-13 / durable scoped retry result (`Save accepted storyboard retries through exact guarded history`):** The returning ordinary scoped retry accepts only the captured canonical job and matching saved pair, still, scene and visit. The fixed ordinary Windows staging path is observed before creation and move, and a read-only exact held file verifies bytes during the guarded SQLite commit before live attachment. A retired or unconfirmed result cannot fall back to generic save or delete the output. 58 offline checks passed, 0 failed, including eight actual disposable SQLite CAS cases; changed C# parsed cleanly. Actual Windows file behavior, renderer, independent Core receipt and recovery with no durable witness remain **NOT RUN** or missing. Path checks are not a directory identity lease.

- **Windows BIC-07 / exact ComfyUI publisher tag (`Verify that a ComfyUI asset comes from its exact release tag`):** The unique listed asset must match its official repository, exact case-sensitive selected tag, canonical raw URL path, filename and existing digest checks. A different tag cannot supply reviewed bytes; legitimate automatic same-release fallback and installed reuse are unaffected. 33 focused synthetic policy and wiring tests passed, zero failed (23/33 parent); four C# sources parsed. No HTTP, download, installation or runtime was exercised.

- **Windows BIC-08 / exact document projection reuse (`Keep identical document bytes separate across projection formats`):** Same-source digest twins must also have the same case-insensitive final extension for rename reuse and corpus representative selection. TXT/CSV moves decode the new format, mixed projections can coexist, and rejected workbook conversion does not expose a false text citation. Existing ODF visibility and ordinary same-suffix behavior remain. 57 source-linked disposable SQLite checks passed, 0 failed (53/57 parent). This does not migrate pre-existing stale projections, fix name-bound CSV rename or exercise native Office.

- **Windows STL from Chat / exact original through publication (`Keep an STL revision bound to its exact original through save`):** Reobserve the exact ordinary visit, submitted instruction, previous recipe, attachment and real STL receipt after delayed design, before and during staging and before linking the verified copy. A retired selection cannot attach it; uncertain output stays unlinked rather than creating a new path-only cleanup. 31 focused offline cases passed, zero failed (15/31 baseline), including inert delayed result and staging ports; changed sources parsed cleanly. No real Core, media write/export, WinUI, slicer or printer was run.

- **Windows BIC-09 / exact focused line in a dense review (`Find one exact review line inside a dense diff snapshot`):** Revalidate the whole admitted raw/escaped block and its coordinates and end markers while allocating a numbered view for only the exact short selected row. A previously too-large ordinary block can now provide that row; malformed or overlong hits still refuse. 131 offline exact parser/snapshot tests passed, zero failed (126/131 parent). No actual workspace, Git process, source file, apply or native UI was exercised.

- **Windows BIC-13 / exact scoped video retry (`Recheck exact storyboard video retry before local dispatch`):** The existing ordinary retry checks the frozen scoped attempt, current visit, scene/motion, pin and still between source and Core waits, before tracking and at the existing create boundary. Exact reorder/title-only edits and unrelated generic retry retain their behavior. 40 focused offline checks passed, 0 failed, with ordinary serialized history and inert source/transport seams; no actual file, renderer or network was exercised. This is not atomicity after dispatch or proof of native recovery, which remain **NOT RUN**.

- **Windows media / exact predecessor idle timer (`Retire an idle timer when its owned media runtime is replaced`):** A positively owned replacement listener retires the captured predecessor under its still-current coordinator lease before the old timer can admit cleanup. Same process reuse, early refusal and exact explicit renewal remain; an unknown prior record requires a verified process start inside the bounded dispatch observation. Actual managed Contracts and Core sources compiled with zero errors and 11 portable framework-reference warnings; 185 focused actual-assembly cases passed, zero failed, with inert lifecycle ports. No native launch/stop, verified RTX process exit or VRAM recovery was run.

- **Windows PRX-AUTO / explicit draft dependency repair (`Let workflow drafts repair explicitly reviewed invalid inputs`):** Review the exact raw entries on one card before removing invalid or repeated input positions. The draft must still have the same cards, order, lists and values, and keeps valid input priority. Saved workflow versions, other cards and permissions remain unchanged; no save or task is started. 111 offline editor, dependency-priority and run-preflight checks passed (103 comparable parent cases and the new expected source refusal), and two production C# files parsed cleanly. Native editor testing remains **NOT RUN**.

- **Windows BIC-13 / exact current storyboard clip (`Keep current storyboard preview from selecting an older clip`):** A later unmatched request/reply in the active scope and revision stops the current named or numbered preview rather than displaying the older clip as current. Explicit previous-revision preview, an exact new completed pair and unrelated revisions retain their behavior. 27 offline checks passed, 0 failed (24/27 parent), including real history-model serialization/reopen with synthetic attachments. Native WinUI, decoder, actual export and rendering remain **NOT RUN**.

- **Windows PRX-AUTO / reviewed ordinary Tools queue (`Keep ordinary Tools workflow runs on their reviewed Core`):** The Tools list attests a single saved history snapshot, shows its exact version and admits only the same view, immutable row and Core for the existing default-Cancel Run dialog. After approval, the frozen input is sent once with no fallback and a stale receipt cannot claim success. Create/delete and capability rules are unchanged. 53 offline checks passed, 0 failed, and both production C# sources parsed. No native UI, actual socket, queued task or external operation was performed.

- **Windows competitive acceptance (`Refresh the three Windows reference acceptance scenarios`):** Rechecked primary documentation for Unsloth Studio Data Recipes, Locally Uncensored 3.1.8 and AnythingLLM scheduled results. The canonical plan sharpens the existing matched scenarios for structured recipe validation, bounded Windows isolation evidence and exact run history. This does not add duplicate coverage, change approval rules or claim a native benchmark. Plan contract checks passed; all comparisons remain **NOT RUN**.

- **Windows media setup / exact curated publisher match (`Keep freshly confirmed curated checkpoints eligible for guided review`):** A currently attested Standard listing may corroborate one already-supported curated pin only when capability, loader registry, exact repo/path/revision, name, size, SHA-256, license and precision agree. Display and final guided admission share this projection; ordinary catalog, checksum, fit and download consent are unchanged. 115 exact source-linked cases passed, 0 failed (111/115 parent), including synthetic hardware and shipped image/edit/video registry entries. Actual publisher, native GPU/WinUI and media rendering/download remain **NOT RUN**.

- **Windows PRX-AUTO / kept workflow editor draft (`Keep the saved workflow draft intact when closing its editor`):** Reopening borrows the exact in-memory draft rather than consuming it. Cancel or hiding preserves the original; explicit replacement or first Save can touch only that slot, and a late or ambiguous result cannot resurrect it. No workflow history, disk, queue or API change. 27 offline draft and receipt cases passed, 0 failed, and the changed production C# parsed cleanly. Native WinUI and actual Save remain **NOT RUN**.

- **Windows development diagnostic (`Record 775 focused managed checks on the reviewed main snapshot`):** Recompiled actual Contracts and Core source and resources at exact public `7febe69ca25e4ec923d81c73bc9d6060513e7591`. Pure managed Roslyn: 0 errors, 11 framework-reference compatibility warnings. Diagnostic run passed all 775 selected cases using disposable application and temporary roots, including benchmark SQLite and inert input runner, backup projection, Ollama cached usage and Go indexing. Native Windows, real providers, full suite and branch coverage remain **NOT RUN** in this diagnostic.

- **Windows BIC-16 / current Fast role input custody (`Recheck measured file custody before assigning the Fast role`):** The existing explicit Fast choice rechecks each admitted local file stamp and requires the current typed selected GPU and the sole current physical inventory row to agree. Missing or replayed evidence uses the existing smallest eligible Standard fit. 65 focused offline checks passed, 0 failed (58/65 parent), including the exact owner endpoint source and a temporary SQLite catalog. No general rank, routing authority, license, provider or AUTO promotion change. Native GPU and historical physical adapter evidence remain **NOT RUN**.

- **Windows PRX-AUTO / reviewed recoverable Workspace queue (`Keep recoverable workflow approvals on the reviewed Core`):** A new recoverable approval uses the exact Core and immutable row that supplied the displayed saved workflow before its nonce is created. Replaced processes, bootstrap or token cannot dispatch this approval. Reopening retains the original session/nonce and does not recapture it. 69 focused offline cases passed, 0 failed; three changed sources parsed cleanly. Native WinUI, attested socket and real task submission remain **NOT RUN**.

- **Windows PRX-AUTO / reviewed ordinary Workspace queue (`Bind a reviewed ordinary workflow run to its original Core`):** Only the exact saved snapshot's attested Core can receive the frozen one-shot ordinary request or confirm its scoped result. Replacement, retired visit or malformed receipt cannot claim queued tasks. The endpoint, recoverable nonce, permissions and the separate Tools Automation screen are unchanged. 61 offline checks passed, 0 failed, and the two modified production sources parsed; no Core request, task, native WinUI or external action was performed.

- **Windows BIC-16 / saved benchmark input custody (`Retain model benchmark input evidence across restarts`):** A new nullable SQLite observation is supplied only by the corroborated held single-file benchmark lease. The current visible speed cohort requires the exact observed size, write and creation metadata, so replacements with older write times no longer inherit a report; legacy diagnostics/history remain. 34 exact source-linked cases passed, 0 failed (28/34 parent), with disposable SQLite and an inert runner. No fresh cryptographic identity, routing change, active-adapter verification or native GPU measurement is claimed.

- **Windows BIC-05 / BIC-11 / Ollama exact cache subset (`Preserve exact cached prompt counts in Ollama replies`):** Add the documented `prompt_eval_cached_count` for [Chat](https://docs.ollama.com/api/chat) and [Generate](https://docs.ollama.com/api/generate) only after exact same-record usage admission, including zero and no guessed values. Properly dispatched terminal SSE evidence is required for this optional NDJSON field. Conflicting optional data is withheld while established aggregate, identity and model rules remain. 129 focused offline checks passed, 0 failed (121/129 parent), including an inert in-memory native pump. Live Ollama, vendor SDK and native Windows remain **NOT RUN**.

- **Windows BIC-03 / unrounded mandatory comparison (`Decide competitive benchmark cells before display rounding`):** Recompute the same three admitted gate metrics from raw timing and count evidence after exact pairing. Display rounding and evidence schema are unchanged; synthetic sub-precision TTFT improvements and decode or batch regressions produce their actual decision rather than a rounded tie or false win. 254 exact PowerShell source/block fixture checks passed, 0 failed (251/254 parent). No actual inference endpoint, GPU or Windows benchmark was run.

- **Windows development diagnostic (`Record focused backup, binding and Go regression evidence`):** Recompiled actual Core source and embedded resources from public `f7cbedb2a0108d0f8e557581279aae0a68c53aeb`. Portable Roslyn: 0 errors, 11 framework-compatibility warnings. 624 selected offline cases from 30 classes passed, zero failed, including actual backup projection and isolated Google binding and Go index. No real user profile, cloud provider, native Windows run, full suite or branch coverage was exercised.

- **Windows BIC-06 / read-only DPI preflight (`Add an opt-in preflight for Windows DPI acceptance inputs`):** `get-acceptance-prerequisites.ps1 -NativeDpiPreflight` verifies the explicit expected scale marker and ordinary bounded adjacent executable/DLL metadata for the exact harness path or default. The existing default is unchanged. The portable prerequisite fixture passed, including rejected scales, missing members and redacted diagnostics; the old script refuses the new opt-in. Actual scaling, monitor, App launch and native UI matrix remain **NOT RUN**.

- **Windows BIC-10 / Go storage fields (`Index exact named Go fields with storage type prefixes`):** Direct named fields with bounded slice, simple array and receive-only channel type prefixes gain physical navigation locations without treating bare embedded generics as fields. The Go-only declaration update preserves existing file/symbol IDs and manual relations; later edits withdraw the obsolete locations. 10 exact source-linked parser and SQLite tests passed, zero failed (8/10 parent). Go workspace execution, native LSP and the 50,000-file Windows benchmark remain **NOT RUN**.

- **Windows Portable / device-only storyboard checkpoint privacy (`Exclude device-only storyboard resume tickets from portable profiles`):** The existing fresh profile projection recognizes but never copies the local storyboard resume table. Staged legacy imports trigger this projection even without a comic marker; malformed shapes refuse without replacing the input. Ordinary history, source files, archive bytes and in-process rollback are kept. Real temporary SQLite, inert ZIP and exact backup helper excerpts: 22 passed, 0 failed (16/22 parent). No actual profile, restore endpoint, live DB or Windows acceptance was exercised.

- **Windows gaming / passive Playnite inventory (`Distinguish unavailable Playnite inventory from confirmed absence`):** The TV/controller observer buffers named same-session observations before consuming a process sample. Failed inventory or session reads remain NOT RUN instead of proving closure; acquired wrappers are disposed across sample boundaries. 105 offline synthetic and source checks passed, 0 failed (93 baseline cases); no native process inventory, Playnite, TV, games or controller tests were run.

- **Windows development diagnostic (`Record the exact managed Core diagnostic for 574 checks`):** Recompiled the actual Core and resources at exact `02aa2d00d1b7d971d5a88a83150d022bc6d7ad10` from the official `main` archive with existing Contracts/Intelligence references and genuine Acornima. Portable Roslyn: 0 errors, 11 framework-reference compatibility warnings. 574 selected offline cases across 27 test classes passed, 0 failed. Later Portable, storyboard and Google binding commits have separate focused evidence. Full server suite, branch coverage, Windows build and native acceptance remain **NOT RUN** in this diagnostic.

- **Windows UAI / exact local Google Drive binding (`Bind local Google Drive reads to the exact approved session`):** A new in-process receipt identifies only one locally approved binding. Read and disconnect reject missing/stale receipts and owner/profile mismatches; exact offline local disconnect and in-flight cleanup still work. Actual owner session and reader with inert transport: 42 focused cases passed, 0 failed (37/42 old behavior). There is no production caller, new scope, public connection flow or provider-side revocation. Google sign-in and native multi-profile validation remain **NOT RUN**.

- **Windows BIC-13 / durable storyboard selection (`Recheck the saved storyboard attempt before dispatching each stage`):** Exact ordinary visit and saved resume ticket are rechecked through read-only history before startup and at both create callbacks. Another view's discard or replacement cannot submit a further stage after the refusal; no detached batch prewarm, job replay, new storage or touching completed output. Fifteen focused cases passed, zero failed, with independent SQLite reader and writer connections and three clean C# parses. No atomic guarantee after dispatch starts. Native rendering and recovery before durable local artifact witness remain **NOT RUN** or missing, respectively.

- **Windows Portable / ancestor-first startup preflight (`Check portable application paths before launcher dispatch`):** Standard and Corporate Lite layered launchers use the same metadata-only policy to refuse known redirected or deferred paths before inspecting the executable or dispatching. Only the exact bare UNC boundary is exempt from the attribute probe because [GetFileAttributesW does not support a network-share root](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getfileattributesw#remarks); this is not evidence that the share is available. Descendants, local volume roots and existing arguments remain checked or preserved as before. 44 focused inert checks passed, 0 failed. Three Windows-only synthetic topology cases and native launch, removable storage and SMB remain **NOT RUN**.

- **Windows gaming / explicit Console power preference (`Keep the prior Console power preference when saving fails`):** A refused save restores the previous visible selection and does not request Core recovery; only a successfully saved deliberate disable invokes the existing route. 50 focused offline checks passed, 0 failed, with 42 baseline cases and the new handler assertion failing against the original. Native Windows power behavior, Playnite and TV remain **NOT RUN**.

- **Windows media catalog / exact current offer retention (`Keep current verified media offers in the bounded catalog`):** Storage pruning retains the currently attested hash-pinned feed batch ahead of history, with existing download ordering within each group and deterministic retention ties. Keyword-only writes cannot evict current offers, while expired or failed proof receives no priority. 32 focused source-linked cases passed, 0 failed (parent 28/32), with a temporary catalog and inert publisher fixtures. Real publisher, WinUI and media runtime remain **NOT RUN**.

- **Windows BIC-08 / recover opted-in partial paged PDF OCR (`Recover partial paged PDFs when opted-in OCR becomes available`):** Distinguish observed OCR availability from the requested mode, preserve old searchable content during exact repair, and promote only if previously cited pages still exist and fewer pages are missing. Unimproved watcher retries back off; manual Start, changed bytes and later eligible scans remain available. Actual managed Core sources including watcher dispatch compiled with zero errors; 11 framework-compatibility and one unassigned diagnostic field warnings in the portable compiler harness. 107 targeted cases passed (including 30 paged PDF, with production PdfPig and temporary SQLite), 0 failed. Native Windows OCR, WinUI and large-corpus throughput remain **NOT RUN**.

- **Windows BIC-13 / clip review confirmation (`Verify the live preview timeline before saving a clip`):** An ordinary review confirms exact live duration twice with the same visit, marks and audio choice. Stale selections remain editable and cannot reach export; the separately reopened decoder retains its previous tolerance. The updated source contract still checks private composer binding and both media picker guards. 163 focused offline cases passed, 0 failed; four changed C# files parsed cleanly. Native WinUI, decoder and real clip export remain **NOT RUN**.

- **Windows BIC-16 / live managed EXL3 layout (`Recheck managed EXL3 layout before offering its engine`):** The catalog drops structural eligibility and engine compatibility for a missing config, weights, registered directory or a location outside the managed path boundary; restored layout is projected without rewriting the manifest. Actual catalog source and isolated synthetic layout/manifest: 15 passed, 0 failed (parent 10/15). This is layout evidence only; native Windows, GPU and runtime loading remain **NOT RUN**.

- **Windows BIC-09 / exact review exclusion retention (`Keep explicit file exclusions across the same verified review`):** Rebuilding the same ordinary card keeps excluded files only while the direct destination, Core and workspace observations, raw summary and unique ordered evidence still match. No review object or grant is reused. Sixty-four linked model and wiring cases passed; the old comparable subset was 49/50. No real Git, workspace execution, Core or Windows UI was used.

- **Windows BIC-16 / model catalog cached provenance (`Withhold stale cached provenance for managed GGUF catalog rows`):** Reuse the old publisher revision and digest only after one ordinary file observation and matching inventory/managed hash metadata. A stale size or stamp, mismatched inventory, invalid cache or redirected file retains the existing local-only label and no digest. Ten linked actual catalog and temporary metadata cases passed versus five before. No new hashing, model, route, activation or native Windows file operation was exercised.

- **Windows release evidence / exact managed parser regression (`Record managed Core regression with the pinned JavaScript parser`):** On exact `3c2f84cd70631bc349e7b199348361f846e5ff79`, managed Contracts, Intelligence and Core compiled without errors, with current embedded resources and the genuine NuGet-hash-verified Acornima 1.9.1 assembly. Eleven CS1701 messages reflect older-framework dependency references under the portable Roslyn harness; 432 selected checks passed with the network isolated. That includes actual Acornima and SQLite rather than an inert parser. No full MSBuild project run, full test suite, native Windows, external LSP, packaging or release acceptance is claimed.

- **Windows BIC-10 / exact CommonJS destructuring imports (`Index literal CommonJS dependencies in simple const destructuring`):** The pinned parser recovers a literal relative static dependency for plain top-level `const` object destructuring only. Ambiguous loader aliases, dynamic keys and unsupported patterns still fail closed. JavaScript topology rechecks unchanged manifest bytes and preserves existing file/symbol and unrelated/manual relation identities. Thirty-eight actual Acornima and temporary SQLite checks passed versus 36 before. No JavaScript, Git, real LSP or native Windows execution was used.

- **Windows BIC-16 / paired terminal evaluation receipt (`Require both terminal stages for a Simple model comparison receipt`):** Simple review now checks the terminal phase, both completed stages and the exact expected performance workload before accepting a current comparison handoff. The exact ledger, NoWinner, actual consent and AUTO remain unchanged. 174 linked comparison, manual review and cohort cases passed versus 165 before. No provider, model, Windows Core transport, inference or native acceptance was used.

- **Windows BIC-07 / exact MSI repair receipt (`Bind Windows MSI repair evidence to the exact pre-repair CLI`):** The optional probe producer binds its pre-probe CLI identity in the summary, and both offline consumers require the restored sidecar identity to match. A previous repair report without the declaration cannot prove the repair, without invalidating independent lifecycle-only evidence. 109 synthetic Python checks and five isolated receipt-producer checks passed; two PowerShell scripts parsed. No real MSI, installer, native repair, destructive action or signing was performed.

- **Windows BIC-10 / exact JavaScript callable owner (`Index exact owners for static JavaScript callable fields`):** The pinned Acornima AST adds source-only qualified locations for positively unique public static callable fields. The JavaScript-only epoch backfills, moves and withdraws aliases while retaining old IDs, manual links and unrelated language rows. Fifty-two actual Acornima and temporary SQLite tests passed versus 47 on the baseline. No indexed JavaScript, real Git, external LSP or native Windows execution was used; 50,000-file acceptance remains NOT RUN.

- **Windows BIC-13 / explicit sung music intent (`Honor clearly requested lyrics alongside instrumental style terms`):** Narrow bilingual direct requests for lyrics or singing override a generic beat/soundtrack style without overriding explicit instrumental or no-vocal wording. Ambiguous or quoted phrases keep existing defaults and generation consent and route are unchanged. Forty offline cases passed versus 30 before. No model, playback, generation or native Windows was used.

- **Windows Corporate / interrupted read-only audit page (`Keep the verified audit cursor after an interrupted local page read`):** Only an eligible timeout or connection interruption on the current older-page view keeps the already reviewed checkpoint and presents an explicit retry. The next request must still verify the exact head. Denials, conflicts and malformed/retired views keep the existing refusal behavior. Eleven linked checks passed; the old comparable subset was 8/10. No live Core, credentials, Corporate files or native WinUI were used.

- **Windows BIC-11 / explicit API task usage evidence (`Require exact paid response evidence before reporting token cost`):** A paid task with an expected model only credits usage if the response reports that exact model and a single unambiguous primary choice. Ambiguity leaves the valid reply and existing estimate intact without recording actual cost. Fifty-three linked runner, grant, reader and inert transport cases passed versus 45 before. No provider, real credentials or paid requests were used; no invoice or live acceptance is claimed.

- **Windows BIC-13 / intact serialized music text (`Preserve complete Unicode characters at music prompt limits`):** The existing style and lyrics limits no longer split a valid Unicode supplementary pair. Complete text within the bound, graph settings and instrumental fallback are unchanged. Fifteen source-linked generated-workflow JSON checks passed versus 13 before. No ComfyUI, generated audio, playback or native Windows was used.

- **Windows BIC-15 / conservative daily history retention (`Keep good daily history snapshots when backup retention is uncertain`):** Only bounded ordinary daily SQLite snapshots with a positively bound nonempty conversation can count. Seven exact survivors must remain leased and be revalidated together; an obsolete candidate must match its original digest on the exact native handle. Unknown input, sharing problems or unsupported identity retain extras, with no path-delete fallback. Ten synthetic SQLite and source-order checks passed versus two on the baseline. No real backup, Windows disposition action or restore was used.

- **Windows BIC-16 / corrected catalog clock (`Keep explicit model discovery usable after a backward clock correction`):** A successful exact lookup removes only an unrelated historic badge whose original observation is beyond the new successful time. The stored observation bytes, previous row and equal/past valid display remain unchanged. Fifty-three linked provider-fixture and real temporary catalog checks passed versus 52 before. No publisher traffic, ranking, activation, real Windows clock or AUTO was tested.

- **Windows BIC-09 / post-picker verified diff (`Reconfirm the selected verified diff before displaying review blocks`):** The existing ordinary block picker repeats one exact bounded diff under matching workspace fingerprints and a current approved Core verification after file selection and before re-entry. Disagreement or stale ownership refuses before display. Apply authority and final revalidation are unchanged. Thirty-four inert linked cases passed; the old comparable subset was 23/24 with the new wiring assertion failing. No real Git, workspace execution, Core or Windows UI was used.

- **Windows BIC-05 / explicit Ollama preload refusal (`Refuse unsupported Ollama preload requests before generation`):** Stock empty Generate preload shapes no longer reach completion dispatch. PaRuX returns a local typed JSON 400 instead of silently routing or promising residency. Both stream modes, existing supported prompts and validation order are tested. 123 linked handler, translation and sampler/format checks passed versus 118 before. No provider, SDK client, native runtime or Windows service was run.

- **Windows BIC-06 / narrow Create Video inputs (`Keep Create Video controls reachable on narrow workspaces`):** Only Create Video's dimension, advanced and start-image groups use the existing wrap layout. Inert narrow-width measurement keeps the last control inside each group; the wide layout retains spacing and order. Eight linked layout/wiring checks passed versus three before, and two files parsed. Native DPI, keyboard focus, Narrator and WinUI remain NOT RUN.

- **Windows BIC-04 / GPU sample age (`Preserve original AMD and Intel adapter sample age in status`):** Re-observing the same cached AMD/Intel adapter cannot renew its capture. The oldest exact snapshot or adapter observation remains the expiry reference and malformed/non-UTC clocks fail closed. Seventy-five linked numeric, identity and status-binding checks passed versus 68 before; four C# sources parsed. Actual AMD/Intel discrete drivers and native hot-plug remain NOT RUN.

- **Windows BIC-07 / additional exact signed-update regression:** On exact `fd7dd3650a07042104a0c39d65ecb24dd57aed04`, 163 source-linked discovery, shared signature verifier, package-byte and installer-boundary cases passed. These include the twenty declaration fixtures and stock temporary synthetic signing fixtures. No production key or asset, real package/signature, native installer or live endpoint was used.

- **Windows BIC-13 / video continuation PNG (`Verify bounded filtered PNG rows before video continuation`):** The existing bounded PNG preflight now verifies scanline/filter counts and Adler trailer with streaming scratch storage, rejects the tested trailing/concatenated data cases and preserves valid split and Adam7 bytes. Forty-seven offline fixtures passed versus 36 before. No FFmpeg, uploader, renderer or model was used; native continuation and resident video remain NOT RUN.

- **Windows BIC-07 / literal signed update declarations (`Require exact declarations in authenticated update manifests`):** The shared verifier requires explicit canonical envelope members and consumes each required signed payload field once after successful signature checking. Missing fields are not supplied by object defaults, and consumed aliases/duplicates refuse. Unused extensions keep their prior behavior. Twenty isolated shape and source-contract tests passed versus one before. No key, signature generation, live download, package or native installer was used.

- **Windows BIC-03 / bounded multiline reference SSE (`Handle bounded multiline reference benchmark SSE events`):** The reference parser joins standard dispatched data fields within the explicit per-event field and character limits. Model, completion ID, exact usage, timing and winner gates are unchanged. Invalid, duplicate, over-limit, multiple-document or incomplete events cannot certify a sample. 111 isolated PowerShell parser checks passed versus 109 with prior admission. No real endpoint, model, comparative campaign or Windows acceptance was run.

- **Windows BIC-16 / verified single-file speed scope (`Keep the exact adapter stable through an explicit model speed read`):** The evidence-only file read uses the existing pair of adapter observations around dependency hashing with exact continuity. A replacement with the same durable specs cannot certify the newly observed speed scope. Fifty-nine linked temporary file, ledger and adapter-bound checks passed versus 57 before; four C# sources parsed. No new probing, model start, routing-policy or AUTO change; live Windows eGPU/model acceptance remains NOT RUN.

- **Windows STL / actual flat-bed contact (`Require a genuinely flat projected bed contact on printable STL`):** The emitted mesh must show sufficient near-horizontal downward area on the ground plane. The support heuristic remains independent, and accepted output vertices and other topology gates are unchanged. Seven linked geometry cases passed versus four before, including genuinely clipped flat geometry, a cable clip and a raised phone stand retaining two measured bores. No model, native Chat, slicer or printing was used.

- **Windows BIC-08 / exact indexed document outline (`Resolve a single indexed file projection for document outlines`):** Outline and indice resolve one permitted file row before reading coordinates and retention status in the same SQLite snapshot. Equal-rank same-name copies are ambiguous even when byte-identical; a prior/withheld projection cannot be silently replaced. Revision diff still groups equal content. Nine synthetic OpenXML and actual temporary SQLite cases passed versus five prior. No viewer, Office, native UI or live provider was used.

- **Windows media 4B / conservative passive slot evidence (`Refuse ambiguous slot members during passive assistant retirement`):** A case alias for a consumed slot member is unconfirmed in the exact authenticated passive probe. It cannot authorize stop or deferral. Ordinary parser behavior and unrelated metadata are unchanged. Fifty-six linked parser, passive observation and inert stop cases passed versus 52 prior; two C# sources parsed. No live HTTP or process actions occurred; native Windows exit and same-adapter VRAM recovery remain NOT RUN.

- **Windows PRX-AUTO-003 / durable exact consent retirement (`Durably stop an exact retired workflow before waiting on its lease`):** Consent retirement now records the stop for the exact existing run under the short schedule lock before attempting the execution lease. A held or reopened store cannot resume it after re-enable, while the independently saved draft and newer claims are unchanged. Fifty-seven linked checks passed against real temporary store state and independent lease handles versus 55 before. No live dispatch, external traffic or native acceptance was run.

- **Windows guided media / installed immutable checkpoint (`Verify installed guided media models against reviewed publisher bytes`):** Explicit Verify files holds and checks the exact active supported loader file, byte count and hash against a reviewed publisher pin throughout the same companion inventory receipt. A same-size replacement or ambiguous loader file cannot certify readiness. Polling, manual, curated, music, voice and 3D behavior are unchanged. 106 linked planner/worker/managed-file tests passed, versus 103 on the comparator; five C# sources parsed. No native Windows volume, WinUI, ComfyUI, live publisher or rendering was tested.

- **Android companion / exact Incognito display visit (`Hide private Android chat immediately when paired visit changes`):** Private transcript, errors and unsent text fail closed against independently published replacement Core state; retired edit/send callbacks refuse and the new visit has a fresh memory-only composer. A genuinely neutral unpaired visit is distinct. Ordinary shared history, route and retention rules are unchanged. Twelve linked Kotlin checks passed versus eight on the baseline, and four sources parsed. Native Android, process death and two-way physical paired isolation remain NOT RUN.

- **Windows BIC-13 / last storyboard batch admission (`Reconfirm the exact storyboard still immediately before batch dispatch`):** The existing pre-create callback checks the same reviewed board revision, request, visit, motion and checked start-image digest. A missing or retired board cannot fall through to generic save. The job-ID checkpoint and local completion preserve the admitted serialized streaming flag and update timestamp. Twenty-six policy, wiring and exact SQLite checks passed (25 on the exact preceding source); four C# sources parsed. No live dispatch, rendering, WinUI or restart recovery was tested.

- **Windows BIC-13 / durable scoped storyboard batch completion (`Commit scoped storyboard batch clips before reporting them saved`):** The existing active batch stages the managed output without replacement, holds the exact hashed local bytes and records the reviewed current reply in the guarded SQLite transaction before publishing completion. A changed or refused tail stays unconfirmed and never retries or overwrites through the ordinary finalizer. Twenty-three linked policy/SQLite checks passed versus 16 prior; four App C# sources parsed. No live Core, native playback or renderer was run. Core receipt verification and recovery before local completion remain separate.

- **Windows BIC-10 / verified index topology (`Verify captured file bytes before managed topology backfill`):** Managed full fallback and scoped incremental backfill decode only the bounded bytes matching the captured manifest digest. A missing or changed member cannot publish new topology; the pending journal survives without claiming rollback of earlier independent file projection. Clean retry repairs stale engine-owned links without removing manual links. Four real temporary SQLite and file-race fixtures passed versus zero on the baseline. Native watcher, Git/LSP integration and the Windows 50,000-file benchmark remain NOT RUN.

- **Windows BIC-16 / Simple evaluation pre-start refusal (`Keep Simple evaluation review usable after an attested pre-start refusal`):** Only the exact canonical bounded HTTP 503 from the same attested Core and current in-flight review proves either named pre-scheduling refusal. No job ID, unknown response or retired peer/review can be mistaken for a safe retry. The selection remains available for a new explicit confirmation; there is no automatic run or authority change. 104 linked candidate/cohort cases passed versus 100 on the comparator, and seven C# sources parsed. Native WinUI, live owner transport and models remain NOT RUN.

- **Windows release validation / exact managed follow-up (`Record managed pinned-context and Responses regression evidence`):** On exact `b9375d04574157ef937f103e22fa3a4e46b51643`, managed Core and Intelligence compiled with no errors and ten compatibility-harness reference warnings, with an inert unrelated JavaScript declaration parser for the unavailable dependency. 243 selected tests passed without observed failures. One additional stock fixture passed actual in-memory ASP.NET streaming with complete provider usage and buffered continuation with unknown usage. This replaces only the previously NOT RUN in-memory route check; real providers, native client, WinUI/Windows, full suite and packaging remain NOT RUN.

- **Windows BIC-13 / reopened storyboard clip ownership (`Do not reattach unverified storyboard video after reopening Chat`):** Generic recovery cannot attest the exact scoped video output. An in-progress scene-bound reply is marked unconfirmed without contacting Core, attaching bytes or rerunning. Partial binding markers fail closed, the job and saved metadata remain intact, and unrelated video recovery remains eligible. Forty linked and inert recovery checks passed versus 31 on the baseline. Exact scoped resume, native WinUI and real rendering remain NOT RUN.

- **Windows Playnite / desktop startup fallback (`Keep the saved desktop startup choice when either settings write fails`):** Console/TV and Windows sign-in now share one validated, synchronous save path for the existing desktop window fallback. A failure retains the prior live choice and both controls; a successful edit synchronizes them without writing twice. Selected-TV startup, hot-plug, Playnite and Aniky are unchanged. 42 linked offline tests passed; the exact old handler adapter missed both new wiring contracts. Native Windows settings, sign-in, TV and Playnite remain NOT RUN.

- **Windows BIC-16 / comparable prompt-cache conditions (`Reject model timing comparisons with mismatched observed prompt reuse`):** Exact persisted same-repetition samples explicitly reporting zero versus positive reuse cannot yield a latency win or speed-based shortlist. Equal and unreported cache conditions retain prior behavior; no independent cache-state conclusion or policy change. 69 exact source-linked evaluator/store cases passed versus 66 on the baseline, and 12 bilingual reason cases passed versus 10. No live provider, Windows benchmark, model launch or AUTO activation was run.

- **Windows BIC-11 / Responses token evidence (`Withhold Responses usage when the provider did not report valid counts`):** The hosted-compatible wire admits a complete nonnegative consistent aggregate with proved detail subsets, otherwise explicit null. Output and continuation are independent; Chat and Anthropic wire shapes are unchanged. 23 cases against the exact buffered mapper and inert SSE writer passed versus 1 on the prior source with identical fixtures. The added in-memory HTTP continuation regression, real client/provider and native Windows remain NOT RUN.

- **Windows BIC-08 / producer extraction limits (`Expose source extraction limits in pinned document context`):** The exact admitted current pin now keeps a positively recorded extraction limit from the same SQLite snapshot. NULL/zero add no claim, another source cannot lend the marker, and a second token-budget cut reports both limits without changing accounting. 20 focused temporary SQLite/policy checks passed versus 18 on the comparator. Native workspace, Office and live inference remain NOT RUN.

- **Windows BIC-08 / bounded pinned context (`Bound indexed document pin reads and refuse disagreeing passages`):** The current unique workspace pin reads a bounded prefix in its indexed snapshot, compares all admitted overlap blocks and preserves whole Unicode characters at both excerpt and token limits. Clip and contradictory-overlap states do not claim more source evidence than observed. Sixteen focused temporary SQLite and policy cases passed (12 on the old behavior). Native workspace, live inference and Office remain NOT RUN; extractor-level truncation is tracked separately.

- **Windows BIC-07 / exact published update assets (`Bind signed update review to published asset byte evidence`):** Before signature review, the offered envelope must match published byte count, optional SHA-256 and valid UTF-8. An optional advertised MSI digest must match the detached signed manifest. Legacy null or absent digest never replaces signature or package verification. 143 source-linked offline checks passed; the original 125-case exact parent passed, and six of eight new asset checks exposed the issue when only the optional property was added to old behavior. No live GitHub update, MSI download, elevation, signature production or native acceptance was run.

- **Windows BIC-09 / exact saved diff review (`Inspect invisible whitespace in saved coding diff review`):** A reversible display-only view identifies tabs, invisible spacing, literal escapes and record termination in the same admitted historical text. Invalid or expanded over-limit content keeps only the original, unmodified copyable view. 33 source-linked and inert modal checks passed versus 24 baseline; no Git, Core or Apply action. WinUI review and clipboard remain NOT RUN.

- **Windows PRX-AUTO / date-only freshness (`Require timezone-safe freshness for unzoned research dates`):** The 30-day drafting and recovery rule evaluates the full possible UTC span of an unzoned publication day. Older-copy suppression uses the opposite bound. Exact timestamp behavior, source policies and stored metadata are unchanged. 88 source-linked offline checks passed (84 on the prior equivalent predicates); four C# files parsed. Live research, actual models and WinUI remain NOT RUN.

- **Windows UAI-06 / truthful browser retirement (`Report retired browser control without claiming native blocking`):** All three command boundaries now use the same fixed app-retirement exception. It leaves browser exit and network blocking unverified; sticky admission, existing best-effort cleanup and capture are unchanged. Twenty source-linked inert checks passed including ordered original cleanup; three C# sources parsed. No browser, networking, traffic or OS confinement was tested.

- **Windows BIC-08 / known current-file refusal (`Distinguish prior document text when a rescan cannot read its source`):** Exact missed observations and changed-file read failures retain their prior passages/citations but no longer present them as current. A positively collected file wins over overlapping refusal; unrelated siblings, cancellation, deletion protection and privacy rules remain intact. Nine selected SQLite cases passed using the actual managed candidate assembly, including reopening and successful same-timestamp revalidation; source-linked comparator reproduced six failures. Native ACL, WinUI and downstream viewer remain NOT RUN.

- **Windows BIC-16 / actual-fit memo (`Key ordinary model fit to the actual observed adapter and RAM budget`):** One observed adapter/backend and RAM budget is used per ordinary cohort, with exact eligible keys and uncached fallback for incomplete/saturated evidence. GPU/RAM/backend changes cannot inherit old fits and a Corporate transition cannot credit the ordinary observation. 25 linked tests passed against the exact revised managed candidate; 34 combined with nine document cases. Managed Core compiled without errors (ten harness reference warnings); no native GPU, model, launch or first-message integration run.

- **Windows BIC-15 / exact current backup risk (`Require exact current rollback risk for a reviewed backup override`):** A separate reviewed Desktop import binds the second confirmation to the exact staged ZIP digest and normalized known missing-store set. Both are rechecked against the actual rollback snapshot under the existing restore gate before publication/retention or live-store replacement. A refusal never falls back to the legacy override. The portable Core+Contracts compiled with no errors; 144 focused cases passed against the actual managed candidate assembly, including synthetic ZIP middleware, isolated staging and inert client dispatch. No native UI, actual restore or cross-process freeze was verified.

- **Windows BIC-08 / no automatic second citation open (`Do not automatically open a file again after a verified citation jump`):** The verified path only attempts the exact positioned viewer; it has no shell fallback. Failure after dispatch can mean an external window already opened, so the current row reports uncertainty and retired rows cannot publish. Legacy/nonverified behavior remains unchanged. Seventy-two linked offline cases passed, including awaited failure after Core or view retirement; five files parsed. Native PDF/Excel/PowerPoint and the older script transport are not attested.

- **Windows UAI-07 / receipt hydration (`Restore a local Computer Use receipt only to its exact saved reply`):** Local history stores a nullable reply scope and requires exact owner/content plus one completed assistant row across branches before attaching it. Read-time attachment does not imply signature validity and does not open keys. Legacy rows are preserved but withheld; malformed dynamic types are ignored. Sixteen isolated actual SQLite checks passed, including concurrent bounded additive migration and protected read behavior, with an inert key port. No OS actions, signing, browser, WinUI or CNG validation ran.

- **Windows BIC-03 / ambiguous streamed comparison answer (`Keep alternate streamed answer surfaces out of competitive rankings`):** The competitive evidence parser marks contradictory or case/duplicate-aliased alternate answer surfaces as ambiguous, while retaining canonical timing for diagnostics. An ordinary null placeholder and unrelated metadata are unchanged. The exact offline PowerShell production-parser fixture suite passed 251/251 vs 243/251 on the unmodified parser. No benchmarks, external providers, native runtime or rankings were run.

- **Windows BIC-16 / explicit automatic Chat review routing (`Route explicit code reviews to the existing Reviewer role`):** Bounded English/Italian sentence-head requests to review an exact kind of code artifact choose Reviewer instead of Coding. Media keeps precedence; explicit selections, admitted worker tasks and eligibility rules remain unchanged. Quoted, negated, incidental and implementation phrases are not promoted into the new intent. 63 isolated linked checks passed vs 57 exact parent, and two files parsed. Native serving and actual loaded model bytes remain NOT RUN.

- **Windows BIC-15 / exact Settings backup restore (`Keep Settings backup restore tied to the exact approved Core and ZIP`):** One held archive, exact digest and reviewed Core bind both confirmations, including the typed rollback-snapshot override. Preflight retirement or a changed Core blocks transport before dispatch where still possible. A truncated/mismatched stream cannot enter the existing full-body guard. No automatic replay or replacement-Core refresh follows an ambiguous/affirmative receipt. 128 linked offline checks passed, including synthetic ZIP against the actual admission middleware and inert owner transport; five files parsed. Exact BackupClient compiled with an inert controller boundary. Native Windows, live sockets and restore remain NOT RUN.

- **Windows BIC-16 / Simple NoWinner (`Explain confirmed NoWinner outcomes in Simple model evaluation`):** Receipt identity and plausible terminal UTC ordering are required before reporting a bounded cancellation, quality, performance or other failure reason. Existing exact empty incomparable-scope/clock refusals use their reason, while stale or contradictory replies remain unconfirmed. No new run, activation, policy input or review is granted. 83 linked offline tests passed, with verified parent regressions for the new behavior; five C# sources parsed. Native WinUI and actual model runtime remain NOT RUN.

- **Windows BIC-08 / indexed citation identity (`Verify the saved file identity before jumping to a document citation`):** Reviewed Desktop-owner search can request a position proof for ordinary PDF, XLSX and PPTX hits. The same current Core and result visit plus a bounded exact-byte read lease are required before a positional open request. Plain review is separate and explicitly warns about external edits/network; a retired Core cannot launch anything. Corporate does not request the proof, and ordinary/paired/web/Viewer responses do not expose it. 53 linked offline tests passed with real temporary files and inert open ports; eight sources parsed. No claim is made about the historical parser's snapshot or the bytes eventually opened by the Windows viewer. Native UI, Office and viewer dispatch remain NOT RUN.

- **Windows PRX-AUTO-003 / global STOP across execution owners (`Keep global workflow STOP durable when another host holds the run`):** A positively observed global STOP persists the exact eligible run ID under the schedule lock before orphan recovery attempts the independent execution lease. A busy lease cannot lose the stop. A fresh host neither resumes the staged private work nor replaces the previous private draft; later claims are outside the old cutoff. 75 exact offline state/host checks passed vs 73 on the parent, where the fresh host actually dispatched its inert draft callback. Two sources parsed. Native runtime/Core and external actions remain NOT RUN.

- **Windows BIC-16 / earlier observations from unavailable feeds (`Show dated Model Hub observations from unavailable feeds without actions`):** A partial broad refresh now preserves the original date and exact reviewed file for previously observed Standard rows from explicitly unavailable feeds. Advanced displays up to twelve read-only rows separately; current eligibility, ordering, downloads, recommendations and AUTO are unchanged. Store read/write validates historical metadata and refuses tampering without rewriting it. Fifty isolated offline tests passed, including fixture provider/cohort regressions and actual temporary catalogues; seven files parsed. Real provider discovery, physical offline and WinUI remain NOT RUN.

- **Workbook rescan follow-up (`1a826bf2f8e7d0fb83df32150cee38bfcf849927`):** The exact managed Core source compiled with no errors and ten harness framework-reference warnings alongside the existing inert unrelated JS parser. All 16 in-tree workbook cases passed, including the real temporary SQLite format upgrade, withheld search results and normal rescan. Native Office, Windows and full server suite remain NOT RUN.

- **Windows BIC-08 / workbook visible text (`Exclude phonetic annotations from standalone workbook search text`):** The standalone OOXML reader indexes direct and rich-run cell text, not phonetic annotations, preserving visible order, spacing and coordinates. It withholds the prior structured projection until normal rescan; classic and archive readers are unchanged. Three exact extracted source and real SQLite cases passed versus zero on the comparator, including synthetic XLSX and XLSM with no executable macro. Three C# sources parsed. Full Core rescan and native Excel remain NOT RUN.

- **Windows PRX-AUTO / draft range removal (`Remove and restore an exact workflow draft range safely`):** The local editor previews the numbered range and applies explicit removal only if at least one card remains and no surviving step consumes the range. Exact graph/card checks refuse stale edits and preserve input order. One-use Undo keeps edits made to surviving step text and restores only the reviewed copies. 122 focused offline checks passed, including 16 new cases and explicit SQLite save/reopen/old-version preservation; three files parsed. Native WinUI remains NOT RUN.

- **Windows BIC-13 / immutable resident worker startup (`Load the resident Diffusers image worker from exact embedded bytes`):** The existing benchmark-only image session no longer writes or opens a replaceable worker script. It sends one bounded Base64 frame to the exact owned child before readiness, with a separate expected SHA-256 and a fixed Python isolated-mode launcher. Later generation commands keep the existing protocol, and no renderer/provider was run. 40 linked protocol and inert pipe checks passed; three C# sources and the two embedded Python strings parsed. Python/Windows launching, package provenance, native generation and the resident video loader remain NOT RUN.

- **Windows BIC-09 / neutral historical task review (`Review the saved verified coding diff without opening the worktree`):** The worker retains the same single-repository diff text used by its existing accepted fingerprint rather than doing a second mutable worktree read. The bounded inline proof is checked against the exact verified completed task on an already running reviewed Core. The app shows a close-only, read-only historical diff, not today's working tree; no Git operation, source write, apply or editor is triggered by this viewer. 23 offline checks passed, including true synthetic Git worktree capture under empty configuration and reopening from the receipt after the worktree is gone; five files parsed. Native rendering and full task lifecycle remain NOT RUN.

- **Windows Gaming / per-game controller recovery (`Retry transient saved-controller lookup for the same owned Playnite game`):** The existing Playnite controller profile lookup can retry at bounded monotonic intervals after only a positively identified saved-library sharing or lock failure. It rechecks the same owned game and Playnite generations, paths and policy, cannot retry permanent/unknown outcomes, and does not replay a restore. 130 source-linked checks passed, including 12 new inert ownership, timing and lookup cases. Native filesystem lock semantics, Playnite, controller and TV remain NOT RUN.

- **Windows BIC-13 / stop an interrupted video (`Let Create stop the exact original interrupted video job`):** The existing recovery card offers one explicit Stop only after the accepted same-Core video is observed queued or running. A fresh exact check precedes the owned attested, bounded, header-only POST; a different or unavailable Core cannot be used. The result distinguishes requested/unconfirmed from confirmed cancellation. 35 offline checks passed, including extracted production request code with an inert peer that refuses replacement before receiving a request; five files parsed. Live Windows attestation, UI and cancellation are NOT RUN.

- **Windows BIC-16 / owned cold diagnostic transport (`Attest the exact owned child transport for cold diagnostics`):** Only explicit cold attempts use the strict child transport. It admits the exact planned executable and owned PID/start generation, disables proxy/redirect, verifies each new connection before request bytes, rechecks generation for reuse, and refuses changed or unverified child. Readiness, model checks and SSE share this lifetime. Ordinary evaluation, historical receipts, ranking and AUTO are unchanged. 222 isolated linked tests passed and five files parsed. Windows socket evidence, actual selected GPU and bytes opened by the child remain NOT RUN.

- **Windows BIC-10 / C and C++ include topology (`Remove false C and C++ includes without rebuilding the saved index`):** A physical-line guard refuses include-shaped text in comments, raw literals and continuation state. A dedicated epoch re-observes unchanged exact sources when only the C/C++ witness is missing; the old owned edge is removed while declarations, manual edges and other current languages are left intact. 37 exact linked SQLite checks passed, versus 27 on the public comparator and 36 on the intermediate patch lacking the C/C++ refresh gate. No compiler, project execution or preprocessing parity; native LSP, WinUI and 50,000-file benchmark remain NOT RUN.

- **Windows BIC-13 / comic panel variant by prompt (`Draft a comic panel variant from its exact source and explicit change`):** The English/Italian normal-Chat command uses the selected saved panel's caption and description plus an explicit visual change to create a distinct text-only panel at the chosen position. No fixed dialog, model or renderer is involved. Stale source, repeated or out-of-bounds description and a bare command refuse before save. The prior draft, reference and visuals are untouched. 33 linked offline tests with temporary SQLite and an independent writer passed; six files parsed. Windows UI and actual panel rendering/edit remain NOT RUN.

- **Windows BIC-13 / durable comic reference admission (`Bind private comic adoption to the current durable character pin`):** Existing private journal reads require the exact active owned pin and selected attachment/digest in the same saved history transaction. Clearing or replacing a reference with a different image prevents using stale staged/adopted bytes even when live draft state is unchanged. 113 offline checks passed versus 105/113 parent, including actual temporary SQLite and independent writers with an inert protector; three files parsed. The production render port, completed-transcript adoption, Windows protection and native UI remain NOT RUN.

- **Windows BIC-06 / exact history-search focus evidence (`Require an exact keyboard-focus witness in the Windows DPI matrix`):** The collapsed-pane case brackets Ctrl+F with owned native window observations and checks the exact active, visible search edit and unchanged draft. The TRX reader needs the scoped evidence for both collapsed cases per scale; legacy reports remain diagnostic only. 79 synthetic PowerShell evidence tests plus 29 managed geometry, policy and fixture syntax checks passed. No device identifiers, coordinates or draft text enter the focus witness. Native FlaUI/WinUI and physical 100/125/150 percent remain NOT RUN.

- **Windows BIC-11 / final MCP accounting (`Withhold final MCP usage if the admitted runtime changes`):** A runtime change while the provider stream drains prevents final aggregate token/rate publication. Partial text can stay; the existing route-changed terminal advises reviewing tool activity before deciding whether to retry. Pre-send behavior is unchanged and no automatic reroute/retry occurs. Source-linked streams: 110 passed, versus 108 on the exact parent including two new refusal cases; a synthetic tool executes only once. Live tools/providers and native Windows remain NOT RUN.

- **Windows BIC-11 / optional vLLM render receipt (`Keep invalid vLLM prompt receipts from counting or blocking Chat`):** Canonical rendered token IDs still yield a count. Ambiguous case aliases or a model label that cannot be decoded yield no exact value and no parse exception on the optional Chat path. Exact source-linked tests improved from 21/27 on the parent to 27/27 in an isolated network namespace. The actual vendor/provider and Windows remain NOT RUN.

- **Windows media / swap scenes by title (`Swap two exact storyboard scene titles from ordinary Chat`):** Normal Chat accepts two distinct exact titles using the current text-only or pinned board, refuses duplicated titles, and preserves their scene/revision/media identities with the existing Undo. The pinned guard checks the exact predecessor and the absence of even a malformed resume row inside the transaction; missing storage refuses without repair. 378 offline checks including extracted save predicates on temporary SQLite and late independent writers, eight syntax parses. Native HistoryStore integration, WinUI and rendering remain NOT RUN.

- **Windows PRX-AUTO / move a draft step range (`Move and undo a workflow step range without changing input priorities`):** The existing editor offers graph-safe final positions for consecutive cards. Exact review and undo preserve card identities, roles and ordered inputs; refusal leaves the whole draft unchanged. The move is local, with no save or run. 106 linked offline checks passed, including SQLite new-version save/reopen with prior history unchanged. Two existing source assertions now follow the stronger previously implemented editor-visit retirement and draft save guard; no case is skipped. Five files parsed. Native WinUI, touch and keyboard acceptance remain NOT RUN.

- **Windows BIC-04 / GPU topology snapshot (`Reject DXGI GPU inventories invalidated during enumeration`):** Before and after enumeration, the factory must confirm its topology with the native Win32 BOOL. A stale, incomplete or over-limit scan reports unavailable without emitting partial adapter capacity. Sixteen linked offline checks passed, including synthetic hot-plug invalidation and adapter bounds. Physical DXGI, eGPU hot-plug, driver and VRAM behavior remain NOT RUN.

- **Windows BIC-05 / buffered Ollama reasoning replay (`Replay buffered Ollama thinking only on the exact running local model`):** For ordinary buffered text, a bounded prior assistant `thinking` field maps to the managed reasoning-preserving launch only when the explicit role still binds to that exact single model. Missing, wrong, changed or unsupported launches cannot start/switch an engine, retry through ordinary routing, or send to an external provider. Exact managed-source compile: no errors, with the existing inert unrelated JavaScript parser fixture. Network-isolated regression: 162 passed, including actual handler refusal and synthetic translation/attestation. Upstream SDK replay with a real Windows model is NOT RUN.

- **Windows BIC-16 / paired cold acquisition (`Acquire paired cold diagnostics through a bounded coordinator`):** An internal coordinator durably advances reference then challenger under one scoped lease and bounded cumulative time. Cancellation drains the runner before releasing the slot. Exact durable receipts and a current witness are required for an inspectable result. Linked offline checks: 81 passed, including real temporary receipt/cohort stores, stale reservation, lost receipts and stop cases. Live slot binding, native witness, hardware measurements and pair UI are NOT RUN; ranking and AUTO are unchanged.

- **Windows media / durable numbered character reference (`Commit an exact character-reference switch before announcing it`):** Normal Chat snapshots the exact ordered reference set and holds its selected managed image through the existing history save. A refused save removes only the staged switch and notice. Active or closed storyboards retain their existing precedence. Linked tests: 336 passed, including synthetic PNG, read leases, and temporary SQLite save/reopen/refusal through an inert history-store port. Actual app HistoryStore, WinUI and rendering remain NOT RUN.

- **Windows BIC-16 / durable paired cold cohort (`Persist paired cold cohorts without adopting interrupted receipts`):** A new bounded private envelope store supports exact adjacent commits and an explicit exclusive-owner recovery step. Interrupted work is not replayed or upgraded from a standalone receipt; capacity refuses rather than silently erasing chronology. Linked isolated suite: 59 passed, including real temp-file lease/refusal and crash-order simulations. No pair admission/UI or measured authority. Windows filesystem, hardware and abrupt power-loss remain NOT RUN.

- **Windows media / same-visit storyboard clip marks (`Keep explicit storyboard clip marks for the current chat visit`):** Up to four exact verified recorded clips can retain a kept pair in local memory. Reopening exposes it without applying marks; Restore remains explicit. Changed bytes, story visit, timeline or Gaming retires admission. Ordinary preview is unchanged. Linked policy/wiring and extracted helper fixtures: 131 passed, five C# files parsed. Native decoder, playback, export and WinUI remain NOT RUN.

- **Windows BIC-09 / exact read-only spaced finding (`Open the exact read-only finding diff for filenames with spaces`):** Existing published findings can review one current ordinary spaced tracked path without relaxing any Selective Apply admission. The bounded NUL manifest and exact single-file Git headers disambiguate paths, and repeated diff/fingerprint ownership is still required. Managed offline: 207 passed with real synthetic Git worktree evidence; five source files parsed. Native WinUI and writes are NOT RUN.

- **Windows UAI / exact Computer Use approval (`Show the entire exact task before Computer Use consent`):** Normal Chat's local confirmation no longer truncates the task. The full bounded plain text is available in the named keyboard-scroll region, with Cancel default. An invalid, stale or cancelled turn cannot use approval or trigger a consent retry. Fourteen linked and inert cases passed; five C# files parsed. No live Computer Use, route/provider or native WinUI run.

- **Windows BIC-16 / paired cold cohort state (`Define exact paired cold diagnostic cohort transitions`):** A pure prospective envelope binds two reviewed immutable inputs, fixed ordered attempts and the matching planned context. Failed/unknown reference settles instead of admitting the challenger; verification never substitutes missing or replaced receipts. Linked isolated suite: 37 passed, including real bounded store pruning. Durable admission/orchestration, native child-open evidence, live comparison, and ranking/AUTO remain unchanged or NOT RUN.

- **Windows media / linear-light image downsize (`Preserve image contrast when reducing an sRGB review copy`):** The existing downsize action converts sRGB samples to linear light before alpha-weighted area averaging, then encodes sRGB again. Exact flat colors and transparent coverage remain, and the original and reviewed-copy authority do not change. Linked pixel suite: 203 passed versus 200 passed and three reproduced color failures on the previous algorithm. Native WIC/WinUI and speed remain NOT RUN.

- **Windows Corporate / Viewer runtime status (`Limit Corporate Viewer runtime status to basic backend health`):** An exact Corporate Viewer request receives only fixed backend state and no detailed model/process data. The ordinary web card adapts to that basic response; other roles and the mobile API retain their separate existing shapes. Source-linked managed compile and 78 focused tests plus two exact browser DOM fixture checks passed. Native browser login, Windows Core and real Corporate roles remain NOT RUN.

- **Windows BIC-06 / single storyboard review keyboard scroll (`Make the single comic storyboard review scrollable by keyboard`):** The whole existing dialog content, including its inputs and exact preview, now shares one named vertical region with a Tab stop. Save and scope are unchanged. Two source/wiring checks passed; the previous layout fails the new assertion. Two C# files parsed; physical WinUI keyboard, screen reader and DPI remain NOT RUN.

- **Windows BIC-16 / Advanced Model Hub cold diagnostic (`Add an explicit cold diagnostic to Advanced Model Hub review`):** The optional card verifies exact Core support, shows the reviewed installed publisher file, and then requests one separate diagnostic with explicit confirmation. Check and Stop use only the exact receipt and original Core; inconclusive and retired results never trigger retry, selection or AUTO. Actual backend wire, linked policy and App wiring: 17 passed. No native WinUI, device/cache timing, or ordinary ranking change.

- **Windows Playnite / uncertain chosen TV at startup (`Keep ordinary TV startup visible when display presence is unknown`):** Ordinary startup no longer applies configured minimize to a timed-out, partial or ambiguous observation of a selected TV. Verified presence, verified absence, no-selection fallback and separate sign-in behavior are unchanged. Linked probe/policy/wiring: 42 passed; old collapse 39 passed and failed all three new uncertainty cases. Three sources parsed. Native Windows/TV/Playnite/controller acceptance remains NOT RUN.

- **Android/Windows pairing / ordinary Chat custody (`Keep ordinary Android chat scoped to its exact paired PC`):** The ordinary transcript and its enqueue/save callbacks follow the authenticated observed pairing generation instead of the token alone. True new pairing cannot adopt earlier shared context; an authenticated same-epoch refresh may retain the visible transcript without replay of old requests. Existing local composer and stricter private admission remain. Inert Kotlin: 14 passed; actual ViewModel/pairing/network sources linked-compiled and six source files parsed. Full app/Compose, Keystore and real phone/PC remain NOT RUN.

- **Windows media / guided ACE-Step source path (`Review the exact relocated ACE-Step checkpoint before guided setup`):** Only a unique canonical AIO checkpoint with the same approved bytes can move within the official publisher repository. Setup shows and binds the exact pinned file path, rejecting duplicates, unauthorized folder shapes and changed approval. The manual path and canonical local destination are unchanged. Service with fake publisher/prerequisite ports: 39 passed; localized presenter and wire regression: 75 passed; 10 files parsed. Live download, WinUI and native music generation are NOT RUN.

- **Windows BIC-16 / Desktop-owner cold diagnostic API (`Expose isolated cold diagnostics through the desktop owner job route`):** Only an authenticated loopback Desktop request with exact opt-in recipe and publisher review can schedule the private attempt in the existing single job slot. Its purpose-specific status and Stop cannot see ordinary history; restart can read only an exact retained terminal receipt. Ranking/AUTO unaffected. Overlay managed build and 288 isolated handler, runner and job regression cases passed. Native request, Model Hub UI, actual runtime/cache/GPU and Windows remain NOT RUN.

- **Android/Windows pairing / local epoch (`Distinguish a fresh Android pairing from an authorized address refresh`):** One opaque value remains inside the encrypted record; explicit LAN or tunnel re-pairing mints it, while the exact owned tunnel refresh and routine rebuild do not. Failed legacy backfill retains usable prior credentials without a continuity assertion; no Chat custody or protocol changes. Ten linked Kotlin tests passed, including credential-store and owner wiring with platform stand-ins. Real SharedPreferences/Keystore durability and Android–PC acceptance are NOT RUN.

- **Windows BIC-13 / same-chat continuity in storyboard batches (`Carry reviewed comic continuity notes into storyboard scene batches`):** The optional existing pinned-comic review can include shared notes in the exact reviewed still text per scene without changing motion, pin, original comic, or older scene identity. Unsupported or stale input refuses the whole append. Linked batch/serialized history and wiring tests: 100 passed; four C# sources parsed. No rendering, native WinUI or full App SQLite run.

- **Android/Windows Incognito / unavailable health (`Distinguish unavailable Android Incognito checks from unsupported Core`):** An unreachable or unreadable paired-PC health check is no longer treated as proof the Core needs an upgrade. Either refusal preserves the local unsent private turn and never submits it to ordinary Chat. Eight direct Kotlin plus four extracted admission checks passed; both localized XML entries verified. Native Gradle build, physical pairing and restart acceptance are NOT RUN.

- **Windows BIC-16 / cold receipt versus STOP (`Order cold diagnostic STOP against final receipt publication`):** The per-attempt gate orders STOP against the final receipt move and prevents duplicate positive publication. A stopped uncommitted attempt may record a nonpositive cancellation; an earlier committed receipt stays historical. Staging and byte hashing remain outside this lock. The 209-case isolated Core suite includes both orders and reentrant STOP. No public admission, native runtime, ranking or AUTO change.

- **Windows media / 4B busy deferral (`Retry passive 4B unloading only after an observed busy slot`):** A positive busy slot observation defers passive release without a stop attempt. The existing bounded retry re-admits the exact ended media lease and assistant, then requires newly observed idle without repeating ComfyUI cache release. Unknown/retired evidence and already-attempted stops are not retried. Focused linked coordinator, process bridge and inert observations: 141 passed; seven sources parsed. Live Windows process/GPU and VRAM recovery remain NOT RUN.

- **Windows BIC-10 / Python import topology (`Exclude Python docstring examples from indexed import topology`):** The index ignores import examples in multiline document strings and related literal state. When an unchanged repository is reopened, the Python epoch refreshes checked owned import inputs and edges only. Real edges, opaque IDs and unrelated manual relations survive. Synthetic SQLite and linked graph suite: 76 passed; prior behavior 74 passed and failed both new cases. Native LSP, WinUI and 50K benchmark remain NOT RUN.

- **Windows BIC-16 / isolated cold diagnostic (`Add an isolated cold candidate performance diagnostic runner`):** A separately fingerprinted internal workload requests no cache reuse and records terminal observations in a bounded dedicated store. Explicit zero and whole-prompt parity across every repeat are required to label a run cold; STOP, replaced bytes and stale publisher metadata fence publication. No API/UI, promotion evidence, AUTO or ordinary ledger changes. Managed build and isolated focused suite: 205 passed. Actual cache behavior, loader-opened bytes and native Windows remain NOT RUN.

- **Windows STL / latest exact through-hole diameter (`Resize the latest verified STL through hole without moving it`):** Normal Chat and the existing edit surface can resize the latest verified through hole without repeating its XY coordinates. The guarded rebuild preserves previous cutters, original bytes, ground and extent; signed/overprecision, unchanged, unverified and unsupported requests do not create a copy. Seven focused managed geometry/refusal cases passed across runs; seven changed C# sources parsed. Native Chat, slicer and printing remain NOT RUN.

- **Windows Corporate / V2 execution-profile restore (`Keep V2 execution profiles inside backup restore rollback`):** The optional validated execution-profile sidecar is the final commit step inside the existing gated restore. An atomic profile publication failure now triggers automatic rollback of previous committed stores, with explicit separate reporting when that rollback fails; the previous profile remains unchanged. Owned failed staging is cleaned up. Managed source build and focused backup guard, sidecar and SQLite suite: 20 passed. Windows-native Corporate, locks and ACLs remain NOT RUN.

- **Windows BIC-08 / explicit document-file intake (`Let Documents add only explicitly selected local files`):** Documents can pick individual local files without registering a parent source. The chosen files are copied via bounded staging without editing originals or replacing existing names. A typed acknowledgement does not imply indexing is finished, and a disabled collection is not enabled. Linked suite: 15 passed, including synthetic temp SQLite selection/citation; three sources parsed. Native picker, Windows handles and live Core indexing remain NOT RUN.

- **Windows BIC-16 / whole-prompt and cache evidence (`Preserve terminal prompt and cache observations for candidate performance`):** Each repetition retains independent nullable terminal whole-prompt and cached-token observations. Early-only counters cannot certify a sample; disagreement still refuses it. The actual managed runner and reopened ledger preserve explicit zero, positive and unknown separately. Focused fixture/runner suite: 195 passed. Ranking, election and AUTO remain unchanged; cold candidate measurement and native comparison remain NOT RUN.

- **Windows Playnite / repeated Console request (`Keep repeated Console requests from interrupting an owned Playnite handoff`):** A second explicit Console request cannot create a new launcher foreground action while the exact owned Fullscreen handoff is active. The action does not suppress ordinary launcher or stale/unowned routes. Linked/inert and wiring coverage: 61 passed; two App sources parsed. Physical Playnite, controller and TV are NOT RUN.

- **Windows BIC-13 / generated narration validation input (`Prepare Wan speech validation samples from local generated narration`):** A saved mono 24 kHz narration can be converted from the exact selected second to 16,000 frames in the existing validation copy. The fixed low-pass converter does not read outside the selection, and the 16 kHz extraction and original recordings stay unchanged. Linked suite: 149 passed, including canonical Wan validation and bounded synthetic frequency response checks. Native picker, live Kokoro playback and Wan S2V remain NOT RUN.

- **Windows BIC-13 / speech validation source (`Export an exact scene narration sample for speech validation`):** Normal Chat provides a contextual export after an exact matching saved 16 kHz mono scene recording is selected. An explicit offset selects exactly 16,000 frames, saved as a new verified WAV in the chosen local folder without editing the recording, attaching the result, or invoking a model. Linked suite: 140 passed, including the production Wan validation WAV check; two App session/view sources parsed. No native picker, rendering or audio-device run.

- **Windows BIC-11 / unresolved-model tokenizer cache (`Keep unresolved model tokenizer counts scoped to their request`):** A known backend with unresolved model identity no longer shares per-text counts between requests. A valid current reply stays measured and file-bound generations still share cached counts. Linked token counter and prompt-budget tests: 85 passed, 84 passed and one reproduced stale-hit failure on the old source. Native tokenizer and wider provider acceptance remain NOT RUN.

- **Windows PRX-AUTO / unpublished text recovery (`Revalidate source freshness before restoring staged text drafts`):** An unpublished staged text draft cannot resume on an exact repost whose known original aged beyond the freshness window. The same run settles Interrupted without replay and retains the prior completed draft. Unique current evidence and existing printable policy remain. Schedule and evidence managed fixtures: 107 passed, versus 106 passed and the new case failing on the previous build. Live Core, model and Windows remain NOT RUN.

- **Windows Corporate / fresh fallback memory (`Recheck Corporate CPU memory after verifying alternate models`):** Cold start and Vulkan failure both refresh RAM after verifying nonempty eligible alternatives. The original model is replanned under its current ceiling; a changed assignment refuses substitution, and no new candidate scan is started. Extracted behavior and backend policy: 21 passed; changed sources parsed. Native RAM and Corporate runtime startup remain NOT RUN.

- **Windows BIC-13 / prior scene narration (`Restore the previous verified storyboard narration`):** The optional normal-Chat command switches the exact current scene to its prior verified WAV without modifying either file. A detach, ambiguous/identical audio, repeated restore or changed review cannot select a different track. Linked policy, WAV file and serialized-history suite: 138 passed; two session sources parsed. Native WinUI, playback and full App history persistence remain NOT RUN.

- **Windows media / short reviewed clips (`Reject mismatched durations for short reviewed clips`):** The decoded-output duration check uses the smaller of the original 150 ms cap and one fifth of the reviewed duration. A 300 ms selection cannot accept a half-length or half-again-as-long result merely through the old absolute allowance. Longer selections retain the prior cap. Render, audio, timeline and copy publication behavior are unchanged. One hundred three source-linked media policy checks passed, versus four new boundary failures on the old check. Native Windows codecs, decoder and WinUI were NOT RUN.

- **Windows BIC-05 / Ollama show catalogue identity (`Resolve Ollama model details against canonical catalog IDs`):** The model-details endpoint accepts case variants of a uniquely advertised ID and projects the canonical model's capabilities, including embeddings. Unknown and colliding IDs still refuse, malformed selectors still fail, and the OpenAI catalogue lookup is unchanged. Thirty-five focused managed model-metadata and synthetic reply tests passed; the earlier ordinal lookup failed six linked cases. No sockets, native Ollama client, Windows or live provider were used.

- **Windows BIC-16 / standalone model proof (`Refuse known split and auxiliary files in one-file model proofs`):** The scoped one-file launch, plan and managed proof share a filename eligibility veto for known GGUF split parts, projectors and auxiliary files. The check runs before runtime transitions and keeps ordinary manual split loading available. An eligible name does not prove which native model components were opened. One hundred nine focused managed proof, launch and comparison cases passed; the prior behavior failed eight new linked name and wiring cases. No native model was loaded. Windows runtime, actual child-loaded bundle evidence and measured promotion were NOT RUN.

- **Windows BIC-07 / stable release metadata (`Require explicit stable publication flags before reporting an update`):** A release response must explicitly supply both boolean draft and prerelease fields. Missing, malformed or ambiguous values cannot certify either a newer release or a current version; valid false/false and existing refusal of true remain. Signed installer trust, handoff and release authorization are unchanged. One hundred twenty-five linked discovery, installer-boundary and trust checks passed with in-memory HTTP versus three new missing-flag failures on the exact prior behavior. Real GitHub, WinUI and MSI installation were NOT RUN.

- **Windows BIC-16 / installed projector suggestions (`Keep projector suggestions tied to the installed model origin`):** A pinned installed model, including a complete pinned split, only suggests a unique compatible projector whose independently recorded origin and revision agree and whose local file observation still matches its record. Stale, unavailable, foreign or ambiguous candidates cannot become the advertised companion; unpinned legacy display is unchanged. This inventory is not a new hash of the current bytes or proof of the originally selected pair. Seventy-one focused managed planner, manifest and synthetic transfer checks passed; the extracted inventory case also passed and failed on the old association logic. No actual provider, model or runtime was used. Native Windows vision remains NOT RUN.

- **Windows BIC-08 / vector rebuild for real headings (`Rebuild vectors for genuine passages named file name`):** The synthetic filename row is excluded by its exact ordinal, not by comparing a user document's heading. Readiness and rebuild can therefore include real body passages headed file name without embedding the synthetic row or changing source visibility. Forty-four managed SQLite/vector/regression checks passed using a synthetic embedder, versus one new failure on the previous build. Native Windows and real embedding providers were NOT RUN.

- **Windows BIC-08 / indexed passage provenance (`Keep real indexed document passages that resemble metadata`):** Existing SQLite row ordinals and document tiers now distinguish synthetic filename rows from actual body text that starts with File, Type and Size. Structured/positioned passages retain their exact citations, generated metadata stays conservative, and no document scope, schema or file access changes. Ninety-nine managed SQLite/search/regression checks passed using synthetic fixtures, including thirty linked focused exact/keyword/provenance checks; the prior predicate failed three of those. Native Windows OCR, Office and model-backed RAG were NOT RUN.

- **Windows BIC-16 / stored capability lane (`Keep stored capability overrides within their named content lane`):** Existing filename markers now determine the local candidate lane rather than inheriting the caller's requested lane. A marked opposite lane is refused by Force; Prefer and its automatic fallbacks stay inside the same named lane and cannot use an unfiltered role default. Other explicit routing is unchanged. This does not treat unmarked files as proven publisher identity or assert exact model bytes. One hundred ten focused managed capability and candidate-ranking regressions passed with synthetic fixtures. Live Windows model load, publisher evidence and automatic promotion were NOT RUN.

- **Windows BIC-09 / large-diff reviewed line (`Show an exact reviewed row when full diff numbering is too large`):** The locator can number an already-admitted selected bounded block independently if the full numbered preview is too large. It reports exact old/new coordinates from the immutable snapshot, with no reread, synthetic opposite line or change to Apply. Twenty-nine linked planner/diff and source-wiring checks passed; the changed view parsed without errors. Native WinUI, Git and actual edits were NOT RUN.

- **Windows BIC-03 / comparable visible completions (`Exclude ambiguous completion-token subsets from visible benchmarks`):** Exact visible throughput cannot be certified when recognized reasoning, audio or accepted/rejected prediction subcounts are nonzero or ambiguous. Canonical zero, absent or null subcounts and unrelated extensions remain compatible; PaRuX does not subtract or rewrite provider-reported usage. Two hundred forty inert production PowerShell and SSE evidence checks passed versus one hundred eighty on the original source. No provider, workload rerun, external request or native benchmark was executed.

- **Windows BIC-06 / Image Viewer keyboard bounds (`Keep Image Viewer keyboard focus at navigation bounds`):** When the exact focused navigation button reaches the first or last image, the existing viewer moves keyboard focus to a still-enabled direction before disabling that button. It rechecks the same live dialog, view, root and chat. Initial display, unrelated refresh and pointer focus do not trigger a transfer. Fifteen linked policy and source-wiring checks passed. The exact ChatView C# syntax check passed; native WinUI keyboard and DPI acceptance were NOT RUN.

- **Windows BIC-11 / near-window Unicode (`Use UTF-8 proximity for final rendered prompt checks`):** Chat checks UTF-8 byte proximity rather than UTF-16 character count before deciding whether to ask for exact rendered tokens. A multibyte byte-fallback prompt near the limit can be measured and refitted, while a compact tokenizer may admit it unchanged. Short ASCII retains its fast path. The byte heuristic is not treated as exact. One hundred thirty-four focused managed prompt/tokenizer cases passed in an isolated network namespace; the prior behavior failed the two new Unicode cases in the linked suite. Live provider, Windows and real model checks were NOT RUN.

- **Windows BIC-10 / incremental fingerprint (`Bound incremental file fingerprints and preserve the published index on change`):** Each changed or newly indexed file is hashed in cancellable bounded chunks, with the opened length and timestamps cross-checked against the path. A file that grows, is observed changed, or is interrupted cannot publish an incomplete scan; a later stable retry remains incremental. Three focused real temporary SQLite checks passed (size growth, same-length timestamp change and cancellation), preserving the previous symbol and manifest on refusal. Case-only rename behavior is unchanged. Native Windows sharing, 50,000-file indexing and live language-server acceptance were NOT RUN.

- **Windows BIC-04 / Smart Routing fit observation (`Reject stale hardware-fit probes during Smart Routing`):** Capture the monotonic age and ordering before asynchronous estimation. A late or clock-regressed observation cannot renew freshness, and an older probe cannot overwrite or return over a newer completed estimate for the same key, including an unavailable reading. The bounded memo preserves fresh ordering under saturation and the final live loading gate is unchanged. Ninety-eight focused managed timing, routing, candidate and synthetic GPU-tier checks passed. Native AMD/Intel/NVIDIA fit and driver telemetry were NOT RUN.

- **Windows passive media assistant / pre-probe contention (`Retry idle 4B release after bounded pre-probe contention`):** The idle cycle can retry only a busy process gate before an assistant probe. It releases the GPU maintenance lease while waiting, rechecks the original ended job and exact assistant binding/lifecycle, and never repeats the ComfyUI acknowledgement or retries an attempted probe or termination. Replacement, newer work, Gaming, cancellation and retired scope still block. One hundred seventeen focused managed Core timer, coordinator and gate checks passed; the separate extracted manager fixture passed eighty-one linked/inert checks. No native process, GPU or VRAM result was observed. Windows acceptance remains NOT RUN.

- **Windows PRX-AUTO-003 / startup recovery (`Retry exact workflow startup recovery after a busy lease`):** An unavailable host records the bounded exact startup claim identities, revalidates their existing checkpoints and retries lease contention without admitting later claims. It settles abandoned or expired work or parks a valid checkpoint without rerunning search, reads or drafts; STOP remains first and a replacement is not changed. Seventy-four focused source-linked hosted cases passed in a network-isolated process, including restart with a held lease, the released-lease retry, prior parked expiration, replacement and consent regressions. Two new lease cases failed before implementation. Native Windows host/UI, physical Gaming and live integrations were NOT RUN.

- **Windows guided media / standard prompt assistant (`Refuse damaged media assistant files before disrupting Chat`):** Guided setup and runtime distinguish absent input from an occupied invalid or unreadable GGUF. They inspect the preferred file before Chat is released or overlapping ComfyUI starts; an unusable file blocks with guidance, without replacement, a shadow-path fallback or download authority. The runtime retains the local read handle; supported header checks do not certify tensor contents or publisher integrity. Ninety-one focused managed planning and local synthetic-file checks passed with the real embedded catalogue. Native runtime, Windows file sharing, ComfyUI and GPU were NOT RUN.

- **Windows BIC-16 / owned fresh Candidate launch (`Bind fresh Candidate verification and cleanup to its own launch`):** Fresh verification carries the exact binding published by the Core start, including Corporate CPU and Vulkan result messages. Post-load file and health checks cannot publish proof or change the active role for a same-path replacement. Scoped post-verification cleanup takes the earlier binding and retains that process for its checks; it cannot use a replacement PID record. Missing identity refuses rather than claiming cleanup, and pre-receipt startup handling is unchanged. One hundred three focused managed launch, cancellation, proof and source-contract checks passed. No native process was started. Child-loaded bytes, Windows stop/replacement behavior and measured ranking remain NOT RUN.

- **Windows same-chat character references (`Add a second character reference without replacing the active image`):** The existing image viewer offers a contextual Add second reference action for an eligible single saved reference before dependent lineage. It checks both local files and keeps their read handles through a durable checkpoint, refuses duplicates, stale selection and private or Gaming transitions, and leaves the original active. Failure cannot publish a success notice or alter the saved set. Ordinary Chat remains generalist; no rendering, model requests or new fixed Chat button. Three hundred twenty-three linked cases passed, including six inert composed session cases for the success, refusal and rollback paths. Native WinUI, Windows share/rename and actual image/video continuity were NOT RUN.

- **Windows BIC-11 / explicit buffered API cost (`Withhold explicit API cost when a text reply reports zero output`):** A provider report of zero completion tokens contradicts a nonempty reply, including whitespace. PaRuX preserves the reply and the preflight estimate but does not publish that usage as exact or calculate an actual cost. A genuinely empty reply can still report zero. Model identity, pricing, approval and dispatch are unchanged. Sixty-six focused managed in-memory HTTP and parser regressions passed; the previous behavior failed the five new contradictory-count cases. Native Windows and live provider billing were NOT RUN.

- **Windows UAI-06 / browser Internet lifecycle (`Recheck Internet opt-in at developer browser lifecycle boundaries`):** A previously online request cannot reuse a guarded browser, spawn a permissive process or finish guard publication based only on the captured setting. Each boundary requires a new bounded positive status from the running Core; refusal or cancellation uses the existing cleanup. Offline admission does not request wider authority. Twenty-five linked and source-contract checks passed in a network-isolated process; the previous behavior failed seven with the new fixtures. Three C# files parsed cleanly. Native browser, termination, policy revocation and Windows OS egress isolation were NOT RUN.

- **Windows BIC-08 / image OCR indexing (`Refresh indexed image text when the OCR setting changes`):** Extraction and index reuse share the same supported image extensions. On a folder update, a changed OCR setting reindexes unchanged images, and stale image text does not transfer across a digest-matched move to a non-image format. Legacy image text mislabeled as OCR-off is refreshed. Sixty-two focused synthetic managed cases passed, including SQLite search, movement, failure retry and ten OCR lifecycle cases with an inert recognizer. An earlier build without the format fence failed the new move regression. Native Windows OCR, image decoding and WinUI were NOT RUN.

- **Windows BIC-16 / unmeasured Performance routing (`Use observed file footprint when Performance routing lacks speed measurements`):** Among candidates in the existing fit tier, an explicit Performance choice with no usable current throughput now prefers known smaller model files before the existing capability tie-break. Unknown sizes and merely reported residency do not earn that preference. Current measured speed, other routing modes and AUTO authority are unchanged. Eighty-three focused managed Core regressions passed, including sixty-one ranking checks. The previous behavior failed the new historical/unreadable/loaded-evidence case. Native Windows Model Hub, runtime identity and GPU benchmarks were NOT RUN.

- **Windows BIC-15 / private backup rollback copy (`Stream private rollback snapshots before backup restore`):** The existing private ZIP is compressed directly to a bounded owner-only stage. File collision, incomplete stores without explicit override, cancellation and staging failures cannot publish unfinished bytes or authorize restore. The opt-in partial restore fixture checks the manifest and retained conversation store, with the unreadable store omitted and no public export sidecar. A hundred and nineteen scoped managed checks passed on synthetic data; three broader repository-index publication cases require a real JavaScript dependency absent from the isolated runner and are not credited. Native Windows ACL, large backup, old and new Windows restore, and rollback lifecycle were NOT RUN.

- **Windows release readiness / draft evidence alignment (`Align the Windows release draft with its recorded evidence`):** The draft explicitly tracks native BIC-16 model cohort and loaded-identity acceptance. Its latest recorded critical Linux diagnostic is 4,476/5,211 branches (85.89%, historical, below 90%) on `834c899`; the separate older broad-run receipt remains unchanged. Thirty-three dashboard tests passed. The dashboard still reports NOT READY, no frozen candidate, twelve unverified gate categories and zero executed mandatory candidate cases. No validation, signature, release authority or candidate PASS was inferred.

- **Windows BIC-07 / update metadata intake (`Bound release-listing reads before verifying update availability`):** Discovery reads headers first under one bounded deadline, refuses over 2 MiB of metadata without unbounded buffering, and rejects a body whose length contradicts the headers even if its JSON prefix parses. No alternate source, installer authority, envelope trust or destination gate changed. One hundred twenty-one linked synthetic HTTP and verification cases passed; three failed on the previous behavior. Live GitHub, native WinUI, package installation and update lifecycle were NOT RUN.

- **Windows BIC-15 / streamed Standard backup copy (`Stream Standard backup copies into a reviewed new ZIP`):** Standard now selects an ordinary local NTFS/ReFS folder and explicitly confirms a simple new ZIP name. It streams the existing authenticated v2 archive with the same bounded framing/length checks and private staging as Corporate, without archive-sized memory or replacement of an existing name. Corporate keeps its generated name; the archive format and restore path are unchanged. Retired views and invalid or occupied destinations do not publish. Seventy-five linked cases passed, including a real temporary fragmented copy, existing bytes left intact, and cancellation before publication. Native picker, ACL, large backup size and restore were NOT RUN.

- **Windows BIC-16 / alternate-lane Starter exclusion (`Exclude exact non-Standard installed artifacts from new automatic setup`):** Recent publisher tags may veto the automatic Standard recommendation for an unassigned installed file only when the exact immutable provenance, size, digest and recorded file observation agree. Legacy, ambiguous or different-revision evidence does not transfer a tag. Existing assignments, explicit alternate choices and runtime selection are unchanged. Ninety-six linked managed cases passed; the previous behavior failed the exact tag-only outlined case. Native setup, publisher refresh and real inference were NOT RUN.

- **Windows UAI-07 / Core dispatch evidence (`Require signed action dispatches before current Computer Use review`):** A new verifier verdict for a current attempt requires all structurally reconciled action dispatch signatures, not just the signed run summary. Run-only metadata and historical records remain readable, a refusal cannot retry uncertain desktop effects or dispose of a replacement run, and the verifier still receives only the closed receipt projection. One hundred thirty-eight linked checks passed, including independently trusted test keys, missing and invalid action proofs and delayed-verdict replacement. The previous behavior failed two missing-set cases. Native Windows CNG and independent OS effect receipts remain NOT RUN.

- **Windows BIC-11 / MCP zero-output accounting (`Reject zero MCP completion counts after observed output`):** The streaming loop latches generated text, reasoning and tool fragments before any local translation or suppression. A zero completion count then becomes unknown, including in an aggregate after tool dispatch, while separately verified prompt/cache/rates remain. An actually empty round can legitimately report zero. One hundred seven linked in-memory SSE cases passed; the previous behavior failed four new evidence cases. No provider, real tool, runtime or socket was started. Live MCP and non-llama validation were NOT RUN.

- **Windows Playnite / sign-in without the chosen TV (`Keep the live desktop visibility choice after a delayed TV probe`):** A previously approved minimized Desktop action is applied only if the owner still requests minimized start and any captured TV preference remains active and exact. A delayed absence cannot reapply a retired choice. The existing normal window fallback, manual startup and launch authority are unchanged. Thirty-one linked policy, source and inert delayed-probe cases passed. Native Windows sign-in, Playnite and real TV probes were NOT RUN.

- **Windows BIC-16 / verified Starter variant selection (`Rank exact publisher-pinned starter variants before advisory-only files`):** Guided first-model advice verifies exact public publisher pins against the considered listing before applying the existing sizing and quality ladder. An unsupported larger quantization can no longer hide a separately complete, fitting sibling in the same immutable revision. The advisory listing, ambiguity and no-fit safeguards remain; no AUTO, transfer or consent authority changed. Eighty-five focused managed cases passed; the previous behavior failed the new smaller-fitting-verified-variant fixture. Native Model Hub, live discovery, actual downloads and runtime benchmarks were NOT RUN.

- **Windows BIC-08 / exact named document retrieval (`Scope explicitly named document questions before ranking passages`):** Document Mode recognizes one explicit quoted basename and confines exact, lexical and vector candidates to its unique eligible indexed file version inside the chosen enabled sources. Competitors cannot fill the result window first, and a missing, ambiguous or path-like name does not authorize unrelated citations. The filename cue is not treated as an identifier in the question. Thirty-nine linked managed cases passed, including 101 real indexed files, ambiguous source scopes and local synthetic vector evidence. The two equivalent production search regressions failed on the previous build. Native WinUI, Office and installed model inference were NOT RUN.

- **Windows controller mapping / guided D-pad axis (`Retire obsolete buttons when learning a D-pad axis`):** A learned horizontal or vertical axis already drives both directions on its plane, so the wizard retires the obsolete button paths on that plane. It leaves the perpendicular axis and buttons intact; manual mixed mappings and the reverse conversion were not changed. One hundred five linked tests passed; the previous behavior failed two (horizontal and vertical). Native Windows controller, WinUI and Playnite were NOT RUN.

- **Windows BIC-09 / refine a selective code review (`Revise selected code blocks from their confirmation preview`):** The confirmation has an explicit return to selection on the same captured file and diff. Previous decisions are restored by hunk identity, not display position; preview and confirmation are recreated after editing. Only final explicit confirmation reaches the existing fresh task approval, diff, and preimage checks. There is still one apply path and no commit or push. One hundred nine linked cases passed, including a two-block fixture changed to accept only one and source wiring that keeps return out of apply. Two C# files parsed cleanly. Native WinUI, Git transport, external-editor and real apply were NOT RUN.

- **Windows BIC-11 / Ollama unrelayed usage (`Omit Ollama completion counts that include unrelayed tokens`):** Buffered and streaming OpenAI-shaped replies keep independently reported prompt usage but omit eval_count when known audio/rejected-prediction details are positive or uncertain. A later clean frame cannot re-certify the count. Numeric aggregates still participate in consistency checks; text, zero/null and unrelated provider details remain compatible. One hundred fifty-five offline linked wire cases passed, versus one hundred forty-four passes and eleven new failures on the previous behavior. Native Ollama clients, live models, and wider MCP/provider token accounting were NOT RUN.

- **Windows BIC-08 / ordinary Chat keyword-only retrieval (`Honor keyword-only retrieval in ordinary Chat document context`):** An explicit default-workspace Keyword choice now applies to both the positioned document search and a permitted Standard classic fallback, without embedding, managed provider resolution or reranking. Positioned citations, cancellation, default routing and Corporate no-fallback policy are preserved. Forty linked managed cases passed; three new real SQLite fixtures failed on the previous behavior. Native Windows Office, installed ONNX runtimes and desktop Chat were NOT RUN.

- **Windows BIC-13 / atomic comic story text (`Save reviewed comic story text fields as one revision`):** The existing contextual editor in general Chat shows the old and new values of all edited fields. It saves one local revision or none; changing title, narrative and visual continuity does not start generation or edit panels, references or images. The inverse uses the same exact field receipt and previous-draft gate; unmarked or inconsistent multi-field histories still refuse. One hundred ninety-six linked cases passed, including SQLite conversation JSON round-trips, legacy invalid-revision regressions and the single-save rollback source contract. Seven affected C# files parsed cleanly. Native editor, application history transaction and real media were NOT RUN.

- **Windows BIC-08 / ordinary Chat document precedence (`Query positioned document context before starting classic RAG`):** An authoritative positioned result, including a Corporate miss or missing index, no longer starts the unrelated classic provider or scans its database. Standard retains the existing fallback only when the positioned index declines. Scope and search-mode policy are unchanged; cancellation propagates through both ordinary search paths. Thirty-seven linked cases passed against thirty-two with five failures on the previous behavior, including real positioned and classic SQLite files and cancellation during source admission. Native Windows Office, desktop Chat and production-scale timing were NOT RUN.

- **Windows BIC-10 / Rust physical declaration lines (`Index Rust declarations only on physical source lines`):** Saved symbols from freshly projected Rust files exclude examples in nested comments, cooked strings, raw strings, and raw byte strings. Parentheses in doc comments cannot swallow the following declaration. A recognized declaration retains a bounded multi-line signature and its exact first physical line. An incremental real SQLite reindex and unchanged Rust module topology were exercised. Sixty-three linked checks passed; the previous production index failed the five new cases. Unchanged old indexes require an explicit rebuild. Native LSP, WinUI and the 50,000-file Windows benchmark were NOT RUN.

- **Windows BIC-16 / saved scoped Chat file identity (`Keep scoped Chat model choices tied to their installed bytes`):** New Force and Prefer saves hold the existing verified managed-file read lease while persisting its exact SHA-256 and size. The saved scope and backup mirror carry that pin, not a local path. Corrected or replaced bytes at the same publisher location require a new explicit review; an unverifiable pinned identity does not go through Prefer fallback. Legacy choices remain readable without inventing evidence. One hundred eleven linked managed cases passed, including twelve new cases: persisted restore, malformed pin, legacy routing, and same-revision reissued synthetic bytes. The two matching-control routes stopped at the existing Gaming gate; no runtime or benchmark was started. Native Model Routing UI, desktop-owner HTTP workflow, live model load, and physical benchmarks were NOT RUN. No promotion or AUTO authority changed.

- **Windows controller mapping / digital D-pad relearn (`Replace stale button bindings when relearning a D-pad direction`):** Relearning a direction removes its stale aliases and keeps the new raw key through clone and persisted editor profiles. The one-target-per-physical-button rule and unrelated directions are unchanged; a hat still replaces the complete D-pad. One hundred three focused model, mapper, and persisted profile cases passed; the previous behavior failed five. Physical controllers, native WinUI, and Playnite were NOT RUN.

- **Windows Corporate Portable / Chat model continuity (`Keep an explicitly selected Chat model when its Corporate library moves`):** New explicit managed Chat GGUF assignments follow the same model library after a complete move, not an old drive or a same-named model in a different library. The separate library marker is not part of app config backup. An unavailable pin remains a user choice and does not authorize an automatic substitute. Existing absolute assignments remain unchanged and require explicit reselection before moving. Ninety-nine managed cases passed, including a real temporary directory move, config-only restore, and rejection of changed or linked files. Native Portable relocation, Windows file sharing, and CPU/Vulkan inference were NOT RUN.

- **Windows BIC-13 / delayed local narration (`Delay a saved storyboard narration from normal Chat`):** An explicit bilingual request shifts the exact current scene's narration by adding complete silent frames, preserving every old PCM byte and the old WAV. The same-scene replacement re-witnesses its source; Incognito, attachment/skill conflict, stale selection and Gaming fail closed. No renderer or voice provider starts. One hundred twenty-three linked local audio, storyboard and source checks passed, and five C# files parsed cleanly. Native playback, persisted WinUI reopening and live montage were NOT RUN.

- **Windows BIC-16 / displayed Setup handoff (`Keep the displayed Setup model handoff tied to current evidence`):** Only the visible current Standard candidate with matching fit, licence and fresh publisher proof can prefill Model Hub. A changed or expired action repaints and does not send a repository; local assignment and neutral browse stay separate. Two hundred thirty-four linked managed cases passed. One literal Windows-path test was NOT RUN in the applicable managed lane after reproducing the same Linux-only failure on the exact parent. Five affected C# files parsed cleanly. Native WinUI, live publisher and model downloads were NOT RUN.

- **Windows Playnite Console / power request ordering (`Settle Console power cleanup before another Playnite handoff`):** Exit waits for the apply of the exact admitted Desktop handoff before sending its bounded restore. Pending power and Game Bar requests complete before local handoff admission is released. Unconfirmed effects are not success or a retry. Seven focused linked/inert transport and watcher checks passed; the previous behavior failed five. Three affected C# files parsed cleanly. Native Playnite, real requests and Windows power state were NOT RUN.

- **Windows PRX-AUTO / unsaved draft continuity (`Keep and resume one unsent workflow draft in the same session`):** New and Revise can explicitly pause one unsent draft in the same in-memory workspace. Raw text and ordered dependency lists are copied without applying save validation; resuming still requires the exact displayed version and attested Core. Other drafts cannot replace it, discard is explicit, and once Save was dispatched it cannot be kept or retried here. Forty-eight linked workflow, ownership and editor checks passed, and three C# sources parsed cleanly. Native WinUI and live Core authoring were NOT RUN.

- **Windows BIC-15 / streamed Corporate backup export (`Stream verified Corporate backup exports to a private copy`):** Core v2 produces the same compatible archive with one validated execution-profile sidecar in the initial ZIP pass. Only the exact private, length-bounded spool is returned. Corporate Desktop admits a complete response into its own private stage, checks framing and length and never replaces an existing copy. Standard Desktop and pre-restore safety-snapshot buffering remain separate. Sixty-one linked checks passed, including a real temporary SQLite export, fragmented downloads, maximum ZIP comment, oversize/truncation refusal and no partial publication. Thirteen C# files parsed cleanly. Native Windows picker/ACL, large export, restore and rollback were NOT RUN.

- **Windows BIC-13 / individual GLB material (`Recolor one GLB part without changing shared material users`):** Selecting a distinct GLB primitive no longer refuses a shared opaque factor-only material. The copy appends one material and changes one exact reference; other visible and inactive uses, geometry and binary bytes are verified unchanged. Instanced meshes, textures and unsupported material meanings still refuse. Eighty-seven linked GLB checks passed; the previous material implementation failed three shared-material cases. Four affected C# files parsed cleanly. Native visual review, saving, slicing and printing were NOT RUN.

- **Windows BIC-15 / streamed backup restore (`Stream the selected Desktop backup into the guarded v2 restore`):** Desktop keeps one reviewed file handle, in bounded chunks with the shared 64-bit length limit. A new copy requires the existing explicit retry confirmation; it never reopens by path. V2 inspects and rewinds only the guard's validated spool, on the protected Corporate scratch volume when applicable. Sixty-six isolated upload, guard, profile and receipt checks passed, including a sparse file above the byte-array ceiling without transferring it in full. Eight C# sources parsed cleanly. Native file sharing, WinUI, actual Windows restore/rollback and large backup export were NOT RUN.

- **Windows controller mapping / independent stick-up (`Learn each controller stick's vertical direction independently`):** Each guided vertical motion updates only its own stick. Skipping one leaves that setting unchanged; opposite raw polarities both produce the correct Up report. One hundred five linked tests, including the extracted actual editor setter and source wiring, passed; the previous view failed five cases. Three affected C# files parsed cleanly. Physical controllers, native WinUI and Playnite were NOT RUN.

- **Windows BIC-16 / Advanced measured manual handoff (`Offer exact manual Chat review for a measured shortlist leader`):** Only a valid unique policy-qualified historical leader can open the exact existing manual Chat confirmation. The compared peers, publisher pins, job observations and current local Core remain bound to the review; a stale selection or changed comparison cannot hand off. No AUTO authority, recommendation, runtime launch or Performance change. Two hundred thirty linked discovery cases passed, including six new leader/cohort cases; all three affected C# files parsed cleanly. Native dialog, Core transport and real model runs were NOT RUN.

- **Windows controller mapping / reversed triggers (`Preserve learned polarity for reversed controller triggers`):** Guided calibration retains negative-going pressure independently for each exact side and axis. Signed and zero-rest ranges map correctly through the existing report; loading, cloning and saving retain the setting, and digital remapping clears it. Ninety-six linked raw-input, report, preset and store checks passed; the previous mapper failed four new cases. Four affected C# files parsed cleanly. Native WinUI, physical controller and Playnite were NOT RUN.

- **Windows BIC-13 / prior scene clip (`Preview the last storyboard scene revision from normal Chat`):** An explicit bilingual Chat request can inspect the exact local clip recorded before the last prompt edit of that numbered scene. The same saved activation and prior revision, bounded historical receipts, exact digest and current visit are required. No story change, generation, export or fixed control. Eighty-one isolated linked storyboard and media-policy checks passed, and four affected C# files parsed cleanly. Actual Windows playback, current rendering and character continuity were NOT RUN.

- **Windows BIC-08 / warning on a reused projection (`Carry Documents warnings with the reused indexed projection`):** A completed update reconstructs extraction warnings from the exact reused stored projection, not an earlier scan. Unchanged, same-digest and positive rename keep known warnings; a replacement or excluded path does not inherit them. The canonical legacy PDF note can recover its page count; an unrecorded old truncation remains unknown. Seventy isolated managed index/PDF checks passed; the exact previous implementation failed three new cases. Native WinUI, live OCR and Windows acceptance were NOT RUN.

- **Windows BIC-08 / durable folder diagnostics (`Preserve Documents diagnostics across interrupted folder updates`):** A cancelled or failed update keeps the prior diagnostic snapshot. Successful traversals replace only their own source's rows in one SQLite transaction. Existing document checkpoints remain independent. Sixty-four isolated managed PDF/index checks passed, including cancellation, injected SQLite-full and a real SQLite trigger refusing a replacement insert. No claim is made about warnings on unchanged reused projections, native WinUI, device interruption or Windows disk exhaustion (NOT RUN).

- **Windows Corporate / fresh CPU fallback:** After Vulkan fails and stops, a later RAM shortfall for the implicit package starter may admit one smaller SHA-pinned bundled model through the same CPU planner. Recheck RAM after verification; unknown RAM, explicit choices and failed readiness are not presented as a running fallback. Ninety-four managed checks passed; the previous server failed two new cases. Native Windows, real Vulkan, model processes and a clean Corporate PC were NOT RUN.

- **Windows BIC-13 / attached audio lifetime:** The ordinary Chat row opens one owned local audio player only after explicit Play. Hiding Chat, removing the row, switching chats or entering Gaming retires it without touching video, narration or shared read-aloud. Eight inert lifetime scenarios with a synthetic WAV and two linked source checks passed. The old row kept its source attached when hidden. Native WinUI, decoder and audible playback were NOT RUN.

- **Windows local validation / shared slot:** The integrated wrapper now holds the existing throttled slot for preparation and post-child work. The child independently acquires the same slot, and the wrapper checks the exact invocation before using its results. Three PowerShell fixture bundles passed; the old wrapper failed the new phase-order condition. Forced orphaned children and unrelated jobs are outside this guard. Native tests and hardware were NOT RUN.

- **Windows PRX-AUTO / draft Core ownership:** The displayed history is paired with its exact Core, and the existing Save and follow-up read use only that peer. A replacement cannot inherit an existing draft; uncertain submissions retain their exact text, not a retry. Sixty-two linked workflow/SQLite checks and eight extracted-client checks passed. The previous sender used a replacement bootstrap in the inert comparison. Native WinUI, OS peer attestation and full Core startup were NOT RUN.

- **Windows BIC-08 / all-enabled Documents search:** Enabled source changes detected during an in-flight search retire its returned hits without keeping a registry lock through retrieval. The existing active visit shows the explicit retry message; no automatic fallback or retry. Seventeen linked tests and three mapped HTTP checks passed. The previous endpoint returned a revoked synthetic excerpt in the same fixture. Native WinUI, real reranker and full Core startup were NOT RUN.

- **Windows PRX-AUTO / editor save ownership:** Leaving a draft editor retires its Save and receipt, without treating an in-flight cancellation as server rollback. Its exact submitted text stays available and no retry is sent; old editor visits cannot publish history or status. Seven extracted handler checks and thirty-four linked workflow and SQLite regression checks passed; the previous handler failed four cases. Native WinUI, actual Core dispatch and replacement-peer ownership were NOT RUN.

- **Windows BIC-13 / GLB review visibility:** Hiding the cached Chat view retires its exact GLB picker and preview ownership, including the save path. A late old picker or dialog cannot affect a new visit. Nine extracted lifetime scenarios and five linked wiring checks passed; the previous method failed five scenarios. Native WinUI, picker, rendering and saving were NOT RUN.

- **Windows Playnite / optional sign-in launch:** The independent Start Playnite with PaRuX hook now carries its saved startup choice through Core discovery to the final permitted start or focus. A retired opt-in or detected Gaming/cancellation does not dispatch. Manual, TV and controller behavior remain unchanged. Sixty-four focused linked checks passed; the previous behavior failed eleven new cases. Native Windows sign-in, Playnite and full Core HTTP were NOT RUN.

- **Windows BIC-16 / exact manual GGUF review:** The ordinary desktop manual chooser uses an attested owner-only review and one-use Start. Current anonymous public metadata must match its exact roster, revision and licence within bounded read and approval windows. A changed, expired or retired review cannot fall back or borrow a new Internet grant. Existing guided, Corporate and legacy initial paths remain separate. Ninety-seven scoped checks passed across service, mapped HTTP, presentation, client wire and prior guided/legacy rules. Native Windows, real publisher, peer attestation and full Core startup were NOT RUN.

- **Windows BIC-09 / exact recovery review:** Restore and Keep now compare the exact reviewed file, digest, per-file verdict and directory roster under the project lease. A changed assessment does not write or discard anything. Fifty-three linked checks passed; the previous implementation failed three new cases. Native WinUI and concurrent external-editor acceptance were NOT RUN.

- **Windows BIC-16 / Internet grant of guided GGUF jobs:** The owner-reviewed plan carries its original grant through transfer and create-only placement. Gaming recovery retains the same current exact job; a retired or permanently failed job needs a new review, which may reuse verified partial bytes. Twenty-six service cases, three isolated mapped HTTP checks and fifty-seven linked presentation checks passed. The previous Core did not stop the held test response after Internet Off and On. Native Windows, real publisher, full Core startup and generic Resume over HTTP were NOT RUN.

- **Windows BIC-11 / optional token measurement fallback:** Prompt preparation uses one two-second optional network window and at most four actual probes across preparations. Cache hits and timely counts are retained, later counts remain estimates, and late provider work retains its slot until it exits without updating the cache. The final rendered-payload lane and caller cancellation remain independent. Seventy-nine linked offline checks passed; the exact parent failed the new deadline scenario. Windows, actual MCP/non-llama providers and latency benchmarks were NOT RUN.

- **Windows BIC-13 / text-only storyboard scene order:** Existing English and Italian swap and undo commands now use Normal Chat's durable saved-board projection. The exact active scope and predecessor are required; text, identity and revisions remain intact. Three hundred eighteen linked checks passed, including wrong still/motion prompt regression checks; the exact parent with aligned fixtures failed seven new cases. Native WinUI and in-app saved-history checks were NOT RUN.

- **Windows BIC-07 / unsigned candidate build overlap:** The opt-in MSI and Corporate builders refuse overlapping guarded launches before checking shared outputs; the first builder holds the guard through its receipt. Five PowerShell scope and process checks and the pre-signing receipt regression passed. The previous scripts lack the guard. Native Windows packaging, signing and MSI lifecycle were NOT RUN.

- **Windows BIC-13 / frame and clip cancellation:** The existing review lifetime can request cancellation while a local codec opens, decodes, reads pixels, renders or writes PNG data. Each stage still awaits its original native operation and retains streams until it returns, without claiming native completion or presenting late results. Twenty focused cancellation and source-wiring checks passed; the old setup missed three expectations. Native WinUI and codecs were NOT RUN.

- **Windows Corporate / managed transfer audit:** Eleven existing transfer, publisher-credential or bandwidth mutations now record their fixed HTTP outcomes. The audit never reads request/response data or records publisher names, file paths, job IDs or credentials. Read-only routes and authorization are unchanged. Thirty-four middleware and regression checks passed; the previous map missed eleven event cases. Full mapped-route and native Corporate validation were NOT RUN.

- **Windows BIC-08 / missing-document reconciliation:** Classic and managed RAG use one transaction for a complete inventory's missing documents and dependent rows. Cancellation, managed Gaming retirement or a write failure detected before commit rolls back only that sweep. Source registration is checked in the same transaction, and vector acceleration is invalidated after commit. Twenty-one SQLite and folder-contract tests passed; the old code failed six expectations. Native indexing was NOT RUN.

- **Windows game saves / post-move verification:** Restore checks the observed local destination and its exact expected size, reads only that size through the regular-file verifier, and observes metadata again before reporting success. A changed save returns a partial result and retains the safety archive without attempting automatic rollback. Forty-six linked backup and restore checks passed, one new failure reproduced on the parent. Native Windows and real saves were NOT RUN.

- **Windows PRX-AUTO / history refresh:** A replaced, hidden or unloaded visit retires its exact history read; a 30-second deadline clears loading without replacing the previous list. The separate active-run review still retires as before. No workflow dispatch, write, retry or host change. Fourteen history and receipt-wiring checks passed; the old code failed seven new cases. Native WinUI and Core were NOT RUN.

- **Windows BIC-10 / full semantic rebuild:** Full rebuilds now verify manifest digests before projecting bytes even without optional parsers. Changed sources leave the existing incomplete state instead of claiming mismatched graph data. A forced rebuild or incomplete retry rehashes same-metadata entries; the existing destructive full-rebuild semantics are not transactional. Twelve linked Roslyn and temporary SQLite cases passed; the old code failed five. Native LSP and the Windows 50,000-file benchmark were NOT RUN.

- **Windows BIC-13 / explicit STL wording:** Exact English and Italian prompts for the dimensioned cable clip and tilted phone stand use the existing model-free templates. Four generated meshes match their canonical STL bytes; subsequent height revisions keep X/Y, retain a flat Z=0 base and meet the requested height. Fifty-five focused routing, geometry and validation checks passed; the parent failed six new cases. Native Chat, slicing and printing were NOT RUN.

- **Windows controller setup / independent inventories:** Both existing checks report XInput slots and the exact filtered raw list without combining counts. Unknown or partial evidence does not establish absence; stale reads cannot publish after another check or unload, and guided next steps require the exact unambiguous selection. Thirteen linked policy and wiring checks plus seven extracted setup scenarios passed. The FlaUI assertion was updated but Windows, physical controller and Playnite were NOT RUN.

- **Windows BIC-16 / final GGUF review:** The existing exact single- or multi-file plan separates a capacity estimate from the dated AMD/Intel Vulkan observation for its full size. Fresh zero headroom remains distinct; stale or unbound evidence adds no observation. No new query, consent, transfer, admission or AUTO change. Eighty-four linked checks passed; the parent did not support thirteen new expectations. Native Model Hub, live GPU and inference were NOT RUN.

- **Windows BIC-13 / interrupted Create Video:** The existing cancellation POST gets a two-second client deadline and does not read an unused body. The separate same-visit, same-Core review still does not infer a stopped job or retry, recover or generate media. Twenty-eight linked, inert HTTP and source-wiring checks passed; three reproduced the previous behavior on the parent. Native IPC, WinUI and rendering were NOT RUN.

- **Windows Playnite / Launcher preference save:** Six Launcher preference controls wait through one exact compare-and-save and fresh readback. A failed readback cannot reopen the controls, even after a delayed TV repaint. Twenty-five linked and extracted checks passed; the old Launcher reproduced overlapping writes, and the intermediate patch reproduced the delayed repaint. Native WinUI, Playnite, controller and TV startup were NOT RUN.

- **Windows BIC-09 / copy the selected snapshot block:** The existing finding dialog can copy one full escaped block with context, only at the selected original ordinal among current matches. Clipboard history and roaming are disabled without ordinary fallback. Twelve linked selection and copy cases passed (seven passed and five unsupported cases on the parent). Native WinUI, clipboard and actual editor interaction were NOT RUN.

- **Windows BIC-13 / text-only storyboard field editing:** Normal Chat accepts existing English and Italian commands for the title, still description or motion of an exact numbered or uniquely named scene. It preserves the other text and scene identities, uses the same durable history review, and starts no media. One hundred sixteen linked parser, projection and history-contract checks passed; ten new cases reproduced refusals on the parent. Native WinUI, an actual Desktop store and rendering were NOT RUN.

- **Windows BIC-16 / exact suggestion review:** Maintenance stores publisher file, revision, size, SHA-256 and observation. Model Hub shows one exact file before consent and posts only its pin to the same attested Core. Changed or legacy rows cannot substitute a different variant; refused and already verified receipts are distinct. Ninety linked presenter, wire and ranking checks passed, and the parent reproduced the replacement variant through a fresh repository search. Native WinUI, live publisher, Core transport and actual download were NOT RUN.

- **Windows PRX-AUTO / draft input priority:** The editor can undo one input removal at its original position, leaving other draft edits intact. It refuses a replaced card or changed consumer inputs and cannot restore malformed legacy dependencies. Eighty-five linked behavior and wiring checks passed; the old checkbox sequence independently reproduced the reordered inputs. Native WinUI and Core were NOT RUN.

- **Windows BIC-08 / XLSM in classic RAG:** The folder scan accepts macro-enabled OOXML through the same data-only visible worksheet, row and column policy as XLSX. Older unverified cache projections remain unreadable until rescan and the training allowlist is unchanged. Fourteen linked synthetic workbook and temporary SQLite checks passed; five prior failures reproduced on the parent. Native Office, WinUI and the full RagStore integration suite were NOT RUN.

- **Windows BIC-13 / text-only storyboard duplication:** Normal Chat duplicates a scene at the end or before the exact selected ordinal, in English and Italian. Only saved scene text is copied, under a fresh identity and the existing owned history transaction. One hundred six linked policy, projection and history-shape scenarios passed (101 passed and five failed on the parent). Native WinUI, an actual Desktop store, reference continuity and rendering were NOT RUN.

- **Windows BIC-16 / hardware-fit suggestions:** A fresh maintenance cohort no longer lets individual split GGUF files or candidates without confirmed public access and review-free terms occupy the bounded suggestion list. Manual Discover, past reports and AUTO are unchanged. Twenty-eight linked ranking checks passed (21 passed and seven failed on the exact parent). Live publisher and Windows measurements were NOT RUN.

- **Windows Incognito / failed continuation:** Private HTTP rejections now use localized status-only guidance without reading the body, and private Continue or Resume never logs its exception details. Ordinary refusal diagnostics remain unchanged. Fourteen retained and new source contracts plus eleven extracted transport and continuation scenarios passed; the parent failed two contracts and seven transport, localization, or logging scenarios. Native Windows, real Core and paired devices were NOT RUN.

- **Windows Playnite / manual Console focus:** A bounded deferred foreground retry is retired with its exact handoff, including while enumerating windows or after the focus permission call. Seven extracted scenarios and four retained source contracts passed. Native Playnite, Windows focus and controller were NOT RUN; automatic TV was unchanged.

- **Windows BIC-11 / MCP cache aliases:** Case aliases in prompt cache details or counts now retire cache evidence only, including its timing fallback. Valid zero and nonzero canonical counts, reply text and independent measurements remain intact. Eighty linked inert streaming cases passed (76 passed and four falsely credited cache on the parent). Windows and real providers were NOT RUN.

- **Windows BIC-13 / ordinary MP4 source admission:** Picked and attached video use the existing ancestor-first metadata policy before source open and recheck before preview and edit decoders. One hundred eight linked policy and wiring cases passed. This does not certify local residency, Windows storage providers, codec playback or export; native checks were NOT RUN.

- **Windows BIC-04 / GPU sample age:** The two-second ceiling now includes capture elapsed time. Expired or invalid monotonic samples cannot publish or reappear through the nonblocking guard. Twelve linked tests passed (six passed and six failed on the parent with new cases). Native Windows and real GPU probes were NOT RUN.

- **Windows BIC-03 / independent-stack runtime evidence:** Shared or ambiguous completion targets can no longer pass the mandatory runtime gate. Exact cell metrics are preserved as diagnostics; different URLs do not establish which process or hardware served them. One hundred forty-two extracted PowerShell checks passed, with four false runtime wins reproduced on the parent. Live runtimes and Windows were NOT RUN.

- **Windows BIC-09 / crash recovery ownership:** Restoring or discarding an intact recovery no longer deletes unbound neighboring project files by name. Exact original recovery, journal retirement and recorded empty-directory pruning are unchanged. Sixty-five linked synthetic filesystem tests passed (63 passed and two reproduced the deletion on the parent). Native editor, Git and Windows process-death tests were NOT RUN.

- **Windows BIC-07 / deferred pre-signing input:** Inventory rejects offline or recall-marked metadata before opening a plan or artifact and rechecks during receipt validation. Twenty-nine Python tests passed, including fifteen metadata-only subcases that fail on the parent. Native storage, production artifacts and signing were NOT RUN.

- **Windows Corporate / pre-restore safety snapshot:** Each attempt now stages exclusively and publishes a new archive without replacing a previous one. Corporate checks ordinary directory metadata before preparation and publication; this is not a native identity lease. Six synthetic filesystem cases passed, including concurrent attempts, cancellation and private Unix mode. Native Windows ACL and real restore were NOT RUN.

- **Windows BIC-10 / Rust module lexical ownership:** A bounded scanner prevents the one-line Rust module heuristic from accepting text inside nested comments and multiline literals. The Rust topology refresh repairs stale inferred edges with file, symbol and manual relations intact. Thirty-seven linked SQLite and language cases passed. Cargo, native LSP and Windows were NOT RUN.

- **Windows BIC-16 / performance stream evidence:** The sample now rejects buffered or legacy assistant output inside streaming choices and incompatible declared envelope types. Existing valid captures, allowed null placeholders and normal Chat are unchanged. One hundred fifty-three linked capture/reader cases passed (149 passed and four failed on the parent with the new cases). Native Windows and real runtime were NOT RUN.

- **Windows BIC-08 / archived OpenDocument cache:** Older v9–v14 archive projections with an exact typed OpenDocument terminal member are withheld until a successful rescan. Other archives and v14 Word-only rows stay eligible; source files and older cache rows are not changed on a failed rescan. Fifteen linked temporary SQLite checks passed (six passed and nine failed on the parent with the new cases). The repository end-to-end fixture, Windows and real archives were NOT RUN.

- **Windows PRX-AUTO / legacy queue review:** A retired review cannot queue after its dialog returns or publish a late legacy result on a fresh visit. One valid confirmation still queues once; sent requests are not cancelled or replayed. Twenty-seven linked contracts and extracted inert workflow cases passed. Native WinUI and Core were NOT RUN.

- **Windows BIC-08 / standalone OpenDocument cache:** Older standalone projections are withheld without deletion. An ordinary rescan can refresh the exact source; a failed rescan leaves the previous rows hidden. Nine linked policy checks ran against actual temporary SQLite (4 passed and five failed on the parent with the new cases). The repository end-to-end fixture, Windows, and real sources were NOT RUN. Older archived copies require a separate rebuild.

- **Windows Incognito / composer binding:** Normal Chat replaces previous editor state and any private undo before publishing the new visit. Draft saves and workspace restore also require the exact visit, even after returning to the same conversation. Twenty-one linked tests and five extracted transitions passed with inert UI. Native WinUI and physical phone–PC tests were NOT RUN.

- **Windows BIC-05 / buffered Ollama proposals:** A native buffered Chat success can only return exact functions offered in that request; a mismatched batch is refused without publishing its assistant message. Two hundred eighty-eight linked offline checks passed, including an inert ASP.NET request flow; three wire cases failed on the parent. Native SDK clients and Windows were NOT RUN.

- **Windows BIC-08 / OpenDocument root integrity:** A new OpenDocument read refuses duplicate or case-ambiguous root content before producing text or citations. A nested embedded leaf cannot replace the root. Twenty-three linked synthetic tests passed (20 passed and three failed on the parent with the new cases). Unchanged legacy indexed copies require an explicit rebuild; Windows and real workspaces were NOT RUN.

- **Windows BIC-13 / STL completion notice:** An ordinary saved STL copy describes the captured edit, including exact or relative height, restore and placed-bore operations. Unknown or invalid wording cannot claim geometry was verified. Twelve linked bilingual and source checks passed; the new wiring check failed on the parent. Native WinUI, slicer and printing were NOT RUN.

- **Windows BIC-13 / STL review lifetime:** Hiding cached Chat immediately revokes the exact visible STL review and its unsent dialog. A later return does not revive it; GLB and already dispatched work are unchanged. Two linked contracts and seven extracted scope scenarios passed. Native WinUI, slicer and printing were NOT RUN.

- **Windows BIC-13 / paged media catalogue:** The provider and refresh service no longer accept a first-page validator as proof for later pages. Conditional caching remains available for single-page searches. Forty-one linked offline tests passed (37 passed and four failed on the parent with the new cases). Live publisher and native Windows were NOT RUN; download and consent are unchanged.

- **Windows prerequisites / SDK inventory:** A bounded `global.json` must supply the supported typed stable pin before local file metadata counts as compatible. The isolated PowerShell projection passed, including eleven negative pin fixtures (ten false positives on the parent). The real Windows resolver and native acceptance were NOT RUN.

- **Windows BIC-11 / explicit provider cost audit:** A different or invalid reported model or ambiguous accounting no longer supplies actual cost or counts for the granted model. Valid reply text and the approved estimate survive; compatible omission is unchanged. One hundred forty linked inert-HTTP checks passed (128 passed and twelve failed on the parent with the new cases). Live providers and Windows were NOT RUN.

- **Windows BIC-13 / saved narration lifetime:** Leaving the cached Chat stops an active saved narration or cancels its pending WAV read. A quick return cannot resume it; ordinary reply read-aloud is unchanged. Thirty-nine linked tests and six extracted-handler scenarios passed; the new contract failed on the parent. Native WinUI and playback were NOT RUN.

- **Windows BIC-16 / discovery availability:** An empty-looking cohort no longer counts failed or unusable repository details as observed absence. Explicitly gated or valid empty details remain empty; independently admitted candidates keep their cohort labels. Twenty-eight linked offline tests passed (22 passed and six failed on the parent with the new cases). Live publisher and Windows Model Hub were NOT RUN; AUTO and downloads are unchanged.

- **Windows BIC-10 / full JVM topology:** Reuse one lazy leaf map for exact Java and Kotlin imports during a full topology pass, preserving ambiguity and existing incremental reads. Sixty-three linked SQLite/resolver tests passed. A 1,005-path fixture confirmed one enumeration, not a timing result. Native 50,000-file Windows and LSP acceptance were NOT RUN.

- **Windows BIC-13 / image-copy acceptance:** Added an isolated ordinary Chat FlaUI test for the original comparison, reviewed 90-degree rotation, one generated copy and independent decoded alpha/color checks. The synthetic fixture and portable expected transform were verified; native Windows, WIC and FlaUI were NOT RUN. Run this case separately on interactive Windows x64 when authorized.

- **Windows Corporate / backup ACL test preparation:** The focused local validation now selects the synthetic backup-copy cases. On Windows the success fixture inspects the actual published ZIP's protected access list without emitting account identifiers. Eleven portable linked tests and the static architecture/filter checks passed; Windows ACL and Corporate clean-PC acceptance were NOT RUN.

- **Windows BIC-13 / Create speech timing:** The saved speech review shows bounded one-second PCM peak intervals from the existing validated write, with no playback, re-open or new save. Twenty-three linked writer and ownership checks passed. Both new Speech and interrupted-Video helpers are explicitly linked in the existing Server test project. Native WinUI, audio playback and the real voice runtime were NOT RUN.

- **Windows PRX-AUTO-001/004 / whole-draft input preview:** Test placeholder substitution across all current draft steps before saving; the review shows counts or the first blocking step without storing the sample or running the workflow. Forty linked preflight and regression checks passed. Native WinUI and real save/run were NOT RUN.

- **Windows BIC-10 / Rust module topology:** The existing index no longer decides between competing module files in the same search tier. Addition/removal updates untouched importers, while migrated indexes preserve identities and manual links. Sixty-one linked SQLite checks passed, with four new failures reproduced on the preceding implementation. Native Windows, LSP and Cargo behavior were NOT RUN.

- **Windows BIC-13 / interrupted Create video:** Check one already accepted job on its original Core using metadata only. Stopping observation no longer claims the Core confirmed cancellation; no new render, video retrieval or save is initiated by the review. Twelve linked cases and source parses passed. Native WinUI, IPC, render and restart were NOT RUN.

- **Windows BIC-16 / saved offer pages:** All exact admitted saved offers can now be reached in read-only pages, without a new HTTP request or download/install authority. The old snapshot cannot be paged after Core or view replacement. Thirty linked tests and three source parses passed. Native keyboard, WinUI and live Core were NOT RUN.

- **Windows controller / raw pass-through:** If saving a raw mapping fails, its control returns to the last confirmed value and a retired row cannot write. Two repository contracts and five extracted event scenarios passed. Native settings, controller forwarding and Playnite were NOT RUN.

- **Windows BIC-15 / owner preflight:** The existing egress guide no longer suggests broad capture or changing machine filters. It points to the no-capture checklist and explains the private bounded aggregate assessor. Five plan-only PowerShell checks passed. No packet capture, elevation or firewall change was performed.

- **Windows Corporate / backup export:** Choose an ordinary local folder before preparing a new backup ZIP. A restricted staging file and non-replacing publication avoid overwriting an earlier backup; leaving the view retires the export. Thirty-one linked temporary-filesystem and inert-transport checks passed. Native picker, Windows ACL, external sync behavior and restore were NOT RUN.

- **Windows BIC-13 / STL height continuity evidence:** A read-only checker verifies the exact pre-edit synthetic STL and compares all ordered XY and scaled Z vertices on the raised copy. Six Python fixtures passed; a managed 5,496-triangle stand fixture preserved XY and rose 2.25 mm with maximum deviation under 0.001 mm. Bore diameter, topology, native Chat, slicer and printing were NOT RUN by this checker.

- **Windows BIC-04 / Diagnostics refresh:** Hidden settings no longer read Diagnostics, and timer/manual reads share one cancellable slot. Retired results do not publish on reopen; Agents keeps its existing cadence. Three repository contracts and three extracted inert scenarios passed. Native WinUI, GPU timing and physical driver tests were NOT RUN.

- **Windows BIC-08 / returned document excerpts:** Previous and Next move only among visible excerpts from the exact selected returned file/version, without a new search, clipboard use or file open. The 67 linked checks passed. Native WinUI, keyboard, live RAG and Office were NOT RUN.

- **Windows BIC-16 / stale Trending status:** An owner may check an already accepted evaluation after its discovery review expires, on the same attested Core with the exact receipt. A stale completion is visible but closes the batch without counting or triggering another action. The 282 linked checks and three source parses passed. Native WinUI, live evaluation and promotion were NOT RUN; AUTO authority is unchanged.

- **Windows BIC-06 / Discover transfer focus:** A still-owned focused action in Discover hands off to its surviving card control or the existing search before being removed. No transfer or authorization is changed. Twenty-six linked layout and inert-control tests passed. Native WinUI, accessibility devices, DPI and downloads were NOT RUN.

- **Windows BIC-13 / narration timing:** The existing receipt-bound check now reports exact PCM timing before and after the first/last nonzero frames, alongside peak. No audio is played, mixed or saved. The full linked set passed all 136 checks, including the updated existing shared trim/copy lifetime assertion. Native WinUI and audio/video fit were NOT RUN.

- **Windows PRX-AUTO-003 / watch an exact run:** An owner may briefly watch one already reviewed run using the existing owner-bound read, at most five reads in 20 seconds. Cancel Watch never stops research, and explicit Stop retires the watch before dispatch. The 75 linked checks and four parses passed. Native WinUI, loopback scheduling, Gaming and physical recovery were NOT RUN.

- **Windows BIC-09 / exact finding path:** Review findings for one exact reported path without opening a file or changing Apply. Existing filters remain in effect, and a vanished path's group stays empty instead of broadening. The 250 linked and extracted inert-handler checks passed. Native WinUI, VS Code and real Apply were NOT RUN.

- **Windows BIC-13 / image color balance:** The normal Chat image editor adds reversible warm/cool settings while preserving alpha, the original and explicit reviewed-copy save. Grayscale and zero saturation suppress warmth without losing the draft setting. Seventy-five linked synthetic pixel and approval checks passed. Native WIC, WinUI and actual save were NOT RUN.

- **Windows BIC-13 / STL gap profile:** Compare two selected heights and their midpoint on the same inspected original and measurement axis. The 109 linked geometry checks include an ordinary cable clip and two off-center bores; the original is unchanged. Native WinUI, slicer and physical printing were NOT RUN; sampled sections are not proof of fit or continuity.

- **Windows BIC-10 / JVM imports:** The Java/Kotlin topology refresh removes false explicit import links originating inside comments and multiline strings without changing file/symbol IDs or manual relationships. The expanded linked suite passed all 45 cases including SQLite regressions and the now-exact existing C# qualified indexer assertion. Native compiler/LSP and 50,000-file benchmarks were NOT RUN.

- **Windows BIC-03 / inference pairing report:** Separate warmup and measurement explanations distinguish why exact benchmark samples could not be paired without exposing raw provider data or changing winner gates. The 137 inert PowerShell checks passed. Physical GPU, real providers and model-quality equivalence were NOT RUN.

- **Windows UAI-07 / explicit action signatures:** Normal Chat displays the existing verified run summary without automatically verifying each stored action signature. Explicit review checks the exact set and reports the verified attempt count without claiming OS effects. The 150 linked checks include managed P-256 signature checks and SQLite archive regressions. Native Windows CNG, WinUI and independent effects proof were NOT RUN.

- **Windows Playnite / startup settings:** A failed write of either existing Console or TV-present startup preference restores that specific previous setting and control instead of leaving an unsaved preference armed. The 39 linked settings and inert-control checks passed. Native WinUI, Playnite, TV and controllers were NOT RUN.

- **Windows BIC-13 / compare MP4 marks:** The existing single-range review compares start, end and duration between kept/current marks and can swap them without losing either range. The 248 linked checks passed. Native WinUI, decoder, playback and export were NOT RUN; the held two-range path is unchanged.

- **Windows BIC-04 / GPU Diagnostics:** Show the latest admitted Core dedicated-usage snapshot for the uniquely matched discrete AMD/Intel Vulkan adapter, including zero. Incomplete inventory is no longer mistaken for confirmed absence, and activity or free budget are never inferred. Fifty-eight linked checks and Debug/Release source parses passed. Native WinUI, Windows DXGI/PDH and physical eGPU were NOT RUN.

- **Windows/Android incognito acceptance:** Forgetting or replacing the exact paired Android client retires its private composer and transcript, stops the existing stream and refuses stale sends. A connection interruption on the same client does not clear the local private visit. Nine Kotlin/JUnit tests and six extracted state-transition checks passed. Physical phone–PC pairing, restart and both directions of private isolation were NOT RUN.

- **Windows Corporate / audit integrity:** Explicit verification tells the owner whether to retry a changed checkpoint or preserve potentially inconsistent or unreadable local evidence. No logs, access rights or identities are changed. The 143 linked checks include actual temporary ledger reads, wire shape and no-mutation checks. Native WinUI, Windows ACL and live authorization were NOT RUN.

- **Windows BIC-11 / MCP aggregate usage:** If separate tool rounds repeat the same reported completion ID or explicitly report different models, the combined usage and cache totals are withheld. Text and tools are still delivered. Ninety-five linked offline streaming/accounting checks passed; seven new response cases failed under the preceding behavior. Native Windows multi-round accounting, real models and external non-llama parity were NOT RUN.

- **Windows BIC-06 / Documents keyboard focus:** Removing an excerpt moves keyboard focus to a stable comparison or filter control before removing the focused row. Seventeen linked offline scenarios and three source parses passed. Added a native FlaUI keyboard regression; WinUI, index and DPI acceptance were NOT RUN.

- **Windows BIC-13 / synthetic Cutout acceptance:** The offline checker fingerprints the source and verifies decoded PNG alpha for explicitly chosen synthetic foreground and background regions. It also checks unchanged visible RGB and preservation of existing transparency. Eight portable tests passed. Native Cutout output, model identity and physical GPU behavior were NOT RUN.

- **Windows BIC-05 / repetition history:** Native Ollama Chat and Generate now forward bounded explicit `repeat_last_n` windows, including zero, without changing defaults or residency. The unsupported full-context sentinel and invalid values are rejected before backend dispatch. Eight linked in-memory HTTP and 102 sampler checks passed; the full application factory suite, real SDKs, local inference and native Windows were NOT RUN.

- **Windows PRX-AUTO-001/004 / draft step finder:** Search the current draft by title or explicit #number and go to the exact existing step without rebuilding its controls or discarding edits. The 136 linked checks and three source parses passed. Native WinUI, keyboard focus, durable save and runtime execution were NOT RUN.

- **Windows BIC-13 / GLB part isolation:** Preview just the exact selected original part as a read-only wireframe with independent framing. Hiding or changing selection retires the preview and leaves the original and any reviewed copy unchanged. Thirty-nine linked checks passed; native WinUI, touch and slicer acceptance were NOT RUN.

- **Windows BIC-16 / Simple batch choice:** Choose one or two exact installed files from up to six eligible Trending options and set which is evaluated first. Unselected options cannot be compared; the dialog distinguishes eligible saved Core evidence from the current batch's observed progress. The 273 linked checks and three source parses passed. Native WinUI, active inference and promotion acceptance were NOT RUN; AUTO authority is unchanged.

- **Windows BIC-13 / same saved character:** In normal Chat, a bilingual request to edit one panel using the same saved character requires the current draft's exact active reference ID and digest. Only that panel's text changes; references, previous drafts and images remain intact. Eighty-nine linked checks and three source parses passed. Native WinUI, durable in-app history acceptance and same-character image/video generation were NOT RUN.

- **Windows BIC-08 / Documents update summary:** Folder rows show what the last exact completed update actually indexed, skipped or could not read, and which cached formats require reindexing, without exposing problem paths or calling a new endpoint. Thirty-six linked checks and four source parses passed. Native WinUI, Office and actual reindexing were NOT RUN.

- **Windows BIC-10 / JavaScript callable properties:** Existing Saved Symbols indexing now finds static keys with inline arrow/function values on direct const objects, without executing the source or resolving runtime bindings. The JavaScript-only refresh preserves existing IDs and links. Fifty-two linked Acornima and temporary SQLite checks passed; the five new checks failed under the preceding implementation. Native WinUI, LSP and the Windows 50,000-file benchmark were NOT RUN.

- **Windows BIC-13 / two-range video acceptance:** An offline fixture creates synthetic red, green and blue scenes with distinct tones. The independent decoder checks the kept red/blue order and corresponding tones, or explicit silence versus no track. Eight portable FFmpeg tests passed. Native PaRuX editing, handle identity, collision safety and production enablement were NOT RUN.

- **Windows PRX-AUTO-001 / combine outputs:** Choose two numbered steps and their input priority to append a blank final step to the current draft. The new card can be undone only while unchanged and unused, without affecting other drafts or authorizing execution. The 120 linked checks and three source parses passed. Native WinUI, durable save and workflow execution were NOT RUN.

- **Windows BIC-11 / tokenizer preparation:** A long history retains the counts actually measured for its current plan, even above the shared cache capacity. Warming the cache in another request cannot reclassify a previously estimated text within an existing plan. Ninety-five linked offline cases passed; the two new cases failed under the preceding implementation. Native tokenizer, MCP and non-llama rendered-prompt acceptance were NOT RUN.

- **Windows Playnite / controller receipt:** The actual selected Playnite root and executable path are re-observed before publishing a pad profile. A temporary missing observation hides the receipt without reporting an exit. The 118 linked checks passed; native Windows, Playnite and physical controllers were NOT RUN.

- **Windows PRX-AUTO / parked local drafts:** A same-host draft parked by Gaming keeps the original Internet and Stop generations. A retired or replaced generation cannot be revived even while its exact lease is held. The 119 linked temporary-file and inert-port checks passed. Native Windows and successor-Core recovery were NOT RUN.

- **Windows BIC-13 / narration copy:** An existing verified source is rechecked before linking a staged copy, and a retired chat visit or Gaming Mode cancels that admission. The 105 linked offline checks and three source parses passed. Native Chat, WAV copy and narrated export were NOT RUN.

- **Windows BIC-13 / Chat image editing:** Undo and Redo restore exact pending adjustments, including after Reset, without changing the original. The existing separate copy review and save approval still apply. Sixty-eight focused linked checks passed; native WinUI, WIC and actual save were NOT RUN.

- **Windows PRX-AUTO / scheduled draft review:** Each saved proposal now has its own numbered card with exact text, uncertainty, route evidence and citations. Saved-at-opening and checked-run cards stay separate and read-only. The 118 linked checks and seven inert rendering scenarios passed. Native WinUI and live schedules were NOT RUN.

- **Windows BIC-06 / Discover:** Task filters retain their control identity during selection and ignore redundant selection. Eight exact handler checks passed with inert controls. A native keyboard regression was added; WinUI, FlaUI and DPI were NOT RUN.

- **Windows BIC-03 / workflow benchmark coverage:** Reports expose the result for each exact scenario and provider and explain missing, shared, reused or excluded evidence without revealing receipt metadata. Twenty-four offline fixture tests passed. Native and provider runs were NOT RUN.

- **Windows BIC-13 / Chat storyboard:** Compare two distinct saved scenes by exact unique quoted titles in Italian or English, preserving the existing ordinal path. This is read-only text, with no media open or model invocation. The 110 linked offline checks passed; native WinUI, actual history and rendering were NOT RUN.

- **Windows BIC-16 / saved model update review:** Update Manager now separates the installed inventory's exact revision, byte count and SHA-256 from the proposed publisher pin. This is read-only saved evidence, not current byte verification or consent. Twenty-nine linked offline checks passed; native WinUI and live Core were NOT RUN.

- **Windows Streaming display consent:** A failed settings write restores the previous confirmed tuple rather than retaining unsaved consent. A failed explicit revocation still stays off for this process and reports it was not saved. Seventeen focused offline checks passed; native Settings, Core and display transitions were NOT RUN.

- **Windows BIC-08 / OpenDocument:** Visible literal XML text now survives extraction while preserving heading, cell and slide citations and existing content exclusions. Previously indexed affected files need reindexing. Nineteen synthetic ZIP container checks passed; native Office/RAG and user indexing were NOT RUN.

- **Windows BIC-16 / saved evaluation receipts:** Contradictory duplicate, case-aliased or noncanonical numeric fields are refused without rewriting the existing history. Eight exact temporary-file tests passed; native model execution and measured qualification were NOT RUN.

- **Windows BIC-13 / isolated image-to-video:** The prepared image profile can be verified read-only against its exact staged input bytes, canonical graph and saved receipt. Seventy-three synthetic graph and receipt checks passed and the isolated CLI compiled. Native Windows, model assets and rendering were NOT RUN.

- **Windows BIC-06 / Chat transcript:** Load earlier keeps keyboard navigation on the transcript and only accepts the exact current chat visit. It does not change history persistence or sync. Eleven linked checks and eight inert pager scenarios passed. Native WinUI and keyboard tests were NOT RUN.

- **Windows Playnite / AI restoration:** A due retry waits while a new exact game candidate is still being confirmed. A vanishing candidate consumes no retry and a verified replacement keeps the exact existing obligation. The 115 linked inert tests passed; native Playnite and GPU restoration were NOT RUN.

- **Windows Corporate Model Hub:** Local readiness scanning runs off the UI thread and discards results after the card visit is retired. No network or runtime startup is added. Nine linked offline checks and seven exact inert handler assertions passed; native WinUI and portable-drive performance were NOT RUN.

- **Windows BIC-10 / benchmark evidence:** The opt-in 50,000-file diagnostic now requires exact declared TRX run/execution identities and a case time inside the same invocation. Sixty synthetic checks and the generic TRX fixtures passed. Actual Windows, LSP and the 50,000-file workload were NOT RUN.

- **Windows BIC-15 / offline packet evidence:** An inconclusive egress receipt can retain its positive operator-reported count without upgrading the verdict or certifying scope. Fifteen synthetic tests passed. No capture, traffic, packet data or native Windows was used.

- **Windows BIC-08 / Chat sources:** Copy the exact final displayed source labels of an ordinary Chat reply without copying answer text, requerying or opening documents. The explicit action requests clipboard history and roaming off and has no ordinary fallback. Sixty-six focused checks and eight inert clipboard cases passed; native WinUI and Windows clipboard were NOT RUN.

- **Windows Playnite / per-display TV settings:** A failed display-role or Forget save keeps the prior routing and restores the dropdown selection. Removed cards cannot mutate remembered choices. Nineteen linked and seven inert handler checks passed; native Settings, save failures and Playnite were NOT RUN.

- **Windows BIC-06 / native UI test preparation:** The existing collapsed-pane FlaUI matrix now requires real Ctrl+F to open history search and preserve search text and the unsent Chat draft. Forty-nine linked offline and seventy synthetic evidence-verifier checks passed. FlaUI, keyboard and native DPI were NOT RUN.

- **Windows BIC-13 / Chat GLB:** Enter exact whole degrees for X, Y and Z (for example `17; -43; 6`) without modifying the original. Invalid values change nothing and the new draft needs its own preview. The 126 focused offline checks and three source parses passed. Native WinUI, preview and save were NOT RUN.

- **Windows BIC-13 / Chat narration:** The existing local verification now reports sample peak or digital silence and full-scale sample count from its exact already verified bytes. It does not play or modify audio. The 101 linked offline checks passed; native WinUI, playback and fit to video were NOT RUN.

- **Windows PRX-AUTO / stage review:** The saved draft shows whether extraction and synthesis reported the same model-file SHA-256, different values or incomparable evidence. It does not expose a new digest field or attest which weights ran. Thirty-nine linked offline checks passed; native WinUI and model use were NOT RUN.

- **Windows PRX-AUTO / queue review:** Filter the latest checked run to just steps needing attention, retaining the original numbers and a count of unreached steps. No extra reads, retries or dispatch. Thirty-three linked offline checks and seven inert rendering assertions passed. Native WinUI, queue and Stop were NOT RUN.

- **Windows BIC-08 / retrieval reranking:** Qualification now requires usable pair scores and measurable document score separation within every labeled case. Aggregate quality cannot hide an invalid query. Forty-one focused checks passed with offline fixtures and inert evaluator ports. No model inference, provider or native reranking ran.

- **Windows BIC-06 / Media Gallery:** Explicit paging keeps focus on navigation if the clicked button becomes unavailable at a boundary. Passive filter or refresh does not move focus. Nine linked offline checks and nine inert pager assertions passed; native WinUI, keyboard, Narrator and DPI were NOT RUN.

- **Windows BIC-16 / saved model comparisons:** The existing chooser shows exact publisher file, size, revision and SHA-256 for both selected challengers. Filtering or changing a selection retires its prior detail. The 224 linked offline tests and three source parses passed. Native WinUI and live performance acceptance were NOT RUN.

- **Windows BIC-07 / pre-signing:** Inventory and rebuild comparison can require the exact separately reviewed commit. Mismatching declarations block reading the affected plan's artifacts; declarations are not provenance. Twenty-eight focused and sixty-eight collector regression checks passed offline. No actual artifact, build, native Windows or signing ran.

- **Windows / paired Incognito acceptance:** The metadata-only checker now requires private follow-up, absence on the originating device after restart, and explicit refusal without ordinary fallback on both paired clients. Ten synthetic checks passed. Physical device acceptance, pairing and history inspection were NOT RUN.

- **Windows BIC-16 / Simple Start:** Dated saved discovery and initial offline examples are informational, without live fit labels or new download actions. Only a current reviewed discovery can offer a new download; existing reviewed transfers are unchanged. The 134 linked tests and six syntax parses passed. WinUI, live publisher and transfers were NOT RUN.

- **Windows BIC-09 / finding diff:** The read-only review filters complete snapshot blocks by additions only, removals only or mixed changes alongside the existing text and line filters. Context and write authority do not change. The 145 focused linked checks passed; native WinUI and live Git integration were NOT RUN.

- **Windows UAI-07 / Command Center:** Explicit action-signature verification stays on one already-running attested Core and requires refresh if it changes. No dispatch or signing change was made; this does not verify operating-system effects. One hundred twenty-five offline checks and seven inert transport scenarios passed. Native WinUI/transport/CNG remain NOT RUN.

- **Windows BIC-13 / Chat MP4 review:** A marked frame can replace only the clip's start or end. The opposite mark and calculated Undo stay available; nothing seeks, encodes or saves. The 245 linked offline checks passed; native WinUI, decoder and export were NOT RUN.

- **Windows BIC-08 / Documents:** From a compared excerpt, return to its exact still-visible result card without opening the file, repeating the search or changing the comparison. Sixty-three linked offline checks and eight inert navigation assertions passed. Native WinUI and keyboard acceptance were NOT RUN.

- **Windows Controller mapping:** Retry this step restarts only the current transient capture on the same open device. Earlier draft mappings remain and nothing is saved. Fifty-one linked checks and seven inert handler assertions passed; native WinUI and the physical controller were NOT RUN.

- **Windows PRX-AUTO / scheduled research:** Review, Check, Stop, Enable/Pause and the nested inactive draft revision use the original already-running attested Core. A changed Core requires reopening; no fallback or replay is sent. Fifty-four linked and six inert transport checks passed; native WinUI, live runtime and restart recovery were NOT RUN.

- **Windows BIC-13 / Chat image editing:** Show original switches to the unedited preview without clearing pending adjustments. Saving is disabled until the exact edited preview is shown again. Sixty-five offline pixel and review checks passed; native WinUI, WIC and actual saving were NOT RUN.

- **Windows media / 4B idle acceptance:** The passive watcher can observe two operator-started image jobs and measure the full idle window from the second exact same-Core arm. It uses only the second job's observed busy peak and does not start PaRuX or a job. One hundred thirty-two offline fixture checks passed; no native GPU or per-process VRAM measurements were made.

- **Windows BIC-16 / Simple:** Stop now targets only the exact accepted batch evaluation on its original reviewed Core. A stop request and a confirmed cancellation are distinct; no retry or next evaluation is requested. Two hundred sixty-nine focused linked checks and three source parses passed; native WinUI, model/GPU cancellation and resource release were NOT RUN.

- **Windows BIC-13 / Media discovery:** Inside the unchanged inspection cap, the video cohort preserves a slot for each publisher-declared text-to-video and image-to-video lane. Ranking uses available provider signals; artifact admission and download authority are unchanged. Seventy-eight offline checks passed. Live discovery, transfer and native Windows were NOT RUN.

- **Windows Incognito / Chat:** The privacy badge follows the current local conversation visit even if Core status is unavailable or late, with a localized accessibility label for Chat history and sync. Ten scoped offline checks and seven exact inert lifecycle assertions passed. Native WinUI, Narrator and paired history isolation were NOT RUN.

- **Windows BIC-13 / Chat storyboard:** Ordinary Chat can change only the motion description of a uniquely named saved pinned-storyboard scene, using its quoted exact title. The title, still prompt and prior media are not overwritten. One hundred focused linked policy and source-wiring checks passed; no actual saved-history transaction, native WinUI or render ran.

- **Windows Playnite / controller settings:** The optional launcher settings can open the PaRuX Controller buttons view after its exact dialog closes and releases the pad owner. No launches or mapping changes are added. Seventy-three focused offline checks and ten inert dialog scenarios passed; native WinUI focus, Playnite and physical controller were NOT RUN.

- **Windows BIC-05 / Python Ollama acceptance:** The probe now checks the exact requested public alias and explicit SDK lifecycle on every response used for buffered, streamed and active-close evidence. Six offline tests passed; the upstream wheel case was not run and live Python SDK/native runtime were NOT RUN.

- **Windows BIC-04 / Runtime Manager:** The Advisor displays the exact selected AMD/Intel Vulkan adapter's fresh dedicated-budget observation with UTC label and distinguishes measured zero from unknown. No allocation, routing or admission logic changed. Seventy linked offline checks passed; native DXGI, WinUI and GPU behavior were NOT RUN.

- **Windows BIC-03 / comparative inference:** Each campaign retains one no-replace raw request CSV linked by exact name and SHA-256 in the v11 JSON summary. Winner rules are unchanged. One hundred thirty-five offline comparisons and file-fixture checks passed. No provider, real benchmark or native Windows run was performed.

- **Windows BIC-07 / packaging evidence:** The offline collector can gate explicitly requested report lanes while keeping full collection and release status separate. An additional supplied inconsistency prevents scoped success. Sixty-eight synthetic checks passed, including fail-closed default behavior. No installer, native Windows or signing ran.

- **Windows BIC-10 / Saved Symbols:** Go to the previous or next indexed declaration range in the exact reviewed file, without typing line numbers or opening source. Ninety-nine linked offline checks and four source parses passed; native WinUI, transport and LSP acceptance were NOT RUN.

- **Windows Corporate audit:** The checkpoint-verified Recent window can filter locally by exact entry number, observed UTC day and category, without a new log read or any change to permissions or copying. Sixty-four focused checks and eight exact inert-control assertions passed. Native WinUI and live audit acceptance were NOT RUN.

- **Windows BIC-11 / EXL3:** The rendered prompt count used for budget admission must be a positive integer in an unambiguous terminal from the exact request. Generation parsing and worker reset behavior remain separate. Forty-two linked offline parser tests passed; the native worker, live tokenizer and MCP parity were NOT RUN.

- **Windows BIC-13 / Chat narration:** Verify one saved scene narration directly from its exact row, without playback, generation or writes. A stale attachment or retired Chat visit does not publish a result. Seventy-two linked tests and seven exact handler scenarios with inert WAV ports passed. Native WinUI and real narration playback were NOT RUN.

- **Windows PRX-AUTO / workflow drafts:** Copy a consecutive range as one edit, preserving ordered inputs inside the copy and links to original producers outside it. Undo removes only the exact unchanged copies, without undoing unrelated edits. Sixty linked checks and three source parses passed. Native WinUI, save and workflow execution were NOT RUN.

- **Windows BIC-08 / Documents:** Search results already on screen can be ordered by file name or reset to the original search order. Filters, excerpts and comparison rows are retained and no search is repeated. Fifty-four focused tests and six inert-control assertions on the exact handler passed; native WinUI and keyboard acceptance were NOT RUN.

- **Windows BIC-13 / Chat GLB:** Selecting an original part now shows its three dimensions and scene-axis bounds using only transformed vertices referenced by that part. The original, read-only inspection and material eligibility stay intact. One hundred thirteen synthetic GLB and wiring checks passed; native WinUI, reference measurement and rendering were NOT RUN.

- **Windows BIC-06 / Playnite launcher:** Status labels and values now wrap in bounded columns at narrow widths instead of using a fixed label minimum and unlimited horizontal measurement. Existing launch, focus and accessibility identifiers are unchanged. Sixty-seven focused offline checks passed; native WinUI, Narrator, DPI and Playnite were NOT RUN.

- **Windows BIC-16 / Simple:** The existing evaluation batch now shows completed/planned counts per exact selected file as well as the total. Running, unavailable and failed checks do not advance the count. The 262 focused linked offline tests and three source parses passed; native WinUI, live runtime and qualification were NOT RUN.

- **Windows BIC-10 / Saved Symbols:** Browse declarations in a bounded indexed line range in one exact reviewed file, without opening source. Ninety-three saved-symbol checks with real TEMP SQLite and nine isolated route admission cases passed. The full route inventory, native WinUI transport, live LSP and 50,000-file benchmark were NOT RUN.

- **Windows BIC-08 / Documents:** Search within one selected folder now rechecks that exact registration before and after the search, refuses retargeted or out-of-scope hits, and never falls back to all folders. Fourteen focused xUnit cases used real TEMP SQLite registry data and constrained service fixtures. The separate integrated index/HTTP and native WinUI cases remain NOT RUN.

- **Windows BIC-16 / Simple:** A user can plan five separately reviewed evaluations per exact file in one batch, with alternating order for two files. Duplicate or stale evidence cannot credit completion or open comparison. The focused 260 offline linked checks and three source parses passed. Native model runs, measured qualification, WinUI and promotion were NOT RUN.

- **Windows Playnite / TV:** Normal startup and sign-in now bind their TV-dependent request to the exact reviewed destination and refuse a changed selection or conflicting remembered substitute. Twenty-seven synthetic topology/source cases passed. No native Playnite launch, controller, TV hot-plug or Windows sign-in ran.

- **Windows BIC-16 / Simple:** A valid measured batch leader now hands its exact completed file to the existing manual review, not to promotion. Two hundred fifty-six linked offline checks passed; no run, download, routing change or AUTO enablement is added. Real measured model evaluation, WinUI and confirmed promotion remain NOT RUN.

- **Windows Incognito / Quick Chat:** The bubble accepts and shows only exact ordinary visits, with a neutral private state and no private completion notifications. An ordinary draft remains memory-only across a private visit. Three offline production-state/source tests and Roslyn syntax passed. Native WinUI, clipboard and paired-device acceptance remain NOT RUN.

- **Windows Incognito:** The main Chat renderer and message editors keep their exact private owner and visit. Ordinary Markdown stays interactive; private formatting remains but exposes no native text selection, link or Canvas action. Nine focused xUnit source contracts and three Roslyn syntax parses passed. Quick Chat, native WinUI/clipboard and physical paired-device acceptance remain NOT RUN.

- **Windows BIC-16:** A managed model offer that changes during transfer cannot publish its superseded file or revision. Twenty-two focused inert-transport/TEMP-file cases passed; three publication assertions failed on the parent. Native Windows sharing, provider and transfer were NOT RUN.

- **Windows BIC-16:** Explicit managed update review reads the selected file under a cancellable lease and will not reuse an old verified revision for new bytes. Twenty-seven inert-provider/synthetic-file cases passed; real provider, large file performance and native Windows sharing are NOT RUN.

- **Windows BIC-13:** Ordinary rectangular crops and oval/freehand region copies verify exact decoded straight-alpha PNG bytes before intake. Twenty-one inert codec and synthetic geometry cases plus five checked-in source contracts passed. No user assets, WIC, native generation, WinUI or actual saving exercised.

- **Windows BIC-16:** Legacy saved model update admission refuses noncanonical immutable-object URLs or missing digest before staging. Twenty-five linked inert admission cases passed. No provider, transfer, installation or native Windows invoked.

- **Windows BIC-07:** Candidate collector rejects prerequisite bytes that match the digest but cannot be represented by the Corporate wrapper. Sixty-four synthetic Python and 84 PowerShell fixture assertions passed. Actual package, native Windows/PS5.1 and signing were not run.

- **Windows BIC-16:** Managed update review rejects noncanonical publisher object paths before any revision/offer evidence. Twenty-two focused linked inert-provider cases passed. No actual provider, transfer, model or Windows ran.

- **Windows BIC-07:** Release verifier rejects exact and case-alias asset-name collisions across separate input folders before writing a candidate manifest or reporting PASS. The focused PowerShell synthetic manifest fixture passed, including no-replace/no-residue checks. No real artifact, native process, install, signature or release ran.

- **Windows BIC-16:** Managed update review checks publisher sibling and LFS size consistency and does not record contradictory same-SHA observations. Seventeen exact linked cases passed against inert HTTP transport and synthetic files. No provider, transfer, model or Windows ran.

- **Windows BIC-13:** Chat image rotation/mirror/tone review now samples the same output mapping as its separate copy. Forty-eight offline synthetic BGRA cases passed, including six regressions versus the prior projection. No WinUI/WIC/media runtime or native save ran.

- **Windows BIC-11:** Tokenizer pilot does not write optional measurement evidence before the final tool budget assertion. One inert xUnit regression passed, including fail/no-record and exact boundary/pass cases. No runtime, tool or endpoint accessed; native pilot remains NOT RUN.

- **Windows media:** Verify files and status polling preserve the exact selected checkpoint if it cannot be observed instead of clearing it and verifying a default. Sixteen focused exact resolver/reader and source cases passed; the added full-suite fixture and native Windows/ComfyUI remain NOT RUN. This does not attest main publisher bytes.

- **Windows BIC-08 test follow-up:** Preserve the concrete TEMP SQLite regression for project-pin lookup across disable, competing registry change, removal and re-enable. The linked targeted run now includes all 11 passing cases on the checked-in test source. Windows/full suite remain NOT RUN.

- **Windows BIC-08:** Project pins respect exact source enablement even if indexed rows survive a disable/removal. Eleven exact linked TEMP SQLite cases passed, including absence of lookup when disabled, source change during read, and a positive re-enable. No actual user files, inference or native Windows executed.

- **Windows BIC-16/4B:** Guided assistant setup now passes the exact detached plan pins to the existing immutable tree and replan checks. Thirty-nine linked planner and exact inert entry-point cases passed. No provider, real download, runtime or native Windows executed.

- **Windows BIC-13:** Ordinary English and Italian questions about story pacing, framing or tone no longer get consumed by exact numbered-scene review. 140 focused projection checks and the existing actual TEMP SQLite/linked inert discussion flow passed. Native WinUI, Core and inference remain NOT RUN.

- **Windows BIC-13:** Ordinary Chat now supports an explicit question about an exact saved text-only storyboard scene via the reviewed already running local Standard path. 131 projection checks, five wire checks and actual TEMP SQLite/linked inert session scenarios passed, including cancellation, changed scope/revision, wrong Core and no fallback. No native model inference, runtime/media or Windows UI was exercised.

- **Windows BIC-13:** Core has a distinct owner-only local Standard text-storyboard discussion endpoint with exact read-only identity/digest exchange. Eighteen inert exact handler/request cases passed, with no actual server, runtime, network or native testing. Desktop must still bind and verify the exact saved scene before invoking it.

- **Windows BIC-11:** Unified diagnostics reject inherited inputs for four known separate tokenizer pilot settings, including private fixture credentials and numeric measurement output. Eleven inert redaction/preservation cases passed; no endpoints, keys or runtimes opened. Native exact tokenizer comparison remains NOT RUN.

- **Windows BIC-13:** Internal read-only storyboard discussion preparation validates an exact saved text scene, board revision and still-current owner using temporary SQLite. Twenty-three additional projection/wiring checks and the SQLite fixture passed, alongside 108 prior cases. No public command interception, model routing, write or native execution.

- **Windows BIC-16:** Added an internal structural validator for future exact all-shard open/readiness evidence. Twenty-nine inert cases passed. A supported backend or independent authorized Windows observer is still required; no collector, tracing, process startup, route or activation was added or used.

- **Windows BIC-13:** Ordinary Chat's existing panel-range command also works for an exact unpinned comic and active text-only storyboard, with a single editable review and durable all-or-none save. Exact wiring and real TEMP SQLite/session checks passed, including missing motion, dismissal, retired chat, replay and veto. A transient unsaved tail must be saved/reopened first; it is not silently persisted. No WinUI, model or rendering executed.

- **Windows BIC-16:** Internal managed split admission can SHA-check every exact shard under bounded simultaneous read leases. Nineteen offline temp-file and provenance cases passed. Generic resident activation remains unwired pending native Windows proof of compatible hold-through-shard-open and release after readiness; no backend, model or transfer ran.

- **Windows BIC-13:** Exact unpinned comic range storage can atomically append all reviewed text-only scenes or none; actual TEMP SQLite exercised valid ordered append, incomplete input, transaction veto, competing source/board revision and duplicate replay. The existing pinned path is unchanged. No visible chat action or native rendering yet.

- **Windows Corporate:** Live validation wrapper and offline collector now share strict native AMD64 prerequisite evidence requirements. Eight additional synthetic observations passed along with 73 prior checks; no company data, native harness, package execution or device accessed.

- **Windows BIC-13:** Internal read-only review for an exact unpinned comic panel range and text-only storyboard now validates durable source lineage and exact desired scene text. Seventeen new projection/reopen cases and 108 prior linked cases passed. Batch persistence and ordinary Chat interaction remain unwired; no model, asset or native use.

- **Windows BIC-16:** The first-use offline picker will not assign a split model while only its entry file can be verified; Model Hub remains the whole-set review path. Eighteen offline file/wiring checks passed; native Windows path semantics and generic activation-time split verification remain open.

- **Windows BIC-13:** Grouped dataset preparation can write the exact reviewed partition bytes to private fixed staging members and validate complete order/counts and SHA-256. Three new synthetic temp-file writer cases and 19 linked planner cases passed. No native bundle publication, UI export, model or training ran.

- **Windows BIC-16:** A transient Simple cohort evidence failure can be rechecked once by the owner without rerunning evaluations. Four new exact inert cases passed along with 245 linked cases and parsing; no actual transport, model or native action. Windows/RTX acceptance must separately cover first pass, repeated candidate/incumbent qualification and proof-bound manual adoption.

- **Windows BIC-13:** Text-only story scenes can be removed and precisely restored even after a saved close/reopen. Three new focused behavior cases plus actual temporary SQLite validation of ordered restore, conflicting write and later-edit refusal passed, alongside 105 prior linked checks. No WinUI or rendering was run.

- **Windows BIC-16:** Simple can run a first-pass frozen one/two-file Standard Trending cohort serially with an exact confirmation per job, then compare the same files read-only. Thirteen new inert workflow cases plus six source checks passed, alongside 232 prior cases and parse checks. No actual Core/WinUI or inference ran; a one-pass cohort cannot establish the required repeated native qualification or promote.

- **Windows BIC-07:** MSI download preparation reauthenticates the reviewed envelope and all shown metadata against the existing trust anchor before local file or network preparation. Thirty-four in-memory verifier checks passed, two new, plus source-order proof. No actual update, install, signature or Windows run.

- **Windows validation:** Unified runner surfaces admitted focused-suite skips as `PASS_WITH_SKIPS`, even when no full suite ran. Six inert production-status fixtures passed. Strict stages and native acceptance remain unchanged; no Windows test or process was launched.

- **Windows BIC-16:** Simple now offers separately confirmed manual adoption for one exact positive measured General Chat pair through the dedicated supported reviewed-proof route. Twenty-two additional inert workflow cases plus five wire checks passed, alongside 232 prior linked cases and syntax checks. Native WinUI/inference/model replacement/promotion remain NOT RUN, and full cohort orchestration remains open.

- **Windows BIC-08:** Local RAG reindex reuses failed-directory ancestry for canonical paths, preserving legacy fallback. Eight synthetic cases plus one distinct exact temporary SQLite prune fixture checked the same IDs and retained chunks. In the affected 4,096-check synthetic workload allocations changed from about 201.7 MB to 1.8 MB. Windows/Office/real corpus acceptance remains NOT RUN.

- **Windows BIC-13:** Late Create TTS results and errors cannot overwrite current Speech status or the last output after cancellation or view retirement. Six exact extracted/inert handler cases plus one source check passed. Native WinUI, audio and actual cancellation remain NOT RUN.

- **Windows BIC-10:** Incremental JVM review reuses a change-set leaf lookup. For a synthetic allocation-heavy cohort with 4,096 exact returned referrers, managed allocations were approximately 53.5 MB before and 3.1 MB after. The same eight actual SQLite JVM topology regressions passed before and after. No JVM code execution, native throughput claim, LSP or Windows 50,000-file run.

- **Windows BIC-13:** Silent and narrated storyboard exports validate the first MP4 box before streaming into the bounded reviewed copy. Eleven new transport cases and 90 linked prior checks passed with in-memory streams only; no native codec, playback, HTTP or real export ran.

- **Windows BIC-16:** A separate versioned desktop-owned local manual recommendation endpoint accepts only an explicit confirmation with the complete matching proof, then the existing proof-bound transaction rechecks it. Twenty-eight exact inert ASP.NET handler cases and five route checks passed; no actual listener, state mutation, model process or Windows ran. Simple still has no promotion control.

- **Windows BIC-16:** Core can prepare future exact proof-bound manual adoption through its existing compare-and-swap guards, but no current entry point invokes the new binding. Twenty-seven linked guard cases, five source checks and five exact service-prefix refusals passed; no activation, write, route or runtime was exercised. Native and Simple promotion remain open.

- **Windows BIC-13:** Chat image transform copies verify exact decoded BGRA pixels and alpha before publication, not just dimensions. Fifty-two offline cases passed; transparency conversion, same-size mismatches and late scope retirement were checked. Native WIC, WinUI and actual attachment saving remain NOT RUN.

- **Windows validation:** Unified local preflight now refuses separate supported owner pilot flags before invoking native or child work, without exposing values. Seven inert redaction/preservation cases plus guard order passed. No restore, full suite, network or actual owner pilot ran; native remains NOT RUN.

- **Windows BIC-16:** Existing exact General Chat pair review can request a read-only incumbent and complete-proof digest. Witness unavailability is separate from NoWinner. Twenty-two offline linked proof tests plus six source checks passed; no actual endpoint/runtime or write/promotion. Core consumption of the reviewed witness and native proof remain open.

- **Windows BIC-13:** Chat can review a color-only copy of an exact unshared opaque factor-only GLB material. Six new encoded-copy tests plus 93 linked regressions passed. The original, unchanged materials, geometry and BIN are preserved; shared and textured material edits are refused. Native preview and attachment save remain NOT RUN.

- **Windows BIC-06:** 100/125/150% evidence requires matching observed desktop executable and assembly digests across all cases/runs. Seventy synthetic PowerShell checks passed. The file claims are not source signing or runtime attestation; actual native Windows/FlaUI remain NOT RUN.

- **Windows BIC-13:** Ordinary Chat GLB preview can inspect the exact original part and declared shared material indices. Six new encoded-GLB checks and 93 linked regressions passed, with unchanged geometry/source. This is read-only inspection, not recoloring or texture rendering. Native WinUI remains NOT RUN.

- **Windows Playnite:** Sign-in and ordinary automatic Console startup recheck the specific TV or Always Console opt-in before dispatch and local handoff. Eighteen offline policy/wiring checks passed; no Playnite, OS, controller or game launch occurred. Native behavior remains NOT RUN.

- **Windows BIC-16:** Simple can now explicitly recheck a completed exact evaluation-only job and compare saved evidence for the same file. Seventeen additional offline cases and five linked-route checks passed, alongside 255 prior linked cases and syntax checks. No Core, inference, promotion or native app launched. Full cohort and native evidence remain open.

- **Windows BIC-09:** Existing VS Code review handoffs reject a retired originating chat/card or a different task's worktree receipt. Six offline exact-handler scenarios passed; no actual process, workspace or WinUI/VS Code operation executed.

- **Windows BIC-16:** Simple permits one explicitly chosen current installed Standard Trending General Chat evaluation through positively attested evaluation-only Core. No automatic retry or promotion callback for that job. 23 additional focused cases plus six route checks and four completion-gate checks passed, alongside the 232 prior linked cases and syntax checks. No actual Core, provider, inference or Windows run. Cohort-wide orchestration and Simple promotion remain open.

- **Windows BIC-10:** Roslyn Saved Symbols covers exact unambiguous C# conversion-operator local declarations. Sixteen offline Roslyn/SQLite checks and one additional managed epoch test passed, including retained IDs/links and a subsequent no-op. No workspace source was executed. Native LSP and the 50,000-file Windows benchmark remain NOT RUN.

- **Windows BIC-13:** Fresh and continued supported LTX/Wan image-to-video graphs require the exact reviewed clip intent and silent reference contract before submission. 94 offline graph and source checks passed. Codecs, native rendering, actual reference motion, production S2V and resident video remain NOT RUN.

- **Windows BIC-16:** Simple Model Hub can compare saved current Trending evidence after an explicit exact-file review, separately showing unavailable and NoWinner. It does not evaluate, download, start a model or promote. 232 offline linked checks passed; native WinUI/Core/hardware remain NOT RUN. Simple evaluation dispatch and promotion are still open.

- **Windows owner scope:** Corporate human identities are not device roles. First-release local-account/SSO choice is pending; no new identity store or provider approval assumed. BIC-16 still needs a bounded Simple cohort workflow in addition to the available Advanced review and native measurements. No product, authority or physical-status change in this checkpoint.

- **Windows BIC-13:** Live still-to-video and resume require the exact saved scene/reference and direction, and ambiguous attempts do not trigger retries. 101 offline checks passed; no actual runtime, decoder or hardware used. Native test: render two differently staged scenes from one synthetic reference, interrupt between still and clip, explicitly resume after reopening, check no duplicate first scene, prove exact artifacts/receipts, then review reference-trait continuity blindly in export and verify no automatic reuse on a fork. All remain NOT RUN.

- **Windows BIC-04:** Exact AMD/Intel dedicated usage remains visible when budget/headroom is unknown; admission and NVIDIA are unchanged. Rebound nested usage cannot display stale data for a different GPU. 82 offline checks passed; one native DXGI case excluded (NOT RUN). Actual AMD/Intel, shared-memory controls and eGPU acceptance remain NOT RUN.

- **Windows UAI-06:** Offline developer browser refuses missing app-lifetime job or failed assignment before creating a control connection. Five inert policy/source checks passed; no browser, process or network run. Job objects govern lifetime only. Native cleanup and OS-level egress isolation remain NOT RUN.

- **Windows BIC-13:** The generalist Chat can create and refine a saved text-only storyboard without a pinned reference, or reopen it later. No persistent Story button and no automatic media binding. 110 focused offline checks passed, including real temporary SQLite checkpoint/reopen/conflict cases and the linked Chat lifecycle. Native WinUI and media remain NOT RUN.

- **Windows BIC-16/BIC-13:** Discovery-first Simple media can recover from an inactive checkpoint match by offering the exact currently eligible publisher file, even if already present. It stays pending and no installer, activation or render is launched. 93 offline planner/ranker/fit cases passed. Live RTX 5080, provider and image/video rendering remain NOT RUN.

- **Windows BIC-07:** Unsigned Android artifact inspection binds DEX, aapt and apksigner observations to one bounded local snapshot and revalidates the original before returning evidence. Seven offline fixtures passed. Actual SDK, APK signing/installation and Android acceptance remain NOT RUN.

- **Windows BIC-05:** The existing loopback Python Ollama client probe enforces invalid-selector responses and scoped owner denial before optional bounded generation. Five inert Python cases passed; pinned wheel absent (NOT RUN), with no sockets, live providers or Windows tests.

- **Windows BIC-16:** A saturated measured ledger no longer exposes an apparently unique speed at its oldest timestamp if a tied attempt may have been evicted. 255 offline projection/linked checks and two exact service paths with temporary production JSON stores passed; actual inference, hardware timing and AUTO remain NOT RUN.

- **Windows BIC-06:** Document Search preserves focus when a keyboard page change would otherwise disable the active direction. 70 offline checks and eight extracted pager scenarios passed; native WinUI, Narrator and DPI remain NOT RUN.

- **Windows BIC-13:** Ordinary Chat can review a consecutive panel range from a saved same-character comic with its current admitted pin and append the ordered scenes in one checkpoint. No fixed Story control or rendering. 53 offline checks passed, including four temp SQLite reopen, conflicting-write, trigger-veto and incomplete-suffix cases. Native WinUI and media remain NOT RUN.

- **Windows BIC-10:** The throttled 50,000-file runner now distinguishes missing/invalid evidence, test failure and rejected row-bound metrics using fixed local codes. 51 synthetic receipt checks passed; runner parsed only. Actual Windows and the 50,000-file benchmark remain NOT RUN.

- **Windows BIC-16:** Advanced comparison can take the owner to the exact installed Discover card and focus its manual speed check without executing it. 14 offline checks passed plus C# parsing; native WinUI/Core and hardware timing remain NOT RUN.

- **Windows acceptance preflight:** A runtime-only, mismatched or incomplete SDK is no longer conflated with the pinned SDK. Portable PowerShell fixtures passed; actual Windows SDK resolution and native acceptance remain NOT RUN.

- **Windows BIC-03:** Opening Models or changing the saved benchmark target no longer probes the provider. Explicit reachability checks use only the reviewed registration. Nine offline behavioral checks passed, plus C# and XAML syntax checks. Native Core, WinUI, provider contact and benchmark execution remain NOT RUN.

- **Windows BIC-13:** Create Inpaint now compares the exact original and result in a single frame without new file reads or edits; mismatched dimensions retain result-only preview. 17 offline checks passed. Native WinUI, WIC and real inpainting remain NOT RUN.

- **Windows UAI-07:** Direct Chat reviews now reconcile signed dispatch counts and ordinals against the exact receipt attached to the currently owned reply. 125 offline checks passed, including synthetic ECDSA and detached-reply cases. Native WinUI/CNG and actual OS effects remain NOT RUN.

## Earlier handoff entries

The [complete handoff at `01f96a2`](https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/blob/01f96a23f304c19574d9c90b71cd433988f1fe3c/HANDOFF.md) retains the older entries verbatim. It is also available locally as `git show 01f96a23f304c19574d9c90b71cd433988f1fe3c:HANDOFF.md`. This is historical evidence; [PARUX_EXECUTION_PLAN.md](PARUX_EXECUTION_PLAN.md) remains the sole active execution plan.
