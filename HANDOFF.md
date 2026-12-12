- **BIC-07 — Do not let a broken Corporate wrapper conceal reuse of a Windows run.** The offline collector registers a passing, candidate-bound Corporate summary's run token before checking its optional wrapper. A missing or mismatched supplied wrapper still fails Corporate and cannot leave an MSI lane with that same token marked PASS. Independent lanes remain eligible; a Corporate NOT RUN summary still does not claim an execution. Verified 37 collector tests (36/37 on the exact parent; both new wrapper subcases leave the reused MSI lane incorrectly passing), plus 33 standalone MSI checker regressions. Native Windows package execution remains NOT RUN.

- **BIC-10 — Do not turn Java/Kotlin wildcards into file dependencies.** Simple explicit Java and Kotlin imports now match complete lines, retain Kotlin aliases and require a case-exact leaf. Wildcards and malformed tails cannot create an edge from a shortened prefix. An import-topology-only epoch repairs stale owned edges in place while preserving explicit dependencies, entity/symbol IDs and owner links. Verified 24/24 direct compiled SQLite/graph and projection cases (20/24 on the exact parent with its original epoch assertion; all four new behavior cases failed there). One unchanged C++ projection case failed once and passed when the same binary was replayed. This remains a bounded single-line heuristic, not compiler/package resolution. Native LSP, editor and the 50,000-file benchmark remain NOT RUN.

- **BIC-16 — Keep incidental words and identifiers out of Chat model role inference.** Task-role hints now share Unicode word boundaries with demand scoring while preserving explicit bilingual commands, inflections, aliases and intentional stems. Separate modality matching, model admission and lane authority are unchanged. Verified 85 direct C# classifier/ranker cases (78/85 on the exact parent); native Windows/model dispatch and the full suite remain NOT RUN.

- **Same-chat character stories — Insert a text panel before an existing comic panel.** Normal Chat accepts exact English and Italian insert-before commands, including a new opening panel. The existing guarded text-edit transaction links the new draft to the current draft and reference, retains prose, continuity and panel order, and neither generates nor moves images. Invalid targets, duplicate image descriptions and full drafts are refused; incompatible input or a failed local save leaves the draft unchanged. Verified 114/114 focused compiled parser, draft and edit-path checks with inert persistence and native boundaries; the exact parent passes 103/105 with the existing test corpus and the same two insert-before dispatch checks, failing both new checks. Native WinUI, inference and rendering remain NOT RUN.

- **Corporate access and audit — Record redacted model recommendation transition outcomes.** Corporate now audits the HTTP requests to promote, roll back and withdraw a candidate recommendation as fixed Models controls. No model identity, comparison proof, payload or runtime effect is recorded; read-only status, unauthenticated traffic and unreviewed routes remain outside this audit. Verified 135 direct compiled middleware, classifier and history cases with synthetic HTTP contexts (129/135 on the exact parent; six missing control outcomes). Native Windows and real endpoint dispatch remain NOT RUN.

- **Same-chat character stories — Explain a reviewed local comic reply without inventing a routing result.** Core emits the closed reviewed-resident Standard selection only for a successful, correlated reply served by the exact reviewed runtime. Chat persists that observation with the same reply and shows it only when the current local conversation owns it and the exact model/backend are display-safe. Legacy, unsupported, nonlocal and ambiguous receipts cannot supply this explanation. Automatic role receipts are unchanged; no speed, new authority, model switch or native validation is inferred. Verified 167 direct compiled source-linked cases and 71 actual composed Core/stage/store cases with inert transport, plus Desktop syntax. Disabling the new observation leaves 165 direct and 61 composed cases passing. Native Windows, real inference, Uncensored and rendering remain NOT RUN.

- **BIC-16 — Distinguish unreadable runtime binaries from confirmed missing architecture.** A locked binary makes an otherwise negative observation unknown and cannot poison the cached result after the same file is unlocked. Completed positive evidence stays usable and independent build requirements still apply. Verified 19/19 direct compiled runtime assessment and actual temporary-file cases (17/19 with the exact parent; both locked-file cases reproduced). No runtime launch, update, AUTO change, Windows or live provider inference.

- **STL from Chat — Preserve a verified bore when changing reference height.** The exact cable-clip or phone-stand template can retain its planned through-hole revisions during a subsequent relative height edit. Each cutter must exactly match the planner for its preceding parts, and an edited source requires a matching STL receipt. The same geometry recipe is used with a new Z scale; no model is called. A focused compiled real-mesh phone-stand scenario checks exact XY bytes, flat bed, measured Z delta, and the original opening and surrounding stock with vertical intersection rays. Native WinUI, slicer and printing remain NOT RUN.

- **BIC-16 — Keep hashless discoveries out of actionable maintenance proposals.** The current advisory ranker shares the existing exact Candidate download SHA-256 predicate. Unpinned, malformed and high-ranked observation-only rows cannot consume the limited proposal slots; the lower-ranked pinned artifact can still be presented for review. Discover catalogue visibility, download authorization, runtime admission and AUTO are unchanged. Verified 11/11 direct compiled ranking, fit, lane and publisher digest cases (7/11 with the exact parent ranker). Native Windows, full maintenance dispatch, live discovery and downloads remain NOT RUN.

- **BIC-08 — Withhold archived workbook cells with duplicate address claims.** The bounded worksheet reader observes explicit row coordinates before reading values. Duplicate addresses cannot produce cited text, even when an occurrence is blank or contains a formula. Other explicit cells retain their exact worksheet and range; existing coordinate, visibility and row-budget gates are unchanged. Verified 42/42 direct compiled ZIP/XML cases (38/42 with the exact parent reader). Existing indexed archive projections need reindexing; native Office and live RAG remain NOT RUN.

- **Media assistant idle release — Retire only the exact observed resident.** Passive idle probes use a fresh connection handler restricted to the same attested managed text launch and port, without plain or router fallback. The process epoch, profile and exact sole listener are rechecked after the bounded probe; retirement retains the selected process handle rather than looking up a new PID-file target. Explicit swaps and normal stops retain their existing policy. Verified 30/30 direct compiled orchestration and slot-policy cases with inert native boundaries; bypassing the added admission/recheck reproduced 3/30 failures. The full process-manager type was syntax-checked only. Native Windows ownership, termination, actual idle inference and VRAM recovery remain NOT RUN.

- **BIC-16 — Compare maintenance discovery fit within the same model lane.** A positively identified alternate installed model no longer suppresses Standard fit proposals, and Standard models cannot suppress alternate fit proposals. Installed file and repository names supply the existing advisory classification, not cosmetic aliases; discovery uses its publisher capability tags. Fit and Trending remain explicitly unvalidated advisory signals; no model selection, download, runtime or AUTO authority change. Verified 7/7 direct compiled ranker cases with production lane, fit, capability and runtime assessment (3/7 on the exact parent). Full maintenance dispatch, live discovery, Windows and native inference remain NOT RUN.

- **BIC-11 — Keep timing-derived prompt counts unknown when the cache counter is malformed.** A present invalid managed cache counter cannot certify that the freshly evaluated tokens are the whole prompt. Completion also withholds earlier timing-derived input and cache figures after an ambiguous report, without removing independent output counts, rates or validated explicit totals. Genuinely absent cache counters retain compatibility. Verified 55/55 direct compiled parser and streamed completion cases (50/55 with the exact parent sources). Native Windows and live provider inference remain NOT RUN.

# PaRuX Windows handoff

The [execution plan](PARUX_EXECUTION_PLAN.md) remains the sole active backlog and acceptance record. This handoff retains recent integrated slices. The complete [prior handoff at 72eeaa5](https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/blob/72eeaa5a234f7533b2a076d9bed5f66395832979/HANDOFF.md) remains intact, including older results, commands and limitations. Do not treat historical evidence as validation of a newer build.

Windows native acceptance, including exact package lifecycle, real GPU/runtime/provider dispatch, WinUI and Playnite on hardware, remains open. Normal Chat's reviewed local Standard text paths do not establish alternate-lane consent or media rendering. The source remains PARTIAL. No signing or release is implied by any entry below.

## Recent integration notes

- **BIC-16 — Linearize shortlist results with the latest completed evidence.** The final exact ledger comparison runs under its nonblocking gate after the final scope and clock reads. An intervening failed attempt, busy ledger or invalid UTC observation cannot return stale speed rows or a review candidate. Admission, ranking policy and AUTO authority stay unchanged. Verified 31/31 compiled shortlist cases using actual catalogue, ledger, model files and comparison scope respectively with an inert launch fence (27/31 on the parent, including both newly committed failed-attempt races). Full Core/desktop dispatch, Windows and native measurements remain NOT RUN.

- **Goal-driven automation (PRX-AUTO-003) — Preserve the checkpoint when schedule Pause precedes runtime suspension.** Pausing new scheduled runs no longer prevents the current exact claim from parking its already-saved private collection when Gaming or shutdown subsequently interrupts it. A paused schedule cannot execute the parked claim; explicit resume recovers the same checkpoint without recollection, and run-scoped or Universal Stop still retires it. Verified 33/33 direct compiled schedule-store cases using real durable records and execution leases (30/33 on the parent, with all three pause-first branches reproduced). Native Windows, real Gaming and live dispatch remain NOT RUN.

- **BIC-03 — Reject shared native evidence across scenario rows.** The offline comparative coverage report checks native receipt SHA-256 across the full declared cohort for each PaRuX/peer pair. A swapped or copied receipt cannot credit independent outcomes even when used under different scenarios, including an excluded row. Independent third-provider pairs, applicable denominators, and individual operator-declared results are unchanged. Verified 18/18 focused Python checks (16/18 on the exact parent). Independent evidence is not native attestation; Windows and live provider comparisons remain NOT RUN.

- **BIC-16 — Keep measured shortlist planning in one execution-profile epoch.** A positive comparison can no longer display or recommend a shortlist when the execution profile changes during per-candidate planning or the final scope observation. Restoring settings to matching launch values does not revive that observation. Existing exact provenance, host, timing, licence and policy fences are unchanged; no runtime starts, loads or AUTO authority changes. Verified 27/27 direct compiled shortlist cases using actual catalogue, ledger, model files, comparison and scope, against an inert launch fence (25/27 with the exact parent shortlist; both profile races reproduced). Desktop presentation, full Core dispatch, native Windows and live measurements remain NOT RUN.

- **BIC-07 — Bind the optional missing-CLI repair observation to its lifecycle report.** The opt-in producer records the exact written summary length and SHA-256 in a version-2 sidecar. The standalone checker requires an explicit clean or upgrade lane, passing distinct lifecycle reports, exact candidate and run, valid restored-file identity and stable bounded rereads. Legacy sidecars cannot substantiate the scoped consistency result. Release collection and existing lifecycle gates are unchanged. Verified 33/33 standalone Python tests (26/33 test methods on the parent), 36/36 collector regressions, and the PowerShell evidence fixtures including the new exact producer binding and two refusal checks. Native Windows, repair, install and candidate artifacts remain NOT RUN.

- **Same-chat character stories — Rewrite the prose through the reviewed resident Standard model.** An explicit whole-narrative edit can use the current Model Hub selection if the exact reviewed managed model is already serving in Standard. Both Automatic and reviewed prose edits send only guidance, narrative and continuity. The existing 2,560-token cap and 2,200-character single-line prose limit remain. The reviewed path never loads or substitutes a model; neither path renders or modifies media. The result still requires the exact same-chat parent before saving a text revision. Verified 133 direct source-linked cases and 71 composed actual Core/stage/store cases with inert transport (131 and 61 with the previous admission gate restored), and Desktop C# syntax. Native Windows, real inference, Uncensored and rendering remain NOT RUN.

- **BIC-10 — Reconcile ambiguous Java and Kotlin imports incrementally.** Adding a second indexed same-language leaf can no longer leave the earlier unique dependency visible; removing the competitor restores the remaining target. An exact-source topology refresh heals old owned edges without rebuilding unchanged symbols, touching owner relations, or treating the other JVM language as a match. Verified 20/20 direct compiled xUnit and real SQLite cases (16/20 on the parent). Package/classpath resolution, compiler or LSP integration, native Windows and the 50,000-file benchmark remain NOT RUN.

- **BIC-16 — Bind measured Chat recommendations to their exact proof and model bytes.** Recommendation routing now retains the durable Active generation and full comparison digest, checks that managed provenance still matches the measured key, revision, filename, SHA-256 and size, and rechecks the full recommendation after the runtime writer is held. Different bytes under the same publisher location cannot enter the exact runtime path under the old evidence. Another comparison for the same bytes must be consulted afresh. Ordinary scoped manual routing and AUTO policy are unchanged. Verified 21/21 direct compiled consult and durable-store tests plus 6/6 composed extracted production router cases with inert runtime (2/6 for exact parent behavior); C# syntax passed. Complete Core dispatch, native Windows, model inference and live measurement remain NOT RUN.

- **Same-chat character stories — Discuss the current story with the reviewed resident Standard model.** Whole-story discussion can use the exact current managed local “Use in Chat” selection when it is already serving. The reply is read-only; the current draft and at most three recent turns remain the only context with the question. The existing 2,560-token cap and 1,600-character reply limit are unchanged. No model switch, fallback, tools, rendering or draft revision. Verified 130 direct source-linked cases and 57 composed Core/stage/store cases with inert transport (128 and 50 when the previous admission gate is restored); Desktop C# syntax passed. Full-prose Manual revision, Uncensored, native Windows inference and rendering remain NOT RUN.

- **Playnite chosen-TV startup and hot-plug — Retire in-flight evidence for a previous selection.** Startup and sign-in compare relevant identity and selection before and after each wait. Replacing the TV, removing it or changing matching history cannot reuse old presence or absence confirmations. Shutdown discards an outstanding response; bounded fallback, display aliases and hot-plug policy are unchanged. Verified 116/116 direct compiled TV probe, settings, hot-plug and sign-in cases (112/116 with the parent contract), plus Desktop C# syntax. Native Windows, Playnite and TV remain NOT RUN.

- **Media catalogue — Gate guided CUDA engine setup on dedicated memory.** The current discovery-first image, edit, video and music bootstrap plans block a new CUDA engine when NVIDIA dedicated memory is unconfirmed or below the existing minimum, including with a local music checkpoint and no suitable installed runtime. AMD and shared memory do not satisfy that CUDA gate. Existing runtimes and legacy setup remain unchanged. Verified 55/55 direct compiled planner and music cases against inert service boundaries (49/55 with the exact parent implementation). The separate service-start check, native Windows/DXGI, installation and inference remain NOT RUN.

- **Model choice — Recheck the exact warm decision after asynchronous probes.** A positive resident result cannot reuse an expired, replaced or invalidated routing memo entry. Current persisted routing inputs must still match and the existing profile revision gate remains. The ordinary current decision path runs instead when reuse is refused. Verified 14/14 direct compiled memo and filesystem cases (10/14 with the post-probe memo gate bypassed); Router C# syntax passed. Complete Core dispatch, throughput and native Windows remain NOT RUN.

- **Same-chat character stories — Revise the ending with the reviewed resident Standard model.** The bounded ending edit can use the exact current managed local “Use in Chat” selection if it is already serving. Only narrative, continuity and guidance reach that model, with the existing 1,024-token cap and 480-character single-sentence check. The opening, panels and media are unchanged. No model switch or fallback. Verified 129 direct source-linked cases and 48 composed Core/stage/store cases with inert transport (40/48 when prior ending refusal is restored); Desktop C# syntax passed. Whole-story Manual discussion, full narrative rewrite, Uncensored, native Windows inference and rendering remain NOT RUN.

- **BIC-08 — Reject ambiguous persistent identities in archived slides.** The bounded presentation reader validates the manifest's persistent slide IDs before opening slides, separately from relationship IDs and exact package parts. Missing, out-of-range and numerically duplicate IDs do not publish slide text. Distinct Strict and Transitional slides keep their package citations and manifest order. Verified 27/27 direct compiled ZIP/XML cases (20/27 on the parent). Existing archive projections need reindexing; SDK round-trip, native Office and live RAG remain NOT RUN.

- **BIC-16 — Do not withdraw a winner on an inaccessible managed library.** Recommendation recovery observes ordinary ancestors and the model leaf without a lossy Exists probe, then holds a metadata-only read while checking provenance. Missing or inaccessible library state is unknown, preserving the existing unverified retry outcome instead of asserting changed bytes. A confirmed missing leaf under an observed library or a size mismatch remains definitive. Verified 28/28 source-linked service and real filesystem checks (parent 26/28; missing-library and denied-directory regressions). No runtime launch, ACL, full suite or native Windows recovery was run, and AUTO remains unchanged.

- **Same-chat character stories — Draft a new comic with the reviewed resident Standard model.** The current reviewed local “Use in Chat” selection can serve a new comic draft when its exact attested managed Standard launch is already running. The request sends only the subject, uses the existing 4,096-token cap and exact requested panel count, and never switches models or generates images. Wrong count, stale authority or incompatible runtime cannot save the draft. Existing Automatic and single-panel behavior is preserved. Verified 129 direct source-linked cases and 38 composed Core/stage/store cases with inert transport (34/38 after restoring prior draft refusal); Desktop C# syntax passed. Whole-story Manual discussion and revisions, Uncensored, live Windows inference and rendering remain NOT RUN.

- **Interactive media previews in normal Chat — Preview the exact typed still-frame time.** The bounded MP4 review dialog now supports previewing the explicit frame mark through its existing paused, same-chat and Gaming-safe seek. Blank and invalid marks do not seek; unlike clip end preview, the exact decoded end is refused just as for frame saving. The action does not save, play or move either clip mark. Decode failure and release disable every seek control. Verified 83/83 direct compiled policy checks and Desktop C# syntax; substituting the existing clip-end resolver fails the exact-end regression (82/83). Native WinUI, actual seek/frame correspondence and export remain NOT RUN.

- **Controller glyphs — Require continuous observations during guided mapping.** The 600 ms settle uses a monotonic clock and an eligible control needs three consecutive reads without a gap over 120 ms. Invalid readings break the streak. Forwarding, Playnite and display behavior are unchanged. Verified 84/84 direct compiled mapping, preset and store cases (82/84 without the cadence fence) and Desktop C# syntax. Physical controller and WinUI remain NOT RUN.

- **Same-chat character stories — Discuss one panel with the reviewed resident Standard model.** Alongside bounded text rewrites, the exact managed local selection can answer a question about one selected panel. Existing scope and bounds remain: only that panel, the question and continuity; no other panels, whole story or prior discussion, no draft revision, rendering, load or model/provider/lane fallback. Verified 129 direct source-linked cases and 31 composed actual Core/stage/store cases with inert transport (26/31 on the parent); Desktop C# syntax passed. Whole-story Manual discussion, Uncensored, live Windows inference and rendering remain NOT RUN.

- **BIC-05 — Do not certify Ollama counts from ambiguous protocol aliases.** Case variants of usage, the three token counters, or the choice index cannot silently hide contradictory or mis-scoped evidence from buffered and streamed replies. Exact counts, visible text and unrelated extensions remain compatible. Verified 108/108 direct compiled translation checks; the exact parent passed 100/108. Native Windows, SDK and live inference remain NOT RUN.

- **Corporate access and audit — Record redacted model routing control outcomes.** Corporate now audits ordinary and reviewed local Chat selection plus tuning changes and resets as fixed Models controls. No model file, tuning values, request/response data or launch evidence are recorded, and existing permissions and reads are unchanged. Verified 125/125 direct source-linked audit, history and classification cases (119/125 on the parent). Native Windows and real endpoint dispatch remain NOT RUN.

- **BIC-16 — Retire a saved speed read when the local planning revision changes.** The on-demand speed check uses the execution-profile routing revision around exact plan resolution and the final locked ledger observation. Restoring a changed preference does not revive that observation. The final timestamp now precedes ledger selection, so a newer attempt at the observation boundary can replace an old rate or withhold it. No launch, benchmark, selection or AUTO authority is added. Verified 23/23 exact extracted service cases with real model-byte hashing, catalogue, provenance and evidence stores, actual launch descriptors and execution-profile transitions (parent 19/23; inert runtime, desktop JSON subsection excluded). Native Windows, Model Hub UI, live measurement, full suite and live hardware remain NOT RUN.

- **STL from Chat — Reject a flat sheet disguised as a closed shell.** Bounded exact-receipt topology inspection checks each welded shell’s own X, Y and Z extent. Axis-flat shells no longer count as valid even where a separate well-formed shell gives the overall mesh nonzero dimensions. Existing builder geometry and viewport edit admission are unchanged. Verified 64/64 direct source-linked geometry checks, including reference clip and stand; the six new binary cases failed on the parent. This is not a general volume, self-intersection or printability test. Native WinUI, slicer acceptance and printing remain NOT RUN.

- **Same-chat character stories — Use the reviewed resident Standard model for a visual description.** The same reviewed managed local selection can now rewrite one image-description text field with its existing 360-character bound, as well as a caption. It leaves the image, caption and other panels untouched. Exact current owner review, held file metadata and attested resident launch remain required; no load, fallback or Automatic receipt is issued. Verified 128 direct source-linked cases and 24 composed Core/stage/store cases with inert transport (19/24 on the parent); Desktop C# syntax passed. Other Manual stages, Uncensored, live Windows inference and rendering remain NOT RUN.

- **Goal-driven automation — Undo step duplication in the exact local draft.** The contextual action removes only the still-current, unchanged, unreferenced duplicate and remaps dependency indexes without affecting the priority or targets of surviving edges. It keeps edits to other steps and refuses stale card order, changed duplicate fields, new consumers or malformed graphs without mutation. Verified 80 direct Roslyn/xUnit editor and regression checks, including 11 new duplication cases. Native WinUI, saving and live workflow dispatch remain NOT RUN.

- **Media catalogue — Preserve publisher-pinned checkpoints in the finite inspection budget.** Fresh guided and live inspections prioritize size-eligible checkpoints with a valid publisher SHA-256 before hashless observation-only files, keeping size ordering within each group. A smaller pinned checkpoint no longer disappears beneath large unverifiable variants. Access, family, runtime, license, lane and download consent checks are unchanged. Verified 56/56 source-linked discovery cases with synthetic provider/HTTP inputs (baseline 54/56), including exact pinned identity in live search results and bounded spare hashless observations. Live Hub, downloads and Windows inference remain NOT RUN.

- **Same-chat character stories — Use the reviewed resident Standard model for one caption.** Model Hub's existing “Use in Chat” selection can serve a same-chat caption rewrite once that exact managed local launch is already resident. The owner review, held file metadata, Standard profile and attested launch are rechecked through inference; withdrawn or changed routes cannot publish the revision. No automatic load, model/provider/lane fallback or hash claim is added. Automatic caption receipts now show the correct Standard task role. Verified 127/127 direct source-linked cases and 18/18 composed actual Core endpoints/stage with inert transport (6/18 when prior refusal is restored); Desktop C# syntax passed. Live model/WinUI, other manual stages, Uncensored and rendering remain NOT RUN.

- **Same-chat character stories — Separate reviewed model choice from restored settings.** Only the existing owner-reviewed model write can issue the bounded in-process witness. It checks matching ordinary sidecar, mirror and current reviewed local file metadata; same-root writes and recovery retire it, while a healthy read does not. It grants no lane, file-integrity or live launch authority and does not change comic dispatch. Verified 24/24 compiled source-linked store, mirror and real filesystem checks; removing revocation caused 4 failures. Full endpoint, native Windows, manual or alternate comic dispatch and media inference remain NOT RUN.

- **BIC-16 — Do not infer a measured leader from floating-point repetition order.** The paired comparison derives weighted throughput from the exact validated token count and bounded, lossless decimal totals of round-trip decode timings instead of a binary-floating-point sum. Equivalent reordered timings project identical rates and cannot break a shortlist tie. Unrepresentable or out-of-range totals withhold advisory speed without changing the existing utility margin or AUTO. Verified 48/48 actual source-linked comparison cases (parent 45/48), including reordered ties, opposite genuine leaders and both individual and sum precision loss. Full managed suite, native Windows, live inference, Model Hub and new measurements remain NOT RUN.

- **BIC-10 — Navigate to the exact ordinary event on a distinct C# owner.** The syntax index disambiguates same-name ordinary events inside distinct qualified local types across multi-declarator field-like and accessor syntax. Explicit interface events stay separate; repeated ordinary declarations in a single owner never choose an arbitrary line. The append-only epoch refresh preserves existing file and type IDs and owner links. Verified 67/67 direct Roslyn and SQLite checks (baseline 64/67). Mixed Acornima, full VSTest, native editor, LSP and the 50,000-file benchmark remain NOT RUN.

- **Model choice — Keep text-lane selection separate from task hints.** Smart Router no longer maps prompt or task-label mentions of Uncensored or NSFW to the alternate role. Existing explicit profile and route-role handling, other classified roles, and the separately configured fallback path are unchanged. Direct source-extracted Roslyn/xUnit classifier checks: 36/36 PASS (parent 31/36); seven inert composed checks over the actual Chat scope lookup and Resolve role selection statements: 7/7 PASS (parent 5/7). Full endpoint, native Windows, real inference and comic alternate routing NOT RUN.

- **Media assistant idle release — Attribute the prescribed image run to an observed image cycle.** The owner-only receipt identifies an exact tracked image lease with a nullable boolean and requires matched start/end ownership. The watcher requires positive evidence through bounded peak, arm, release and post-release observations. This changes neither cleanup nor whole-adapter scope. Verified 38/38 direct compiled service and coordinator cases and 89/89 local PowerShell checks; the prior watcher admitted a non-image peak. Native Windows, NVIDIA, actual model unload and process-specific VRAM remain NOT RUN.

- **Same-chat character stories — Route comic caption and image-description revisions separately.** An admitted same-chat caption rewrite requests the Automatic Standard task role with an exact 280-character grammar; an image-description rewrite requests reasoning with the existing 360-character bound. Both retain the current local Automatic profile, the 512-token cap, exact field revision and observed-response receipt. Guidance is not a provider instruction. Verified 115/115 direct source-linked cases and 30/30 composed ASP.NET endpoint cases with inert inference (baseline 26/30 composed). Alternate lane routing and native Windows, live model inference and media rendering remain NOT RUN.

- **Same-chat character stories — Refuse redirected local text-lane state.** Before opening the lane marker, the comic endpoint refuses an unsupported file leaf rather than treating it as a valid owner selection or a fresh Standard default. A genuinely absent marker still defaults to Standard. This is a point-in-time guard, not atomic filesystem identity or alternate model authority. One hundred fourteen direct source-linked cases and thirty composed inert endpoint checks passed (baseline 112 and 28 respectively). Linux-specific fixtures are explicitly skipped elsewhere. Windows NTFS, live inference, alternate routing and the full suite remain NOT RUN or open.

- **Playnite chosen-TV startup and hot-plug — Require an unambiguous final live topology.** A duplicate active endpoint elsewhere in a fresh display inventory now invalidates placement admission, even when the selected TV still matches. Exact stable ID and selected endpoint remain required; inactive aliases and distinct active companions keep their behavior. The owner preference and manual selection are unchanged. Twenty-seven direct contract cases passed (baseline 26 PASS / 1 FAIL). Native Windows, Playnite, TV and controller checks remain NOT RUN.

- **BIC-15 — Refuse a higher-risk retry for a contradictory restore receipt.** A 409 response that mixes refusal with completion or snapshot evidence, or contains duplicate store labels, is unconfirmed instead of certifying that no restore ran. Existing guidance asks the operator to check local state without automatic replay. Valid typed refusal and success are unchanged. Sixty-six direct source-linked cases with inert HTTP passed (baseline 61 PASS / 5 FAIL). Native WinUI, actual restore and the full suite remain NOT RUN.

- **BIC-16 — Explain which model still needs quality evidence.** The measured shortlist separates complete ledger accounting from the promotion proof minimum so a valid undersized cohort can return the existing typed NoWinner with the exact side that needs fresh runs. It reports no winner or speed on that refusal and still rejects incomplete, duplicate and future accounting. No AUTO, proof minimum or dispatch changes. Fifty-three direct evaluator and composed source-linked cases passed (baseline 49 PASS / 4 FAIL). Full service xUnit, native WinUI and live measurements remain NOT RUN.

- **Same-chat character stories — Exchange two comic text panels in one revision.** The bounded bilingual command swaps only the selected caption and image-description pairs without shifting intervening panels. It checks the owning saved conversation, exact current parent and reference, leaves images unchanged and restores the previous version via the existing history path. One hundred forty-nine direct/source-linked cases passed, including 132 prior cases, fourteen new persisted tests and three composed cases with inert history adapters (composed baseline 0 PASS / 3 FAIL), plus Desktop source syntax. Native WinUI, actual persistence, model selection, alternate routing and rendering remain NOT RUN or open.

- **BIC-10 — Navigate to the exact ordinary property on a distinct C# owner.** The syntax index adds namespace, nested type and generic arity qualifiers for same-name ordinary properties on distinct owners in one source file, using the physical identifier line. Ambiguous owners are withheld and existing selectors and ordering are preserved. C# projection epoch 16 refreshes the archive in place without replacing file/type IDs or owner links. Sixty-four direct Roslyn/SQLite cases passed (baseline 61 PASS / 3 FAIL). Mixed Acornima, native editor, LSP, 50,000-file benchmark and full suite remain NOT RUN.

- **Same-chat character stories — Show the roles recorded for each comic text stage.** Accepted responses can now carry bounded requested and resolved roles and an explicit Standard-role fallback flag. Desktop checks the exact request, expected stage, safe model/backend and same-conversation ownership before recording and displaying this evidence. Missing or contradictory data does not become a role. No profile, speed, dispatch or lane authority changes. Seventy-five direct focused cases, 104 source-linked regressions and 28 composed inert endpoint checks passed (endpoint baseline 23 PASS / 5 FAIL), plus Desktop source syntax. Native Windows, real inference, alternate lane, image and video remain NOT RUN or open.

- **Media catalogue — Retire live search on an observed local pause.** Gaming or offline mode now fences remaining spelling, repository and file inspections, withholds partial results and refuses to cache or save them at the next checked boundary. A quick resume cannot complete the retired attempt. Existing Internet consent remains in force; this does not preempt a call already in flight or promise atomicity. Fifty-four direct temporary-store and source-linked cases with inert publisher data passed (baseline 50 PASS / 4 FAIL). Windows, live Hub and the full suite remain NOT RUN.

- **BIC-08 — Avoid indexing unresolved alternate DOCX representations together.** The bounded archived reader omits canonical markup-compatibility AlternateContent rather than pretending either version was rendered. It records an omission note after validated parsing, preserves ordinary text and exact archive citations, and still checks malformed XML, depth and cancellation. Eleven direct source-linked cases passed (baseline 9 PASS / 2 FAIL). Reindex existing archived projections. Native Windows, real indexing and RAG inference remain NOT RUN.

- **BIC-07 — Prepare an opt-in missing-file MSI repair observation.** The existing disposable Windows harness can check repair of only the installed CLI after exact candidate admission and successful install. It verifies the absent probe, restored bytes, candidate identity and installed/state sentinels. The separate observation does not grant current schema-5 release credit; default operations are unchanged. Seven inert repair cases, one guarded-order check and existing PowerShell evidence regressions passed. The baseline lacks the helper. Native MSI repair, installation, UAC, artifact and Windows lifecycle remain NOT RUN.

- **Same-chat character stories — Record the backend of the exact comic text reply.** The accepted Core response may report CUDA or Vulkan only with a safe basename from the observed managed launch. The owned same-chat assistant reply retains that optional backend for display. Legacy, invalid or unrelated receipts cannot imply one. This adds no lane, role-selection, device or speed claim and does not change model dispatch. Sixty-four focused cases, 104 source-linked regression cases and 28 composed inert endpoint cases passed (endpoint baseline 24 PASS / 4 FAIL), plus Desktop source syntax. Native WinUI persistence, real inference, rendering and alternate execution remain NOT RUN or open.

- **BIC-16 — Require coherent usage throughout one measured completion.** Newly captured local model samples refuse malformed or contradictory explicit completion-token counts, not just conflicts in usage-only frames. Missing inline counts remain compatible; a capped result still needs terminal usage and exact timings. Existing measurements are not retroactively recertified. Forty-nine direct source-linked cases passed (baseline 43 PASS / 6 FAIL), including two retained runtime captures. No routing, selection or AUTO authority changed. Live inference, native Windows and the full suite remain NOT RUN.

- **BIC-13 — Specify per-stage Chat routing acceptance.** The canonical lighthouse scenario now checks ordinary quick/reasoning text, the Standard draft and selected-panel discussion, plus an explicitly selected compatible alternate and an unavailable or withdrawn selection. It separates exact text receipts from future panel and clip receipts, checks no dispatch or substitution on refusal, and retains the generalist Chat design. Three document structure assertions passed (baseline 0 of 3); this does not implement a route or report any runtime result. Alternate execution and native acceptance remain open.

- **BIC-07 — Reconcile the MSI guide with its locked runtimes.** The guide names the current CUDA 13.5 and Vulkan payloads, separates Vulkan staging from NVIDIA text selection and records the serving executable/build, backend, adapter and driver needed for native acceptance. It identifies MSI repair as NOT RUN rather than implying lifecycle coverage. Two direct lock/guide/bootstrap checks passed (baseline 1 PASS / 1 FAIL). No package, bootstrap or runner behavior changed; MSI lifecycle and native inference remain NOT RUN.

- **Goal-driven automation — Review expanded input before workflow queueing.** The Run dialog reports the first affected saved step, without echoing input or sending an invalid request. Both legacy and receipt-aware paths use the exact reviewed input snapshot. Core validation, queues, permissions and external actions are unchanged. Ninety direct and source-linked checks passed (baseline adapter 84 PASS / 6 FAIL), plus Desktop source syntax. Native WinUI, live queueing and the full suite remain NOT RUN.

- **Same-chat character stories — Save both panel text fields in one revision.** The contextual editor loads both existing fields and saves one parent-linked same-chat draft or nothing. It preserves other panels, images and the prior restorable draft, checks exact draft and reference, and performs no inference. One hundred thirty-two direct and source-linked cases passed, including 118 existing, eleven new source cases and three composed checks with inert history adapters. Desktop source syntax passed. Native WinUI, actual persistence, rendering, alternate routing and the full suite remain NOT RUN or open.

- **BIC-16 — Recover text discovery after a wall-clock rollback.** Exact and broad lookups no longer wait on inconsistent future attempt or cooldown metadata. Fresh observations repair future first-seen timestamps without changing owner decisions; exact lookups cannot preserve future broad or capacity observations. Valid success cooldowns and bounded Retry-After remain in effect. Sixty-six direct source-linked cases with temporary storage and inert providers passed (baseline 59 PASS / 7 FAIL). Live Hub, inference, full suite and Windows remain NOT RUN.

- **BIC-10 — Navigate to exact C# extern alias declarations.** The syntax index qualifies namespaces and uses the physical identifier line. It omits overlapping declarations instead of guessing and does not resolve references or change call edges. An append-only C# projection refresh preserves existing entities and owner links. Sixty actual Roslyn/SQLite cases passed (baseline 56 PASS / 4 FAIL). The unrelated Acornima fixture, full suite, native editor, LSP and 50,000-file benchmark remain NOT RUN.

- **BIC-16 — Reject ambiguous implicit managed model paths.** The automatic library inventory recognises GGUF extension casing consistently, withholds case-alias collisions and skips reparse-point files or a directly linked root. Independent names and existing explicit registrations remain eligible. Seven direct temporary-file and source-linked cases passed (baseline 3 PASS / 4 FAIL). No launch, lane or authority changes; this is not an atomic path-identity guarantee. Native Windows and real router inference remain NOT RUN.

- **BIC-06 — Require distinct declared runs for DPI acceptance.** The offline checker admits one valid, distinct declared TRX run per scale alongside each exact theory and bounds observation. Duplicate, missing, empty and malformed run IDs are refused without disclosure. Sixteen PowerShell synthetic matrices passed; the baseline accepted four forbidden cohorts. This is not a host independence attestation. Native Windows DPI remains NOT RUN.

- **Media catalogue — Recover discovery after a wall-clock rollback.** A future attempt or incoherent deadline cannot suppress manual or automatic refresh. An inspection dated in the future cannot be reused after the clock correction. Valid minimum and scheduled cooldowns, offline behavior and download authority are unchanged. Fifty source-linked service/store/protocol cases passed with an inert provider (baseline 46 PASS / 4 FAIL); live Hub and native Windows remain NOT RUN.

- **Goal-driven automation (PRX-AUTO-001…004) — Reject contradictory step routing receipts.** Stage projection, recovered extraction and draft checks now agree that a reported Standard fallback cannot be paired with an explicit non-Standard role. Legacy absent traces retain compatibility without additional proof. No permissions, hosts or dispatch behavior change. Forty-two cases passed with the source-linked pipeline and inert worker (baseline 37 PASS / 5 FAIL); native Core, model inference and Windows remain NOT RUN.

- **BIC-15 — Keep backup rejection text out of restore receipts.** Known client rejections show fixed, safe guidance; unexpected HTTP outcomes remain unconfirmed. Arbitrary rejection text is not copied into the UI or interpreted as rollback. Typed success, exact compatibility refusal and the existing server rollback path are unchanged, with no added retry. Sixty-one source-linked client, receipt and presentation cases passed with inert HTTP (baseline 53 PASS / 8 FAIL). Native WinUI and real restore remain NOT RUN.

- **Video — Bind encoded output checks to the reviewed SHA-256.** The optional expected digest checks exact input bytes before decoding and reports a mismatch without decoder evidence. It composes with the final digest, cadence and audio checks, and changes no legacy report when omitted. Eighteen fixture probes passed using local ffmpeg and ffprobe on synthetic Linux clips; the baseline did not accept the new binding parameter. This does not certify the renderer or artifact origin. Model rendering and Windows remain NOT RUN.

- **Same-chat character stories — Replace saved comic prose without inference.** An explicit bilingual, bounded one-line command saves the supplied prose as an exact same-chat revision. Title, continuity, panels, image references and the previous version are retained. The existing text restore applies, active discussion is rebound, and malformed, stale, attached or skill-bearing requests cannot mutate the draft. One hundred two direct and source-linked cases with inert adapters passed (baseline 91 PASS / 11 FAIL), plus Desktop source syntax. Native WinUI, history persistence and rendering remain NOT RUN.

- **BIC-08 — Preserve searchable identifiers and layout separators in archived DOCX.** The bounded body reader keeps positional tabs as separators and visible nonbreaking hyphens as searchable plain hyphens. Strict and transitional fixtures preserve namespace isolation, removed-revision exclusions and archive citations. Eight direct source-linked cases passed (baseline 6 PASS / 2 FAIL). Existing archive projections need reindexing. Windows, actual indexing and RAG inference remain NOT RUN.

- **BIC-16 — Reject invalid text in saved discovery catalogues.** The shared text/media snapshot reader validates the bounded bytes before parsing, without silently replacing malformed Unicode. It retains valid UTF-8 input, supported UTF-8/16/32 byte-order marks in either applicable order and literal replacement characters. Thirteen source-linked temporary-file cases passed (baseline 7 PASS / 6 FAIL). No live Hub, model transfer, runtime or native Windows tests were run.

- **Media assistant idle release — Keep independent cleanup results after step cancellation.** A cache callback cancelling its own operation no longer skips the 4B assistant cleanup, and a cancelled assistant callback preserves any observed cache acknowledgement. A cancelled shared cycle or Gaming still fences subsequent work, with no added retries. Thirty-three source-linked service/coordinator cases passed with inert hooks (baseline 31 PASS / 2 FAIL). Native process and Windows VRAM behavior remain NOT RUN.

- **Playnite chosen-TV startup and hot-plug — Require uninterrupted placement observations.** The passive Startup and HotPlug modes reset their three-second on-target dwell after a missing observation gap longer than one second, an invalid or nonmonotonic clock, or an off-target sample. Existing exact process and companion-display checks are unchanged, with no launches or configuration writes. Thirty-nine PowerShell fixture and syntax assertions passed; the baseline reproduced false success on a delayed sample. Native Playnite, TV and Windows remain NOT RUN.

- **Same-chat character stories — Bind the local draft schema to the accepted panel count.** The drafting endpoint passes the exact validated count as the minimum and maximum array length and limits ordinals to that range. Unsupported counts stop before selection; the final parser still validates exact order and field content. One hundred four direct and source-linked cases passed (baseline adapter 97 PASS / 7 FAIL), plus 28 composed inert endpoint checks and source syntax. Routing authority is unchanged; native schema handling, Windows inference and rendering remain NOT RUN.

- **BIC-11 — Bind managed tokenizer evidence to the requested model.** The per-text tokenizer and rendered prompt counter reject contradictory or malformed non-null returned model identities against the exact sent alias. A refused per-text count cannot enter cache. A matching alias or older response without model evidence retains compatibility. Fifty-four source-linked cases with inert HTTP passed (baseline 46 PASS / 8 FAIL). External payloads and generation stay unchanged. Native runtime, Windows and MCP were NOT RUN.

- **Corporate access and audit — Keep the category while paging verified history.** A chosen redacted category remains selected under the same checkpoint, including when a page has zero matches. The owner can still clear it. Fresh verification and view retirement reset it. This adds no read, persisted setting or mutation and does not change totals or authorization. One hundred fourteen focused and source-linked cases passed (baseline adapter 112 PASS / 2 FAIL), plus Desktop source syntax. Native WinUI and owner HTTP remain NOT RUN.

- **BIC-09 — Show the full admitted review snapshot totals.** The read-only published finding diff shows blocks, additions and removals, excluding context and EOF markers. Text, side and line-range filters leave the original summary intact. It does not read a new Git diff or change Apply. One hundred fifty-eight direct and source-linked cases passed (baseline adapter 153 PASS / 5 FAIL), plus Desktop source syntax. Native WinUI remains NOT RUN.

- **BIC-05 — Preserve the Ollama random seed option.** The Ollama Chat and Generate translator now forwards an explicit random seed sentinel without changing deterministic seeds, omitted defaults, maximum token bounds or dispatch authority. Other invalid values still fail before dispatch. Forty-one source-linked translation and regression cases passed (baseline 39 PASS / 2 FAIL). Live Ollama SDK, downstream model behavior and Windows remain NOT RUN.

- **Interactive media previews in normal Chat — Inspect the selection midpoint.** The contextual action seeks within an exact, bounded span without rounding the preview position to a saved mark. The existing pause, current-chat and Gaming guards apply. Neither marks nor export state changes. Seventy-four direct and source-linked cases passed (baseline adapter 70 PASS / 4 FAIL), plus Desktop source syntax. Native WinUI, decoder, playback and export remain NOT RUN.

- **STL from Chat — Place ruler points from the keyboard.** The active contextual ruler has a focusable point control and a visible crosshair. Arrow keys move the crosshair, while Enter or Space selects a point using the same scope and projection checks as the pointer. The original model and hole-edit behavior are unchanged. Forty direct/source-linked geometry and regression cases passed (baseline adapter 36 PASS / 4 FAIL), plus Desktop source syntax. Windows keyboard, focus, touch, screen reader and printing remain NOT RUN.

- **BIC-07 — Reject all acceptance claims using the same report file.** The collector invalidates each affected MSI or Corporate claim, including the first claim read, for a reused path or hard-linked file. It clears affected receipt evidence while leaving independent lanes eligible. Seventy-five offline collector, inventory and MSI evidence tests passed (baseline 72 PASS / 3 FAIL). Host independence is not established; real reports, Windows and installers remain NOT RUN.

- **BIC-16 — Honor available RAM in Model Hub fit estimates.** The shared estimator now caps its existing conservative budget by observed available system RAM, matching the first-model advisor without applying another reserve. CPU, shared-GPU and offload options can no longer claim unavailable measured memory. Dedicated GPU sizing, load-time admission and authority are unchanged. Thirty-nine direct estimator, contract and KV/cache checks passed (baseline 34 PASS / 5 FAIL); live Windows counters and runtime admission remain NOT RUN.

- **Same-chat character stories — Show only that reply's model evidence.** The Advanced explanation and Simple footer use the latest comic response, not a stale ordinary route or today's picker choice. They show its exact same-chat local model when recorded, or explicitly say it was not recorded. No profile, reason or speed is inferred. Fifty direct and source-contract checks passed (baseline adapter 41 PASS / 9 FAIL), plus Desktop source syntax. Native WinUI, inference, rendering and alternate-lane execution remain NOT RUN or open.

- **BIC-08 — Preserve visible-only archived XLSX citations.** The bounded workbook reader excludes explicitly hidden rows and the union of hidden column ranges. Visible explicit and inferred cells retain their exact coordinates and nested archive path. Uncertain column visibility omits only that sheet with a note. Fifty-nine source-linked Office reader and SDK fixture cases passed (baseline 54 PASS / 5 FAIL). Existing archives need reindexing; standalone reading is unchanged. Windows, index integration and RAG inference remain NOT RUN.

- **Goal-driven automation (PRX-AUTO-001…004) — Inspect downstream impact in a workflow draft.** The per-card view separates direct consumers from indirect-only consumers, deduplicates shared descendants and uses current draft order. The read-only display refreshes with dependency edits and retires when the editor redraws. Eighty-six direct and source-linked checks passed (baseline adapter 82 PASS / 4 FAIL), plus Desktop source syntax. It neither saves nor starts anything. Native WinUI, focus and Core were NOT RUN.

- **Same-chat character stories — Do not override a queued one-shot model with comic inference.** Normal Chat stops an inferred comic turn when it observes an exact ordinary-text model waiting and explains how to use it. It keeps the selection queued and leaves model-free edits and restores available. The picker explains this scope. One hundred five direct and source-contract checks passed (baseline 102 PASS / 3 FAIL), plus 28 composed inert endpoint checks and Desktop source syntax. This is a pre-dispatch observation, not an atomic lease. No alternate lane or forced comic model is enabled; native WinUI, inference and rendering remain NOT RUN.

- **BIC-16 — Compare candidate latency before averaging repetitions.** The paired comparison applies the published completion and first-token margins to validated equal-sized totals. This avoids rejecting an exact boundary or accepting an overage rounded away by a floating-point average. Forty-three source-linked evaluator and evidence-validation cases passed (baseline 40 PASS / 3 FAIL). No change to authority or admission; actual comparison endpoints, inference and Windows remain NOT RUN.

- **BIC-10 — Navigate to an exact C# generic method type parameter.** The syntax index qualifies the owner, method name and arity; it retains physical lines and omits uncertain same-arity overloads and partial declarations. The C# projection refresh appends new rows without replacing entities or links. Fifty-five direct Roslyn/SQLite cases passed (baseline 51 PASS / 4 FAIL). The unrelated Acornima fixture, full suite, Windows editor, LSP and 50,000-file benchmark remain NOT RUN.

- **Interactive media previews in normal Chat — Select the whole MP4 timeline.** In an active exact review, one action sets the start to zero and the end to the greatest whole millisecond no later than the decoded duration. The same chat and Gaming guards apply. It starts no playback, export or save, and long selections keep existing preview-only limits. Sixty-seven direct and source-linked cases passed (baseline adapter 62 PASS / 5 FAIL), plus Desktop source syntax. Native WinUI, decoder, playback and export remain NOT RUN.

- **BIC-10 — Navigate to the exact C# generic type parameter declaration.** The syntax index qualifies the containing namespace and type arity and uses the physical identifier line. It exposes no parameter attributes or constraints and omits ambiguous repeated declarations within a file. The append-only C# projection refresh preserves existing IDs and owner links. Fifty direct Roslyn/SQLite cases passed (baseline 47 PASS / 3 FAIL); one unrelated Acornima-dependent fixture, native Windows, LSP and 50,000-file timing remain NOT RUN.

- **BIC-05 — Translate bounded Ollama sampling penalties.** The Chat and Generate request adapters accept and advertise frequency and presence penalties, forward valid numbers unchanged, leave null defaults alone and reject invalid values before dispatch. Model, residency and authorization behavior do not change. Thirty real source-linked request translation and capability tests passed (baseline 19 PASS / 11 FAIL). Live Ollama SDK, downstream model behavior and Windows remain NOT RUN.

- **BIC-16 — Show single-model Discover throughput from validated repetitions.** The current exact saved sample yields the weighted rate directly from generated token counts and decode durations. Required stored aggregate validation remains, but its tolerance cannot perturb the displayed value. Capped or unusable latest data cannot show an older speed. One hundred eighty-nine direct projection, policy and inert JSON cases passed (baseline 182 PASS / 7 FAIL), plus source syntax. Real ledger integration and Windows inference remain NOT RUN.

- **BIC-08 — Exclude removed revision text when indexing an archived DOCX.** The bounded body reader skips deleted and moved-away Word subtrees without relaxing XML size, depth, cancellation or validation. Inserted, moved-in and following text and the virtual archive citation remain available. Six source-linked reader, sink and fixture tests passed (baseline 4 PASS / 2 FAIL), covering the Strict and transitional variants. Existing projections need reindexing. Real archive integration, Windows and inference remain NOT RUN.

- **Same-chat character stories — Insert one text panel at an exact position.** The bounded normal-Chat command keeps the prose, references and original saved draft intact. It adds one distinct caption and image description and renumbers only the later rows of the new text draft. Existing rollback and restore still apply; no image is moved, reused or generated, and no button or inference path is added. One hundred three focused and composed inert cases passed (baseline adapter 91 PASS / 12 FAIL), plus Desktop source syntax. Native WinUI, actual persistence and rendering remain NOT RUN.

- **BIC-16 — Bind the Discover speed display to the current Core verification window.** Core records a UTC verification at the locked exact-sample observation. Desktop accepts a measured or capped receipt only if that timestamp belongs to the current same-host request interval and is not before the historical measurement. An old Core response cannot appear freshly checked; a historic measurement newly verified still can. This is a timestamp check, not a cryptographic replay guarantee. One hundred eighty-two direct/source-linked policy, projection and inert JSON cases passed (baseline adapter 174 PASS / 8 FAIL), plus source syntax. Real endpoint/ledger integration and Windows inference remain NOT RUN.

- **BIC-07 — Keep Windows package evidence runs separate across all lanes.** Otherwise-passing MSI clean, MSI upgrade and Corporate lanes may not reuse a run token, even with another timestamp or an otherwise matching Corporate wrapper. Only affected lanes fail and incomplete lanes do not disqualify an independently passing lane. No raw token is emitted. Seventy-three offline Python tests passed (baseline reproduced three failures across two tests); real installers, Windows and host independence remain NOT RUN or NOT VERIFIED.

- **STL from Chat — Inspect the underside with the projected ruler.** The contextual preview adds a bottom view with X preserved and Y mirrored, keeps pan and zoom, and resets prior ruler points when the projection changes. It measures projected distances only. Hole picking is still top-only and the original STL is unchanged. Thirty-six focused and regression cases passed (baseline 33 PASS / 3 FAIL), including pixel/ruler agreement at both zoom limits and generated reference shapes; Desktop source syntax passed. Native WinUI, touch, slicing and printing remain NOT RUN.

- **Goal-driven automation (PRX-AUTO-001…004) — Undo an exact reviewed input replacement in the draft.** The operation restores only the original upstream input at its previous position, preserving card text and unrelated edges. Changed ordered graphs retire the review; attempting undo consumes it. It does not save, change permissions or start a run. Eighty-one direct and source-linked checks passed (baseline adapter 70 PASS / 11 FAIL), plus source syntax. Native WinUI, focus, Core and workflow dispatch remain NOT RUN.

- **Controller glyphs — Require an observed layout and neutral state while learning.** The opt-in wizard no longer assigns a control from a changed layout, simultaneous new digital presses, or an axis/hat value fabricated as neutral after an unavailable observation. Other valid controls can still be learned; raw diagnostics and forwarding keep their prior behavior. Seventy-nine focused and regression cases passed (baseline 67 PASS / 12 FAIL), plus source syntax on the three Desktop files. Physical controller, Windows and Playnite remain NOT RUN.

- **BIC-16 — Compare performance from the validated repetitions.** The candidate decision computes completion latency, first-token latency and weighted decode speed from the admitted sample rows. The aggregate tolerances still validate saved evidence, but can no longer turn a missed margin into a win or split a throughput tie. Authority and proof schema are unchanged. Thirty-eight direct source-linked cases passed (baseline 33 PASS / 5 FAIL). Physical Windows inference and repeatable paired-model measurements remain NOT RUN.

- **BIC-16 — Require coherent license declarations in GGUF discovery.** The exact and broad publisher paths compare the complete bounded observed tag list, not the persisted prefix, with the card declaration. Conflicting, malformed or ambiguous declarations refuse that repository; an independent broad Trending candidate can still appear. Unknown and coherent multi-license/custom terms keep the existing review policy. Fifty-one direct parser and inert HTTP cases passed (baseline 38 PASS / 13 FAIL). Existing cached proof is not re-attested; lane, download and AUTO authority are unchanged. Live Hub, Windows, model transfer and inference remain NOT RUN.

- **Video — Require the planned clock and dimensions at clip submission.** The shared new/resumed callback rechecks every declared width, height, length and rate after companion resolution and preflight, before notifying the submission observer or queueing the clip. This includes the separate LTX conditioning clock and fixed Wan 14B native rate. Missing, changed or malformed literals refuse submission; existing exact input-image checks remain. Fifty-one direct and source-linked cases passed (baseline adapter 39 PASS / 12 FAIL), plus source syntax. Windows, actual runtimes/models, rendering and encoded output remain NOT RUN.

- **Same-chat character stories — Route discussion of a selected panel independently.** An exact panel question chooses the bounded local Automatic text stage while whole-story discussion retains the reasoning stage. The saved Chat profile and admission boundaries remain intact, as does the response grammar; no provider, lane, attachment, or rendering authority changes. Ninety-eight direct and thirty-one inert composed endpoint cases passed (baseline 95/98 direct, 30/31 composed). No Windows inference, WinUI, panel rendering or alternative lane verification was run.

- **BIC-08 — Keep spreadsheet annotations out of cell-value citations.** The streaming OpenDocument reader skips annotations without disabling bounds or cancellation. A comment-only cell is not treated as a value, a comment cannot replace a stored formula result, and a table nested in a comment cannot modify worksheet positions. Nine real source-linked extractor cases passed on synthetic ZIPs (baseline 7 PASS / 2 FAIL), including repeated coordinates and ODT/ODP regressions. Existing projections need reindexing. Native Windows, real documents and RAG inference remain NOT RUN.

- **BIC-08 — Index bounded stored ODS scalars that have no displayed text.** Visible cell formatting takes precedence. Explicit numeric, boolean and string values from the worksheet retain their exact logical coordinates, including repeated runs; a stored formula result is labeled without evaluating or indexing the formula. Malformed, unsupported and covered cells do not gain fallback text, and over-limit stored text marks extraction truncated. Seven focused real extractor/sink cases passed on synthetic ZIPs (baseline 5 PASS / 2 FAIL), including ODT/ODP and repeated-coordinate regressions. Existing projections need reindexing. Native Windows and real RAG inference remain NOT RUN.

- **Interactive media previews in normal Chat — Align the selection end to the playhead.** The range editor can set either anchor at the observed playhead, preserving the original duration and refusing underflow or an out-of-range position without changing either mark. Existing chat and Gaming checks remain in place. Sixty-two direct range and movement cases passed (baseline adapter 58 PASS / 4 FAIL), and Desktop source syntax passed. No rendering, export, or playback was performed; native WinUI remains NOT RUN.

- **Same-chat character stories — Restore title-only and continuity-only revisions.** The previous-text command and contextual restore now support the exact stored parent after either metadata edit. A combination of metadata and narrative or panel changes, or both metadata fields changed together, does not match the shipped operation and is refused. Existing lineage, reference and rollback guards are unchanged. Ninety-one focused and inert composed cases passed (baseline 86 PASS / 5 FAIL). Native WinUI, actual persistence and rendering remain NOT RUN.

- **BIC-13 — Honor voice stage deadlines and settle consecutive playback failures.** A reply returned after the linked deadline cannot start speech. A playback adapter returning after its deadline cannot erase a failed turn, and a successful Chat result alone no longer resets repeated playback failures. Completed or deliberately interrupted playback resets the streak. Thirty-nine direct state-machine cases passed with inert adapters (baseline 35 PASS / 4 FAIL), including deadline and playback recovery cases. Microphone, TTS, Gaming on Windows and native inference remain NOT RUN.

- **BIC-09 — Filter the published diff by change direction.** Read-only review can restrict literal matches (or choose all changes with no query) to either additions or removals, while retaining each matching block and its context. The direction composes with the reported-range toggle and resets with Clear. It does not refresh Git or change Apply. One hundred fifty-three direct and source-linked cases passed, with five relevant failures on the prior code via a test-only old-behavior adapter. Desktop syntax passed; native WinUI and task acceptance remain NOT RUN.

- **Same-chat character stories — Edit the shared comic continuity notes from normal Chat.** A bounded literal English or Italian instruction updates only the current saved draft’s shared notes and can be used in that exact discussion. The selected character reference, old draft, prose, panels and existing images remain intact. Invalid input, stale or duplicate parents and failed checkpoint do not publish. Eighty-six direct and inert composed cases passed (baseline 78 PASS / 8 FAIL), plus source syntax. No inference or render path changed; Windows UI and real persistence remain NOT RUN.

- **BIC-16 — Do not combine throughput evidence from different completions.** Dispatched benchmark messages now require compatible exact completion IDs when the runtime declares them. A mismatched terminal frame or a malformed/case-aliased identifier cannot certify a sample; diagnostics never include the ID. Captured stop and length streams and legacy no-ID responses retain existing handling. Thirty-nine direct parser and bounded SSE regression cases passed with real xUnit assertions (baseline 32 PASS / 7 FAIL). This did not run Windows inference or change routing and promotion authority.

- **Playnite chosen-TV startup and hot-plug — Observe the compound TV/companion transition.** The opt-in passive lane requires an exact active companion alias at baseline, one new display and that one removal within three seconds, and a stable positioned Fullscreen process while the same PaRuX instance remains present. Wrong, returning, late or multiple displays cannot qualify; no app or preference is touched. Thirty-four offline PowerShell fixture and wiring checks passed (twenty existing baseline checks), and the native entry correctly reported NOT RUN on Linux. Physical TV, Windows launch attribution and controller acceptance remain NOT RUN.

- **Media catalogue — Refuse ambiguous publisher file pins.** The revision tree requires consistent declared lengths and digests, rejects duplicate or case-aliased identity fields, and cannot expose an earlier page on a subsequent refusal. Existing coherent LFS metadata and no-pin ordinary rows remain supported. Forty-one direct parser, inert HTTP pagination and admission regressions passed (baseline 30 PASS / 11 FAIL). Prior catalogue evidence, live provider and Windows acceptance were not reverified.

- **Goal-driven automation — Replace one direct input without losing its priority.** The dependency editor lets the owner select an existing input and an unused earlier card. The exact ordered review and card identities must still match. Only that edge changes at the same ordinal; no other edge, card, persistence, or execution changes. Sixty-nine direct and source-linked cases passed, including fifteen new cases, plus Desktop source syntax. The prior editor with a test-only no-action compatibility adapter failed five of those cases. Native WinUI and Core dispatch remain NOT RUN.

- **Same-chat character stories — Rename a comic from normal Chat.** A bounded literal Italian or English title updates only the current saved comic as a new parent-linked revision. The previous draft, prose, continuity, panels and existing images are preserved. Incompatible input, invalid or unchanged title, ambiguous parent, changed reference or failed checkpoint cannot publish. Seventy-eight direct and inert composed cases passed (baseline 66 PASS / 12 FAIL), plus Desktop source syntax. No inference or render path changed; Windows UI and real persistence remain NOT RUN.

- **BIC-07 — Require the individual-member receipt at Corporate acceptance.** The current wrapper and offline collector both require boolean confirmation of ZIP member hashes in the exact summary. Omitted, null, false or coerced values cannot substitute; an older matching wrapper or sound MSI evidence does not make the Corporate lane pass. Twenty-seven offline PowerShell receipt checks and thirty-one Python collector tests passed; the previous readers accepted the new refused fixtures. Native Windows and real packages remain NOT RUN.

- **BIC-07 — Verify Corporate Portable member bytes before extraction.** After binding the outer ZIP and matching its entire central directory to the manifest, the exact lane streams each listed member through one bounded buffer and compares its length and SHA-256 before unpacking anything. An expanded size budget bounds the check. Twenty-nine synthetic ZIP checks passed, including a same-size mismatch accepted by the baseline and valid empty and multi-read files. The summary distinguishes member verification from native acceptance. Real artifacts, signing and Windows remain NOT RUN.

- **STL from Chat — Count separate closed surface shells.** The exact original STL uses the existing bounded manifold and winding validation before connecting verified face corners. Unavailable or failed topology produces no shell count. The localized inspection does not count printable parts or certify geometry intersections. Fifty-one direct and source-linked cases passed, including generated phone stand and cable clip regressions, plus Desktop source syntax; the previous status-only behavior failed four of five affected cases. Native WinUI, slicer and printing remain NOT RUN.

- **BIC-16 — Preserve complex-task routing when the answer format is simple.** Automatic rank and resident-model reuse now share word-bounded Italian and English demand signals, retaining deliberate stems and respecting Unicode word parts. A request for brevity does not discount an explicit complex task. Sixty-five direct ranker and trivial-pool cases passed with real xUnit assertions (baseline 54 PASS / 11 FAIL). No change to model lanes, authorization, measured throughput or saved settings. Native Windows and inference remain NOT RUN.

- **Same-chat character stories — Restore the exact previous comic draft by text.** The current same-chat parent becomes a new text-only revision, including within its current discussion; older drafts and images stay unchanged. Attachments and one-time skills cannot borrow the local restore path, and a failed checkpoint leaves the current draft intact. Sixty-six direct and inert composed cases passed (baseline 59 PASS / 7 FAIL). Native WinUI, physical persistence and comic rendering remain NOT RUN.

- **BIC-10 — Require exact fixed-corpus language evidence.** The opt-in 50,000-file runner checks the actual graph for every applicable JavaScript, TypeScript and Python plant and asserts no rebuild or file changes on a no-op sync. Thirty-six offline proof-reader cases passed, with differential fixtures showing previous acceptance of missing or counted-too-low evidence, and C# source syntax passed. The native Windows 50,000-file benchmark and LSP remain NOT RUN.

- **Video — Check actual decoded frame cadence as an opt-in acceptance gate.** The bounded same-probe timestamp sequence must increase and stay within one stream tick of the planned cadence anchored at the first timestamp. Sixteen checks passed with local FFmpeg and ffprobe on synthetic MP4s, including an irregular clip that still passes the aggregate checks, and combined audio/cadence. No model or runtime was exercised; Windows rendering and perceptual sync remain NOT RUN.

- **Media catalogue — Refuse conflicting publisher license declarations.** Complete card and tag evidence must identify the same bounded license, without a first-value choice or case-aliased properties. Newly conflicting metadata retires the affected previous offer without inspecting model files. Older validators cannot renew the prior proof. Twenty-three direct parser, policy, service and catalogue/store cases passed with an inert provider (baseline 12 PASS / 11 FAIL). Live Hugging Face and Windows remain NOT RUN.

- **Same-chat character stories — Route ending-only edits as a distinct stage.** The existing managed local Automatic profile is preserved. The bounded reply grammar and token budget apply only to the ending stage, and the worker sees only guidance, narrative and continuity. Valid final-sentence replacements preserve the other text and panels; invalid replies or a changed lane cannot publish. Ninety-five direct and thirty-one composed inert endpoint checks passed (baseline 94/95 direct and 28/31 composed). No lane authority changes. Native Windows inference and comic rendering remain NOT RUN.

- **BIC-06 — Bind DPI observations to the exact native test case.** The checker requires the pinned xUnit adapter’s theory method and argument identity, including label and configured bounds, and checks every window phase against that case. Duplicate or malformed theory rows cannot substitute for missing coverage. Twelve offline PowerShell fixture checks passed (baseline 7 PASS / 5 FAIL). Native WinUI, FlaUI and Windows DPI execution remain NOT RUN.

- **Same-chat character stories — Discuss one numbered panel from normal Chat.** The current saved draft, same-chat reference, request and ordinal must match. Only the question, selected panel text and continuity reach the existing local managed worker. This is read-only and does not add context to whole-story discussion, generate pictures, change any draft or contact a provider. Ninety-four direct and twenty-eight composed inert endpoint checks passed; the previous behavior failed eight direct cases and one composed case. Native WinUI, inference and image rendering remain NOT RUN.

- **BIC-16 — Require dispatched performance messages without provider errors.** Custom event timing frames and completion markers cannot certify speed. Dispatched provider errors fail closed without repeating provider details. The compatible physically terminated native completion at EOF remains valid, along with captured stop and token-capped responses. Thirty-one direct parser and regression cases passed, including two captured Qwen streams; baseline 19 PASS / 12 FAIL. Historical evidence and AUTO authority are unchanged. Native Windows measurement remains NOT RUN.

- **Goal-driven automation — Undo an unedited intermediate step.** The current draft can remove the exact inserted card and reconnect the original predecessor at the same input ordinal. Undo refuses changed topology or any text or role edits to the added card and preserves edits to other cards. Nothing is saved or queued. Fifty-four direct and source-linked editor checks passed, including ten new cases; Desktop source syntax passed. Native WinUI and Core dispatch remain NOT RUN.

- **BIC-16 — Explain hardware fit using the admitted backend in both model pickers.** Discover and Simple Chat use the same normalized estimate for GPU offload and CPU-only fit rather than a legacy detection flag. A coherent legacy UMA-only inventory does not count reserved system RAM as independent VRAM; a valid legacy CUDA total still helps when the inventory is unavailable. One hundred ninety-one direct estimate and policy cases passed (baseline 186 PASS / 5 FAIL), plus Desktop source syntax checks. No change to loading or AUTO authority. Native WinUI, physical GPU and inference remain NOT RUN.

- **Same-chat character stories — Rewrite one panel in generalist Chat.** A bilingual request targets a numbered caption or image description. The local managed Automatic worker returns only replacement text, with no tool or render action. The exact request, ordinal, field, active draft and character reference are rechecked before a parent-linked revision is saved. The previous draft and media are preserved. Eighty-six direct checks and twenty-seven composed endpoint cases passed with inert boundaries; the previous endpoint failed seven of the comparable new cases. Alternate execution, native WinUI inference and rendered images remain NOT RUN or open.

- **BIC-10 — Disambiguate C# methods across declared owners.** The syntax index adds exact declaration-line locations only for same-name methods on distinct types in the same file. It does not choose between overloads or replace legacy navigation rows. The C# projection epoch refreshes existing files without replacing file/type identities, unrelated documents or owner links. Forty-six direct cases passed with Roslyn, SQLite and real xUnit assertions (baseline 43 PASS / 3 FAIL). The optional Acornima case, native LSP and 50,000-file Windows benchmark remain NOT RUN.

- **BIC-05 — Do not translate terminal provider failure into native Ollama success.** Both buffered and dispatched streamed replies reject an explicit failed, cancelled, unsupported or content-filtered terminal reason even when provider text is present. Previously delivered stream text stays partial; the failed frame and provider details are not emitted as an ordinary answer. Successful stop, token limits, omitted reasons and raw OpenAI proxy semantics are unchanged. Ninety-nine direct translation and SSE-pump cases passed (baseline 87 PASS / 12 FAIL). Native SDK inference and Windows HTTP remain NOT RUN.

- **BIC-16 — Retire measured routing advice after a delayed host observation.** The original Active generation and proof digest and current precedence must still match before selecting a winner or offering passive revalidation. Manual choice, Gaming, current policy and withdrawal retain precedence. The post-probe read does not trust an unchanged file length or timestamp. Fourteen direct cases passed with synthetic persisted fixtures and a held host probe (baseline 3 PASS / 11 FAIL), plus five synchronous regressions; restoring only the stat cache caused both same-metadata replacement cases to fail. Native routing and the full Windows suite remain NOT RUN.

- **Video — Retain the reviewed start-image route across restart.** Before submitting a new continuation, recover the actual saved dimensions and clip plan and re-resolve the model with the original prompt context. Compare the lane, selection, build label and workflow before upload and again with the final primary and companion loader literals before submission. Older start-image jobs missing the observation can still reattach and finalize existing clips. Text-only recovery is unchanged; no source pixels are newly stored. Twenty-seven direct cases passed, including a real temporary job-store round trip; three comparable new cases failed on baseline. Native Windows recovery and rendering remain NOT RUN; model bytes are not attested.

- **Same-chat character stories — Explain a comic routing refusal without rerouting.** The owner-only endpoint ties a closed refusal reason to the exact request. Chat gives a bilingual explanation for an alternate lane not yet supported, an unverified lane or profile, a manual selection or changed settings; an older Core still gets a generic notice. No model or lane is changed, and literal edits to an existing draft remain available. Thirty-five direct and nineteen composed cases passed (baseline composed 9 PASS / 10 FAIL) with inert runtime boundaries. Native WinUI, local model inference and panel rendering remain NOT RUN.

- **Media assistant idle release — Correlate validation by observed cycle and Core instance.** The owner-only receipt carries a per-service scope and a cycle only when the matching start was observed. The watcher will not accept equal-looking timestamps from different media cycles or continue across a Core restart. This does not change idle release or render policy. Thirty direct coordinator/service and serialization cases and eighty-four offline PowerShell checks passed. Native Windows endpoint, NVIDIA measurement and assistant memory recovery remain NOT RUN.

- **Corporate access and audit — Filter the current verified earlier page.** The immutable read-only page projection admits only the exact cursor and validated redacted rows. Owners can switch categories locally without changing log data, checkpoint, paging or cumulative verified totals. A retired page cannot render filter events. One hundred thirteen direct cases passed, including synthetic checkpoint verification and redacted category regressions. WinUI and live owner HTTP remain NOT RUN.

- **Media catalogue — Refuse incomplete publisher tag evidence.** A malformed or truncated present tag list, including a case alias, cannot grant a discovery lane. Independent valid repositories remain available; complete bounded lists retain the final restriction tag. The new proof version retires legacy feed validators and prevents old metadata from renewing its evidence. Seven direct parser/policy/feed-store tests passed (baseline 1 PASS / 6 FAIL), plus five local search permission regressions. Live Hugging Face and Windows remain NOT RUN.

- **BIC-11 — Use the selected managed alias for per-message token counts.** Every managed tokenize body carries the same already selected model as its cache scope; non-managed or unselected payloads stay unchanged. Counts remain per-message plus the existing template allowance, not a fully rendered total. Forty direct counter and planner cases passed with inert HTTP, including a two-model routing/cache case that failed on the baseline. Native llama.cpp pool, MCP and other real providers remain NOT RUN.

- **BIC-16 — Require the exact reviewed download before guided setup assigns roles.** The persisted discovery-first run retains its exact publisher pins. Completed receipts must match basename, revision, digest and byte counts with no repeated shard identity. Previously verified reused shards and legacy/manual paths keep their existing behavior. All 110 direct OnboardingAutoSetup cases passed, including multipart and serialization/restart checks; five new mismatches failed on the previous code. Native Windows setup, live downloads and inference remain NOT RUN.

- **STL from Chat — Keep inspection available without a verified edit source.** An unmatched original-file receipt now leaves the viewport read-only, with a localized reason and no height or hole action. Rotation and projected measurements still work. Twenty-four direct viewport, ruler and real synthetic geometry cases passed, including cable clip and phone stand. The new read-only source contract failed on the previous code. Native WinUI, slicer and printing remain NOT RUN.

- **Comic story — Add a text panel from the existing contextual editor.** The current draft exposes an append choice only when it has room; caption and image description use the existing validator and exact reviewed parent/reference save. The ordinary Chat composer and existing field editing remain unchanged. Seventy-six direct and composed checks passed, including the previous-code failing UI wiring case and exact one-shot/stale save cases with inert persistence. Native WinUI, actual persistence and rendering remain NOT RUN.

- **PRX-AUTO-001 — Reorder individual upstream inputs in a workflow draft.** Adjacent moves give owners control of the full input order without changing the cards, dependencies, other consumers, or persistence. Stale or invalid edits refuse. Forty-four direct editor and source-contract checks passed, including workflow regressions and a wiring case that failed on the baseline. WinUI, persistence and dispatch remain NOT RUN.

- **Comic story — Append one panel to the current saved draft.** Italian and English text commands add one caption and image description through the existing exact parent/reference history; malformed requests, duplicate image descriptions and a full 12-panel draft refuse. The prior draft and media remain intact, with no inference or new button. Seventy-three direct and composed checks passed, including existing revision regressions and an inert save-boundary case that failed on the baseline. WinUI persistence, local inference and rendering remain NOT RUN.

- **BIC-16 — Keep duplicate model bytes out of the Desktop shortlist.** The independent choice list and reviewed selection both reject a second alias of the same installed name or publisher digest. Distinct second candidates remain eligible; Core admission and AUTO are unchanged. Desktop explains the existing same-bytes NoWinner reason in both languages. Thirteen direct tests of the shipped Desktop methods passed; the two new selection cases failed on the previous code. Native Windows review and model comparison remain NOT RUN.

- **Interactive media previews in normal Chat — Retire a stale crop review.** Manual PNG/JPEG crop and transparent trimming share the existing exact attachment, view and Gaming scope from decode through dialog, encoding and save. Switch-away/return cannot revive the old review; crop adds a copy without changing the source. Ninety-nine direct geometry and source-contract checks passed, including one new wiring case that failed on the baseline. WinUI, WIC and native persistence remain NOT RUN.

- **BIC-10 — Navigate to explicit C# interface implementations.** Append supplementary qualified aliases for explicit method, property, event and indexer implementations at the exact physical token line. Ambiguous overload aliases are withheld without retiring legacy symbols. Forty-two direct Roslyn/SQLite cases passed (baseline 38 PASS / 4 FAIL), including append-only migration preserving file/type IDs and a persisted relation. One existing Acornima-dependent case, native Windows/LSP and the 50,000-file benchmark remain NOT RUN.

- **Media catalogue — Keep keyword search within its original Internet period.** A cache hit or late provider reply cannot borrow renewed Internet permission. Cache and persistence checks compare the original token even when notification has not run, while explicit retry and valid cache use remain supported. Five direct service/store cases passed with an inert provider; all four new Off/change regressions failed on the baseline. This is not an atomic disk or operating-system egress guarantee; no live provider or Windows run.

- **Comic story — Refuse silent Standard substitution.** A non-Standard or unreadable saved text lane refuses before routing. The endpoint rechecks the saved lane through the existing worker gate and again before publication, and Chat explains the restriction. Forty-four checks passed: 26 direct file/routing/receipt cases and 18 composed endpoint cases using inert runtime and owner boundaries (endpoint baseline 12 PASS / 6 FAIL). Local native inference, alternate lane, WinUI and comic rendering remain NOT RUN or open.

- **BIC-16 — Give confirmed hardware fit its existing scoring weight.** Auto and Smart distinguish unknown fit from positive hardware evidence after hardware refusals are excluded. Materially stronger unknown-fit candidates still reach the live loader, and Custom zero weighting is unchanged. Thirty-three targeted ranker checks passed (baseline 31 PASS / 2 FAIL). Native Windows admission, measurements, and promotion remain NOT RUN.

- **Video — Guard the actual final clip graph for a queued start image.** A changed lane/build during native preparation or a missing, differently spelled, or substituted primary loader literal cannot inherit the original review. Twenty-three direct source-linked cases passed, including three shipped template pair checks; the added dispatch-wiring check failed on the previous code. Existing restart recovery is unchanged. No graph was submitted; ComfyUI, Windows rendering and model bytes remain NOT RUN or unattested.

- **BIC-08 — Preserve logical coordinates for repeated OpenDocument spreadsheet cells.** Blank repeats advance the coordinate without allocating duplicate text, and stored populated repeats contribute their exact admitted extent. Four direct production extractor/sink cases with actual synthetic ZIP/XML fixtures passed (baseline 0/4), including the bundled ODT/ODS/ODP regression. Existing material requires re-indexing; native Windows index refresh and RAG inference remain NOT RUN.

- **BIC-05 — Preserve the exact input association of Ollama batch embeddings.** The translator restores the verified Core index order. Missing, duplicate or out-of-range indices, incomplete or incompatible vectors, and application errors cannot become a successful partial batch. Sixteen direct actual translation/ASP.NET-result cases passed (baseline 3 PASS / 13 FAIL). Native ONNX, external SDK and Windows remain NOT RUN.

- **BIC-03 — Do not count the same evidence bytes as an independent competitive pair.** Native outcomes that share the same verified digest are unpaired, even if the filenames differ. Each product’s recorded PASS/FAIL remains visible and the frozen denominator is unchanged. Sixteen offline real-manifest/evidence tests passed; the previous summary failed the new copied-evidence regression. No Windows benchmark or provider run was performed.

- **BIC-04 — Separate shared graphics memory from a discrete multi-GPU fit estimate.** Model Hub shares Core’s existing UMA classification. It cannot count a small integrated reservation or duplicate/incomplete inventory as extra independent VRAM; genuine distinct discrete rows continue to be eligible for an estimate. Twenty-eight direct estimator/resolver cases passed, baseline 21 PASS / 7 FAIL. Native Windows inventory, driver telemetry and actual multi-GPU execution remain NOT RUN.

- **BIC-13 — Attribute Create output to its own completed media receipt.** Polling and reattachment reject wrong job IDs or types. Create takes provenance from the same terminal status as the asset, never a delayed progress update or the generated filename. Thirteen direct policy/source checks and seven composed client checks with inert local transport passed. Native WinUI, live Core and actual rendering remain NOT RUN.

- **Corporate access and audit — Categorize HTTP request outcomes without inferring effects.** Verified audit pages and summaries group the current reviewed control outcomes by redacted category. HTTP role requests remain Access and cannot become semantic RoleChanged effects. No existing records or authorization changed. 110 source-linked cases passed, including real synthetic audit log and checkpoint paging (baseline 92 PASS / 18 FAIL). Native WinUI and Corporate accounts remain NOT RUN.

- **BIC-16 — Refuse a stale reviewed Trending publisher pin at cohort capture.** A corrected digest or size under the same candidate key cannot enter an exact reviewed shortlist before local policy, launch or measurement inspection. Seventeen direct model discovery/identity cases passed; the previous code failed both new cases. No discovery, download, native ranking or inference was run.

- **Video — Keep the reviewed effective route through a queued image-to-video job.** The stored selection binds the lane, capability, configured checkpoint/loader/workflow, available installed build label and exact frame plan. A changed observation is refused instead of inheriting the start-image review. Thirteen direct focused cases passed, including the shipped family registry and actual planning/equality logic; I/O boundaries were inert. Same-name byte changes, native ComfyUI, process/egress identity, and Windows UI remain NOT RUN.

- **BIC-10 — Return from a saved declaration outline to the exact symbol matches.** The same scope and query retain the already-admitted results and selected file, even when the outline is unavailable. Restoring shows a new view identity and does not issue another query or file read. Twenty-two direct checks passed, including eight new restoration and scope checks. WinUI and live Core HTTP remain NOT RUN.

- **Comic story — Report the responding local text model.** Core supplies only an admitted CUDA/Vulkan model basename with the successful correlated reply. Chat validates it again for the existing per-message model label; a missing or invalid receipt does not fabricate a model or change the text. Eighteen direct routing and receipt cases plus nine in-memory endpoint cases passed. Live Core, Windows label rendering, and alternate lanes/model inference remain NOT RUN.

- **Comic story — Honor the saved Automatic Chat profile for text.** The exact bounded subject guides SmartRouter in the existing reasoning role. Draft, discussion and prose rewrite stay on the admitted local runtime; missing or manual routing and a changed profile do not substitute another selection. Six direct routing/source cases, six composed endpoint cases with inert preference/runtime boundaries, and 102 existing direct comic checks passed. Model choice/inference on Windows, explicit alternate-lane text selection, and comic image/video lane enforcement remain NOT RUN or open; no renderer was enabled.

- **Playnite chosen-TV startup — Reject ambiguous complete-looking display samples.** Duplicated active endpoints, duplicated selected stable identities and ambiguous same-model replacements cannot start Fullscreen or count as an absent sample. Distinct TVs, unambiguous substitutions, and bounded fallback remain supported. Forty-four source-linked cases passed (baseline 40 PASS / 4 FAIL). Native Windows, Playnite startup, physical TVs and controller acceptance remain NOT RUN.

- **BIC-09 — Focus review on blocks covering reported finding lines.** The read-only snapshot filter uses exact-path new-side line ranges, including context; an empty deletion range is not a line. It composes with the changed-text filter without re-reading Git or changing source. 143 direct source-linked cases passed, including 10 new range cases. Native WinUI, hosted Core and live worktree verification remain NOT RUN.

- **STL from Chat — Inspect topology of the exact generated binary mesh.** The viewport shares Core closure, winding and connected vertex-fan checks up to 40,000 faces. A stale digest or a larger mesh cannot certify topology; preview does not edit bytes or attest printability. Forty-six direct cases passed, including generated cable clip and phone stand checks and forty geometry/view regressions. WinUI, an external slicer and printing remain NOT RUN.

- **PRX-AUTO-001 — Review and change workflow input priority.** The dependency editor shows the exact order used to choose the first bounded input. An owner action can move one existing predecessor first in the local draft; no edge changes or implicit save/run. Thirty-eight direct checks passed, including eight new priority/guard cases and thirty regressions. Native WinUI keyboard/focus and hosted Core remain NOT RUN.

- **BIC-11 — Keep empty terminal MCP usage unconfirmed.** A dispatched non-null terminal report with no counts supersedes earlier mixed or timing-derived counters; independent rate and visible answer are preserved. Null usage placeholders still retain compatible behavior. Thirty-three direct in-memory SSE cases passed (baseline 31 PASS / 2 FAIL); two tool-continuation fixtures excluded, live provider and native Windows NOT RUN.

- **BIC-13 — Bind explicit media search results to the current query.** Edits retire the result and in-flight read without submitting another request; redraws retain the exact typed draft. The existing pinned-download action refuses a retired result immediately and at the consent callback. Twenty-four offline direct Roslyn cases passed, including three new revocation, late response and source-wiring cases. Native WinUI, actual consent, model downloads, and generation remain NOT RUN.

- **Comic story — Remove one text panel in normal Chat.** The bilingual literal command creates a new local draft, renumbers remaining caption/description pairs, and leaves original text and images intact. Count-changing restore and discussion rebind require exactly one removed panel and otherwise unchanged content. 102 direct cases passed, including 13 focused and three composed in-memory checkpoint/restore cases. Native WinUI, actual SQLite history, rendering and playback remain NOT RUN.

- **BIC-16 — Do not display a comparable speed for a capped Discover test.** The current exact saved workload, model and launch scope are unchanged. A capped latest result returns a typed observation with no numeric rate; old measurements cannot substitute. Nineteen direct projection, wire and composed view cases passed. The full planned-runtime ledger fixture, hosted Core, live benchmark and native WinUI remain NOT RUN.

- **BIC-08 — Filter out explicitly previous indexed copies.** Document Search can combine this presentation-only filter with text and exact-document grouping without a new request. An empty subset retains recoverable controls, and a changed subset retires the pending open review. Thirty-seven offline direct Roslyn cases passed, including six new cases; real Core HTTP and native WinUI keyboard/focus remain NOT RUN.

- **PRX-AUTO-003 — Preserve an eligible parked checkpoint while paused.** The locally persisted exact claim and source evidence survive reopening a paused schedule; no work is admitted until explicit resume. Exact run Stop and global Stop both retire the checkpoint. Thirty direct schedule persistence cases passed with real temporary files and file leases (baseline 27 PASS / 3 FAIL). No model, network, Windows service, native UI or live gaming validation was run.

- **BIC-16 — Review the exact prior recommendation before rollback.** Model Hub shows the saved prior filename, revision, and date independently of catalogue rows. A changed review is refused before runtime acquisition; a new request does not convey generic consent to an older Core. Twelve direct review cases and three composed in-memory Core/view controls passed. Full transaction fixtures, native WinUI and a real model rollback remain NOT RUN; automatic promotion authority is unchanged.

- **BIC-10 — Conservative extensionless TypeScript dependency links.** The exact source-linked SQLite suite recorded 50 PASS / 0 FAIL / 2 NOT RUN (optional JavaScript parser unavailable); its previous resolver baseline recorded 46 PASS / 4 FAIL / 2 NOT RUN. This is not a TypeScript compiler resolver. Native Windows, real-project LSP and a repeated 50,000-file benchmark remain NOT RUN.

## 2026-12-11 -- Label previous indexed document evidence in Chat

Normal Chat uses the SQLite-authored previous-version flag for deterministic inline citations, served source receipts, model context and its source display. The fixed marker precedes potentially truncated labels. Previously indexed material cannot silently represent current file content; even unmarked indexed evidence is not a live byte check. Search ranking, ordinary Document Search receipts and document-skill behavior are unchanged.
Five direct actual SQLite and in-memory ASP.NET response cases passed (four fail with previous labelling), three C# syntax checks, and seven directly compiled plan contracts passed. Native Windows, real HTTP transport and model/RAG inference: NOT RUN.

## 2026-12-11 -- Export an exact narrated storyboard excerpt in normal Chat

An explicit instruction such as “Export storyboard scenes 2 to 4 with narration” selects only the named contiguous revision range using the existing local assembly pipeline. Its verified clips and attached narration remain scoped before and after bounded reads; selected silent scenes stay silent, and an all-silent selection uses the existing separate silent export. Out-of-range narration is not imported. Whole-story and named single-track omission continue to use their existing paths. Nothing alters original clips or tracks and no Chat button was added.
51 direct Windows-portable policy, synthetic local clip and source-ordering cases passed, including eight new range cases. Four syntax checks and seven directly compiled plan contracts passed. Native WinUI, actual WAV and MP4 muxing, physical output and playback: NOT RUN.

## 2026-12-11 -- Move a comic panel within the exact saved Chat draft

Normal Chat recognizes an explicit bounded move such as “Move comic panel 3 to position 1”. It creates a new local text draft with the caption and description moved together, preserving the narrative and the prior revision. Invalid or retired moves cannot fall through to inference, and the same-chat reference and current discussion remain scoped. No fixed chat button, image movement, rendering, or upload was added.
86 direct cases passed, including 16 new deterministic cases and seven composed local checkpoint/ownership cases with inert collaborators. Five syntax checks and seven directly compiled plan contracts passed. Native WinUI, actual SQLite persistence, rendering, image continuity and videos: NOT RUN.

## 2026-12-11 -- Add exact C# primary-constructor parameter locations

The source index can navigate to class and struct primary-constructor parameter identifiers, preserving escaped display labels and disambiguating namespace, nested type and generic arity. These are parameter declarations, not inferred fields or calls. Defaults and attributes are not indexed in those supplemental rows. Warm SQLite projection retains existing file and symbol identities and owner edges; unrelated languages are unchanged.
37 direct Roslyn and SQLite cases passed (six added). One existing JavaScript migration case was NOT RUN because Acornima was not available to the direct runner. Three syntax checks and seven directly compiled plan contracts passed. Native editor/LSP and the Windows 50,000-file benchmark: NOT RUN.

## 2026-12-11 -- Distinguish unavailable dedicated VRAM usage from measured zero

Runtime Manager now says when no trustworthy dedicated-VRAM usage sample is available for a detected eligible dedicated accelerator. A valid zero remains an explicit observation. A bad current sample cannot borrow nested legacy data; shared-memory, CPU and incomplete inventory keep their separate states. This does not start a probe, select an adapter, change routing or attest model allocations.
48 direct presenter cases passed (seven new), plus two C# syntax checks and seven directly compiled plan contracts. Native Windows DXGI/PDH, AMD/Intel/RTX usage and WinUI: NOT RUN.

## 2026-12-11 -- Refuse malformed buffered assistant replies in Ollama compatibility

Native buffered Chat and Generate validate the local provider's response envelope before reporting completion. Application errors, malformed assistant replies and tool results that Generate cannot represent use the existing redacted failure path, not synthetic success. Valid explicit empty text, omitted legacy role, requested thinking and supported Chat tool-only replies remain accepted; streaming, OpenAI and generation authority are unchanged.
87 direct JSON and SSE tests passed, including 22 new cases (16 new regressions fail on the prior parser). Two C# syntax checks and seven directly compiled plan contracts passed. Native Windows, real provider/client SDK, and hosted HTTP routing: NOT RUN.

## 2026-12-11 -- Hold verified companion files through guided selection

Guided setup's final local verification hashes exact pinned ordinary companion files and retains their read handles through the primary-file check, exact companion-plan comparison and compare-and-save override. Refusal or cancellation leaves the old selection and disposes the retained handles; legacy verification and transfers are unchanged. This is a point-in-time selection observation, not custody of the runtime's later file opens.
11 directly compiled fixture checks passed using actual temp-file bytes and Linux sharing semantics, plus six C# syntax checks, source call-shape/wiring and seven directly compiled plan contracts. Full Core setup, native Windows share enforcement and actual ComfyUI loading: NOT RUN.

## 2026-12-11 -- Discard retired results during combined local-source reads

The existing read-only aggregate remembers the active local selections at admission, refuses a replaced source before reading it, and rechecks every completed source as one snapshot before returning. A pause, resume, removal or same-path replacement can retire only its own results, without rereading a replacement or stopping another healthy source. Completed historical read counts are not erased. The fence does not attest later model dispatch or cancel I/O that already started.
15 direct synthetic local-file and policy cases passed, including seven new tests with actual temporary note selections. Two C# syntax checks and seven directly compiled plan contracts passed. Native Windows Corporate UI, a hosted Core and live tool dispatch: NOT RUN.

## 2026-12-11 -- Find changed text inside an exact verification diff

The existing read-only finding file preview can search the displayed added and removed lines of the exact admitted snapshot. Headers and unchanged context do not satisfy the filter; matching blocks retain their complete context and original order. Clear restores the full preview. A retired observation cannot filter, and no new Git/API reads, Apply controls or file changes were added.
133 direct parser, review and source-wiring cases passed, including 12 added controls. Three syntax checks and seven directly compiled plan contracts passed. Native WinUI, clipboard/keyboard focus, real Git task/worktree and Apply: NOT RUN.

## 2026-12-11 -- Restore previous workflow steps into a new local draft

The existing version history can seed a draft of the same workflow with the immediately previous revision's steps. The saved source and exact current head must both remain in the live snapshot and have an unambiguous relationship. A save is a separate explicit new revision of the current head; it does not overwrite history, schedule or run anything. The current workflow name and description are retained by default and the existing Core stale-parent write and receipt guards still apply.
35 direct cases passed, including 11 new restore cases with an actual SQLite immutable-history/stale-parent test. Three syntax checks and seven directly compiled plan contracts passed. Native WinUI, live Core transport, focus and workflow execution: NOT RUN.

## 2026-12-11 -- Cancel the active Model Hub evidence check

The active card offers an owner cancel button for its exact saved-evidence request. It retires the local wait, propagates its transport token, discards late results, and keeps single flight until that transport settles. No cancellation endpoint, model authority, evaluation start, or AUTO change was added; the UI does not claim that Core has stopped hashing.
36 direct cases passed (including the view with inert controls/transport and regressions). Three syntax checks and seven directly compiled plan contracts passed. Native WinUI, live Core abort propagation and actual large-file hashing: NOT RUN.

## 2026-12-11 -- Bind Chat document overviews to exact retrieved provenance

Named-file enrichment now obtains only bounded contiguous text from the exact retrieved file ID, path, content hash, previous-version marker and allowed source scope. A same-name sibling cannot supply the overview; ambiguously named returned versions and archived members receive no supplementary overview. Existing hits are retained and exact duplicates are not introduced. This is not a general validation of every generated citation.
Ten direct SQLite cases passed, including same-name, changed-index, bounded text and already-present cases (0/10 with the previous planner). Three syntax checks and seven directly compiled plan contracts passed. Native WinUI, a hosted Core and real RAG inference: NOT RUN.

## 2026-12-11 -- Refuse a latency win over a different completion workload

The reference stream benchmark requires exactly one record per round on both sides and equal positive exact completion-token counts before comparing latency for its asserted speed gate. Shorter answers, duplicate or unproven rounds and reordered counts cannot claim a win. The raw per-provider diagnostics stay available; unmatched pair deltas and confidence are withheld. Matching token counts do not prove equal response quality, actual loaded weights, or hardware state.
41 offline PowerShell cases passed, including ten new pair/wiring controls, and seven directly compiled plan contracts passed. Real provider traffic, matched Windows benchmarking and output quality comparison: NOT RUN.

## 2026-12-11 -- Scope new guided CUDA media offers to NVIDIA memory

The discovery-first path that would install the known CUDA-only portable engine estimates model fit using the largest single observed non-software NVIDIA adapter from an unambiguous DXGI inventory, without borrowing capacity from another vendor, shared memory, or summed adapters. Unknown or insufficient fit does not issue a checkpoint download receipt. Existing engines, local models, offline dated references, file verification and runtime authority are unchanged. This is a capacity estimate, not proof of the active CUDA device.
18 direct planner and music discovery checks passed using synthetic inventories, including nine new mixed, incomplete, duplicate, or software-adapter cases. Four syntax checks and seven directly compiled plan contracts passed. Native DXGI/WINUI, actual driver selection, downloads, installation and inference: NOT RUN.

## 2026-12-11 -- Select transparent PNG margins in the normal Chat crop tool

The existing attachment viewer's Crop copy dialogue can select the smallest source-pixel rectangle containing all nonzero-alpha pixels of a PNG. It keeps faint fringes and interior transparent pixels, never changes the original, and leaves selection review and refinements in the existing dialogue. An exact owned view and attachment are required for use and explicit copy persistence. No dedicated chat/story control or model operation was added.
98 direct offline cases passed, including 14 new ones, plus a separate real synthetic PNG decode/crop/re-encode pixel check through the production geometry. Five syntax checks and seven directly compiled plan contracts passed. WinUI, WIC, in-app copy persistence and native end-to-end cropping: NOT RUN.

## 2026-12-11 -- Keep a working pad when a game-profile source cannot be reopened

With owner-armed forwarding already running, a changed automatic game profile first admits the exact currently selected raw controller. A missing, unreadable or different source preserves the current session and mapping without creating another pad. The successful path uses the same admitted source once; unchanged mappings still avoid reconnecting. This is not a transactional rollback for a later driver or isolation failure, and does not change owner consent, explicit re-arm, Playnite startup or controller configuration authority.
52 direct in-process tests passed using synthetic controller, timing, isolation and driver interfaces, including four new handoffs and unchanged profile/removal/retry regressions. Two syntax checks and seven directly compiled plan contracts passed. Native Playnite, WinRT controller, driver and actual TV/game handoff: NOT RUN.

## 2026-12-11 -- Require observed inactivity before passive assistant retirement

Only the background assistant retirement requires an explicit idle slot or established sleeping result and no active Core reader. An absent, unsupported, or malformed observation no longer permits the timer to stop a resident. Explicit swap behavior and process gates are unchanged. This check is not independent listener attribution or an atomic fence against later direct inference.
23 direct slot-parser and idle-decision cases passed, including seven new cases, and the passive caller alone invokes the stricter gate. Four syntax checks and seven directly compiled plan contracts passed. Process stop/identity fixtures involving a live process, Windows and physical VRAM recovery: NOT RUN.

## 2026-12-11 -- Bound derived video continuation frame reads

Live and resumed Wan/LTX read the prior clip's local derived PNG with the existing 25 MiB intake cap and require a complete structural envelope before upload. The check does not assume decoder dimensions equal graph requests or claim actual pixel decoding or frame provenance. Existing Diffusers dimension attestation and video loader/model gates are unchanged. The existing recovery fixture now supplies a complete synthetic frame without changing its assertions.
All 22 direct byte/file/envelope checks passed, including original Diffusers cases and a local link refusal. Six C# syntax checks and seven directly compiled plan contracts passed. Full recovery testing, native FFmpeg/ComfyUI, codec/pixel and visual continuity: NOT RUN.

## 2026-12-11 -- Bind passive VRAM acceptance to exact adapter and idle receipts

The read-only watcher rejects duplicate ordinals or physical UUIDs before selecting an adapter and requires exact Core arm/release timestamps to agree with the independent monotonic interval around the shared timeout. Ambiguity is NOT RUN, not PASS; report scope is whole-adapter only, separate from assistant process VRAM. No unload behavior, polling authority or test thresholds for native memory recovery changed.
75 offline PowerShell fixture and source checks passed, including 21 added tests. Seven directly compiled plan contracts passed. Physical NVIDIA/eGPU, native Windows, per-process VRAM and a real 4B retirement cycle: NOT RUN.

## 2026-12-11 -- Bind Corporate Portable inventory before extraction

The opt-in exact-artifact acceptance harness matches the whole ZIP digest and source commit before checking the Corporate Lite Offline edition, required launch members and one-to-one inventory of canonical ordinary entries with declared lengths and SHA-256 syntax. Ambiguous inventories stop before extraction. This does not independently recompute per-entry digests, execute dependencies, verify signatures or certify runtime isolation; unbound diagnostics are unchanged.
All 27 PowerShell fixture checks passed using synthetic held ZIP streams, including a realistic manifest larger than 64 KiB, count/membership/length discrepancies, collisions, and required files, plus seven directly compiled plan contracts. Real Corporate packages, extraction of an application, install/startup, offline behavior, signing and Windows acceptance: NOT RUN.

## 2026-12-11 -- Preserve distinct measurements in copied-source screening

The fuzzy overlap filter no longer drops long reports whose ordered numeric observations differ, even when the prose is nearly identical. Explicit signs and repeated values remain significant; typographic minus and spacing alone do not create a new measurement. The publication and extraction rules still exclude old or exactly copied passages while retaining the original source, quote and date of an eligible change. This does not certify source independence or change host, schedule, or publication authority.
All 28 direct tests with inert search and model delegates passed (nine new and 19 regressions). Two C# syntax checks and seven directly compiled plan contracts passed. Real source retrieval, model synthesis, Core hosting and native WinUI: NOT RUN.

## 2026-12-11 -- Refuse contradictory vLLM tokenizer receipts

The existing opt-in loopback plain-chat preflight now treats an application error or contradictory reported model as an unknown token count. Exact token-ID-only responses remain supported, and the same configured endpoint/model and cancellation fences still apply. No extra request, credential handling, estimation, inference or routing policy was added.
All 19 direct JSON checks passed (13 passed and six failed with the prior extraction), covering optional metadata, duplicate keys, bounds, integer shape and cancellation. Three C# syntax checks and seven directly compiled plan contracts passed. Real vLLM inference, network and Windows preflight: NOT RUN.

## 2026-12-11 -- Audit Corporate Chat Code decisions without content

The exact owner approval and denial POSTs now contribute fixed Corporate audit events, classified as Access in the redacted history. The event records a pseudonymous actor and HTTP outcome, not the action ID, source, request data, credentials or evidence that code ran. Read-only and unreviewed routes stay excluded; authentication, authorization and sandbox controls are unchanged.
All 11 direct ASP.NET context tests passed for accepted, absent, denied and unreviewed requests, with untouched bodies and fixed redaction. Three C# syntax checks and seven directly compiled plan contracts passed. Native Windows, real consent-store mutation, code execution and production ledger integration: NOT RUN.

## 2026-12-11 -- Bind Playnite hot-plug dispatch to the complete selected TV set

TV connection observations retain the watcher, cancellation ticket, and complete normalized selection that admitted the samples. The automatic-only handoff rechecks that exact binding and existing launch gates immediately before dispatch. Removing another selected TV while Core status is pending can no longer reuse the retired observation, even if the original target is still selected. Manual/startup launch, Playnite theme/display preferences, controller behavior and read-only rebaselining are unchanged.
All 51 direct tests passed (nine new binding/wiring cases and 42 existing TV/startup/recovery checks). Four C# syntax checks and seven directly compiled plan contracts passed. Native WinUI, physical TV hot-plug, Playnite launch and controller acceptance: NOT RUN. No application or game was launched.

## 2026-12-11 -- Reserve guided media inspection within the existing feed cap

When observed in the admitted online feed, the exact supported ACE-Step and BiRefNet publisher listings are inspected within the unchanged 40-repository limit, before generic popularity fill. Unsupported dedicated-lane listings cannot consume those slots. This does not bypass licence, format, revision, or publisher SHA-256 validation, add model families, or start a download. Voice and depth packs without SHA-256 for all mandatory files remain unavailable for automatic download.
Five direct scheduler checks passed, including original starvation reproduced and repaired under a crowded synthetic feed. Three C# syntax checks and seven directly compiled plan contracts passed. The two end-to-end fake-feed refresh cases, full Core test host, live publisher discovery and Windows generation: NOT RUN.

## 2026-12-11 -- Index exact C# using alias declarations incrementally

The C# source parser indexes ordinary and global using alias declarations at the identifier line and qualifies namespace-local aliases without exposing target expressions. Ordinary/static imports and using statements are not new symbols. Alias rows are supplementary to existing declarations and not callable identities. On the first refresh of an old projection epoch, stable file/type identities and attached notes remain in place; unchanged C++ is not reprojected and the next warm sync is a no-op.
31 direct parser and SQLite regression cases passed, with five new cases. One existing JavaScript-dependent migration case was NOT RUN in this runner. Three C# syntax checks and seven directly compiled plan contracts passed. Native editor/LSP and the Windows 50,000-file benchmark: NOT RUN.

## 2026-12-11 -- Insert an intermediate step into one workflow dependency

Inside the generic workflow editor's existing dependency panel, an exact checked edge can be split by an unsaved intermediate step. The new card depends on the selected producer; only the selected consumer's slot changes to the new card. Other dependency targets and their input order, roles, and goals are retained. The new card is focused for entry and must pass existing save validation. A stale or changed edge cannot insert and the action never saves, runs, schedules, publishes, or contacts a source.
All 30 directly compiled tests passed (eight new splice cases, eight move/removal undo regressions, and fourteen legacy queue receipt checks). Three C# syntax checks and seven directly compiled plan contracts passed. WinUI controls, focus and live workflow execution: NOT RUN.

## 2026-12-11 -- Refuse incomplete large-PDF recovery prefixes

Large PDF indexing checks contiguous passage ordinals and exact text-plus-blank page counts when reopening a private checkpoint and again before replacing the published index. Damaged staging restarts the same file only; it does not delete the previous searchable version. A failed OCR batch discards only its provisional OCR passages, preserving the embedded text and consistent blank counts.
All 17 directly compiled SQLite cases passed (ten additional corruption/valid blank scenarios; 7/17 on the prior code). Three C# syntax checks and seven directly compiled plan contracts passed. Native Windows OCR and complete PDF replacement in a live index: NOT RUN.

## 2026-12-11 -- Measure the downside of the exact generated STL in Chat

The interactive STL preview uses the existing verified file receipt to show a read-only sum of downward projections near Z=0. All three vertices must be in band; raised or below-plane meshes with a minimum Z outside the band cannot produce a positive receipt. The measurement uses the full triangle table, not just displayed edges, and is not an area union, adhesion, or printability judgment. There is no model request, file mutation, or change to meshing limits.
All 22 directly compiled tests passed (nine new, eight ruler regressions, and five GLB regressions), including actual built cable-clip and tilted-phone-stand STL bytes with independent extent and underside checks. Three C# syntax checks and seven directly compiled plan contracts passed. Native WinUI, normal Chat end-to-end rendering and physical printing: NOT RUN.

## 2026-12-11 -- Show exact saved evaluation evidence in Model Hub

The Advanced Model Hub offers an explicit read-only check on a matched managed publisher file. The result is tied to the exact file/revision and configured policy; quality and performance are displayed separately, including failure or censored results. A live or replaced job can retire a request; the absence of an in-memory job after a restart does not hide saved history. Refresh, startup and polling never dispatch this read. No evaluation, promotion, or AUTO authority changes.
All 21 directly compiled response/presentation cases and eight inert view/request checks passed. Nine C# syntax checks and seven directly compiled plan contracts passed. Native WinUI, live Core integration, exact live-file hashing, online evaluation and model promotion: NOT RUN.

## 2026-12-11 -- Group returned excerpts by exact ordinary indexed document

Document Search can show only already-returned excerpts from the selected exact indexed document and version, with a separate clear action and no new search or source open. The opt-in response exposes only fresh opaque group tokens for ordinary files with multiple matches, without combining prior versions, different paths, or ambiguous archive members.
All 31 directly compiled offline cases passed, including 14 new cases and 17 regressions. Two synthetic SQLite hydration checks, C# syntax checks, and seven directly compiled plan contracts passed. Native WinUI and live Core HTTP: NOT RUN.

## 2026-12-11 -- Assess only the scoped owner-supplied packet observations

The existing owner-only capture preparation is unchanged. The new offline assessor reads a bounded aggregate summary on stdin, requires positive control and usable matching windows, and withholds scoped zero conclusions on coverage, loss, wrap or attribution gaps. It never reads ETL, starts capture, requests elevation or prints raw identifiers. Enforced isolation is always not certified.
All eight synthetic summary tests, five unchanged plan-only preparation checks and seven directly compiled plan contracts passed. Actual Windows Packet Monitor, positive control, egress observation and isolation: NOT RUN.

## 2026-12-11 -- Read prepared model evaluation evidence by exact publisher and profile

An explicit local owner request can read saved quality and performance separately for the exact current managed publisher file and configured actual-launch profile. The latest matching failure, censor or ambiguity cannot be replaced by an older success or unrelated profile. Reads use bounded exact-file verification and do not write the ledger, launch a benchmark, change AUTO or certify eligibility. No startup, polling or Model Hub caller was added.
All 25 directly compiled projection, request-gate and composed scratch-file checks and seven source syntax parses passed. Seven directly compiled plan contracts passed. Full host-route tests, persistent production stores, native Windows benchmarks and WinUI integration: NOT RUN.

## 2026-12-11 -- Stop the exact Settings voice preview when Gaming Mode starts

Settings refuses new previews while Gaming Mode is active. Each admitted preview owns one Gaming lifetime linked to both local synthesis and playback; a transition cancels only that attempt. Leaving Gaming Mode does not replay audio or change the chosen voice. A streaming sink that has not settled still reports an unconfirmed stop and protects the overlap gate.
All 33 directly compiled preview, PCM queue and streaming regressions passed, including five new lifetime or wiring cases. Three source syntax parses and seven directly compiled plan contracts passed. Native WinUI, Kokoro, WinRT playback and physical Gaming Mode transition: NOT RUN.

## 2026-12-11 -- Require the complete exact cross-repository review

The existing multi-repository review checks each alias's exact authorized root and common Git directory before and after reading status and diffstat. It rejects incomplete, mismatched or oversize observations without displaying a partial cross-repository result. Review Git disables optional locks, filesystem monitor, external diff and text conversion; Apply behavior is unchanged.
All 12 directly compiled synthetic probe and bounded output cases passed. A real local synthetic Git worktree reproduced the expected root/common-directory and status/diff shapes. Two syntax checks and seven directly compiled plan contracts passed. Native WinUI, live Core tasks, full production review and Apply: NOT RUN.

## 2026-12-11 -- Bind MCP streamed token accounting to one completion

MCP streams do not publish provider counts or rates if the dispatched choice or accounting events point to different completions, use an ambiguous choice index, or never establish one content-producing choice. Fully ID-less legacy and coherent mixed reports remain supported. Answer text, tool handling and approvals are unchanged.
Ten negative subcases reproduced the old accounting issue. All 30 directly compiled synthetic SSE cases, two syntax checks and seven directly compiled plan contracts passed. Two existing mocked tool-round cases were deliberately not run; no tool was invoked. Live provider, Core and native Windows validation: NOT RUN.

## 2026-12-11 -- Show separate physical GPU memory capacities in Runtime Manager

An expandable Runtime Manager inventory shows each physical DXGI adapter's dedicated video memory, dedicated system memory and shared system-memory limit separately. Partial, failed or contradictory observations show unavailable. This is read-only capacity, not live use, aggregate VRAM or an active adapter claim. No extra Core read or CPU fallback change.
The baseline lacked the inventory display. All 41 directly compiled inventory, advisor and source-wiring checks, three source syntax parses and seven directly compiled plan contracts passed. Native WinUI, real DXGI/PDH and AMD/Intel/eGPU measurements: NOT RUN.

## 2026-12-11 -- Reduce the size of an image copy from the Chat viewer

The normal Chat viewer now offers a local Resize copy action. A smaller longest edge preserves proportions to the nearest pixel without cropping or padding. Bounded area sampling respects alpha; changing the input retires the preview. The verified PNG is a new same-chat copy, and the source file is opened read-only and left untouched.
All 22 directly compiled resize and transparent-canvas checks passed, including 15 new dimension, alpha, fractional footprint, cancellation and source-wiring cases. Five source syntax parses and seven directly compiled plan contracts passed. Native WinUI, WIC encode/readback and real Windows save: NOT RUN.

## 2026-12-11 -- Bind signed Command Center review to the current attempt

Owner-requested action review now reads the exact current local task before and after checking the existing signatures. Changed task, run, verdict or receipt, an unreadable response, and a retired view never display old verified action ordinals. This remains read-only dispatch evidence; no key enrollment, permission, endpoint or independent effect proof was added.
All 92 directly compiled presenter and signature regressions passed, including in-memory ECDSA verification. Four source syntax parses and seven directly compiled plan contracts passed. Native CNG, WinUI, actual local Core retry and independent OS effects: NOT RUN.

## 2026-12-11 -- Silence a scene narration interval without shifting its timing

An explicit EN/IT or slash command can silence complete PCM frames within one verified current storyboard scene narration. No duration, sample format, header or bytes outside the interval change. The separate verified WAV replaces only the current scene attachment once saved. Prior WAV and clip stay intact; no voice model, renderer or remote service is used.
All 52 directly compiled storyboard and narration checks passed, including seven new parser, stereo-byte and exact receipt cases with real temporary WAV files. Five source syntax parses and seven directly compiled plan contracts passed. Native WinUI, playback, and real Windows montage: NOT RUN.

## 2026-12-11 -- Run one exact 50,000-file indexing cohort under the Windows throttle

The Windows throttle runner can select only the exact synthetic 50,000-file cohort on a clean Release/x64 checkout. It takes the existing global lock, limits CPU and threads, checks available memory/temp space and never reuses a prior benchmark receipt. The final typed metrics and digest come from the one exact passing TRX row, separately from full-suite or native acceptance evidence.
Thirty-two synthetic receipt checks passed, plus shared batch/source/CPU/mutex and non-Windows refusal regressions and seven directly compiled plan contracts. Actual benchmark execution, native Windows, LSP and performance comparisons: NOT RUN.

## 2026-12-11 -- Follow the exact discovered media transfer in Downloads

A discovered media card can open its exact publisher-pinned transfer in Downloads. The most recent local queue observation is revalidated on click, and the matching existing row is shown first. A queued, active or paused transfer does not offer duplicate starts on the card. Verified historical completion does not imply installation or activation. No download or transfer operation is invoked by navigation.
The baseline lacked the catalogue handoff. All 24 directly compiled transfer receipt, navigation and bounded history checks, four source syntax parses and seven directly compiled plan contracts passed. Native WinUI, a real transfer and media generation: NOT RUN.

## 2026-12-11 -- Restore the exact previous comic draft text from Chat

A contextual action on a revised comic draft can restore its immediate same-chat predecessor's prose, captions and descriptions as a new local revision. Missing, duplicated, stale, unrelated or mismatched predecessors refuse. The composer, earlier revisions and images stay untouched; an unconfirmed local save rolls back only its new messages. No model or renderer is called.
All 63 directly compiled comic checks passed, including 15 new repository cases and three new entry-point receipts with in-memory collaborators. Six source syntax parses and seven directly compiled plan contracts passed. Native WinUI, actual SQLite checkpoint and real panel image work: NOT RUN.

## 2026-12-11 -- Summarize verified Corporate audit pages by category

The owner-only Activity Log can expand category-only counts across the contiguous pages verified at the exact same local checkpoint. Coverage and totals reflect pages actually read. A stale, duplicate or mismatched page adds nothing, and refresh clears the result. There is no export, raw event disclosure or permission change.
The baseline had no category-summary wiring. All 74 directly compiled summary and synthetic chained-log regressions, five source syntax parses and seven directly compiled plan contracts passed. Native WinUI/FlaUI and actual Core audit records: NOT RUN.

## 2026-12-11 -- Choose the second measured challenger across Model Hub pages

The optional second challenger can come from any page of the same discovery filter and cohort. A local file/repository filter narrows a bounded view and retires any previous selection when edited. Core still verifies exact receipts, pin, lane/license and cohort. No benchmark, download, promotion, authority change or provider call is started by the picker.
The previous source-wiring contract failed before the change. All 14 directly compiled paging, chooser and receipt checks, five source syntax parses and seven directly compiled plan contracts passed. Native WinUI, actual Core, live provider and benchmarks: NOT RUN.

## 2026-12-11 -- Rotate and scale a GLB copy around its model center

The Chat GLB editor can use the center of the indexed geometry instead of the world origin. Offsets apply afterward and ground mode stays separate. The source and its binary geometry are preserved, the topology is rechecked, and the existing preview receipt guards the separate save.
All 19 directly compiled real GLB geometry, indexed bounds and placement checks passed, covering an off-origin model, an unreferenced outlier, cancellation and incompatible inputs. Three source syntax parses and seven directly compiled plan contracts passed. Native WinUI/preview/save and independent real-file validation: NOT RUN.

## 2026-12-11 -- Select the exact named historical MSI migration baseline

The two offline Windows evidence collectors now accept the named v4.10.0 baseline instead of manually entered previous identity, binding the reported MSI digest, byte length and ProductVersion to the documented artifact. Other comparison modes remain explicit. This is report validation, not trust in a package or native acceptance.
Seven synthetic CLI subcases failed with the old tools. All 100 lifecycle, collector, inventory and dashboard fixture tests and seven directly compiled plan contracts passed. Actual MSI and publisher authentication, install/upgrade/uninstall, signing and Windows acceptance: NOT RUN.

## 2026-12-11 -- Open a published coding finding's exact file diff read-only

A contextual action shows the bounded full diff of the finding's current verified tracked file. It requires the exact published review, one matching path, matching diff reads and a fresh verified worktree fingerprint. Stale or ambiguous cases refuse without a fallback file. Published line numbers are labeled historical; no Apply or Undo is exposed.
The baseline lacked the contextual action. All 121 directly compiled policy/parser, regression and source-wiring checks, four source syntax parses and seven directly compiled plan contracts passed. Native WinUI/FlaUI, task Core, live Git worktree and DPI: NOT RUN.

## 2026-12-11 -- Export a finished storyboard range directly from Chat

An explicit local Chat request can export just a consecutive range of finished scenes without audio. The current conversation and exact ordered clip receipts are verified; incomplete scenes outside the range do not block it. Original clips and narration stay unchanged, and no new generation, download or renderer is involved.
Three parser examples failed on baseline. All 32 directly compiled range and full/single-clip regression checks, three source syntax parses and seven directly compiled plan contracts passed. Native Windows, real Core and encoded MP4 output: NOT RUN.

## 2026-12-11 -- Filter already-returned Document Search results

The Windows Documents results can be filtered by filename or citation without another search. The view shows an exact displayed count and a clear action, preserves result order and expanded excerpts, and retires a pending review if the visible subset changes. Hidden cards cannot start document opens. A new search or changed inputs clear the filter.
Seventeen directly compiled filter, source-wiring, open lifecycle and excerpt checks, three source syntax parses and seven directly compiled plan contracts passed. Native WinUI, accessibility focus and live Core search: NOT RUN.

## 2026-12-11 -- Preserve chosen Playnite TV settings across incomplete inventory

Passive Windows refresh and startup migration wait for a complete display observation before updating saved TV assignments. Owner selection and clear still persist on an incomplete or unavailable list without inventing a live display alias. The manual Playnite path, hot-plug gate and two-complete-absence startup fallback are unchanged.
Three new cases failed on baseline. All 42 directly compiled settings, startup and hot-plug checks, four source syntax parses and seven directly compiled plan contracts passed. Native WinUI, Playnite startup, physical TV connection and hot-plug behavior: NOT RUN.

## 2026-12-11 -- Treat missing backup restore receipts as unconfirmed

Windows Settings distinguishes an interrupted send or unreadable completion receipt from a known failure. It instructs the owner to check current data and safety snapshots before retrying and does not claim that a snapshot exists. A recognized rollback, exact incomplete-snapshot refusal and verified completion retain their separate paths. No second request is sent automatically.
Fifty-three directly compiled response parser, presenter and synthetic HTTP transport checks and seven directly compiled plan contracts passed. Actual Core restore and rollback, Windows Settings and native filesystem effects: NOT RUN.

## 2026-12-11 -- Explain the exact saved Goal Mode draft failure

Checking a settled Windows run now distinguishes insufficient eligible evidence, unusable local model output and a rejected evidence format. Only validated approved sources from the exact failed run may remain visible. Missing or contradictory receipts still show generic failure, never a draft. No host, retry, scheduling, Stop/Resume or publishing behavior changed.
Three new result cases failed on baseline. All 86 directly compiled presenter tests, two syntax checks, and seven directly compiled plan contracts passed. Native WinUI, actual Core run persistence and the live Gaming/Stop/Resume flow: NOT RUN.

## 2026-12-11 -- Navigate to qualified C# namespace declarations

Contextual search now indexes source-declared C# block and file-scoped namespaces at their exact name-token line, including qualified nested scopes. Incomplete syntax remains refused. The append-only projection backfill keeps prior file and symbol identities, owner links and declaration-budget priority.
Two parser cases failed on baseline. All 26 directly compiled Roslyn and temporary SQLite checks passed, including reopened saved search, backfill and a malformed namespace refusal; seven directly compiled plan contracts passed. One mixed JavaScript migration case was NOT RUN because Acornima was unavailable. Native Windows, editor/LSP and 50,000-file benchmark: NOT RUN.

## 2026-12-11 -- Edit a comic panel's text directly from its draft

A contextual Chat action opens a panel and field selector with the current caption or image description. Saving uses the existing local checkpoint, creates a new revision, keeps the composer unchanged, and refuses stale drafts or changed references. Existing illustrations and previous versions are untouched; there is no renderer or upload.
Forty-five directly compiled checks passed (39 repository cases and six entry-point fixtures with in-memory storage/platform collaborators), plus four source syntax parses and seven directly compiled plan contracts. Native WinUI, actual SQLite persistence for the dialog, panel image generation and image editing: NOT RUN.

## 2026-12-11 -- Explain unmet latency margins beside shortlist speed

Model Hub now names which measured latency margin each exact challenger missed: first token, response completion, or both. The legacy wire shape still works and inconsistent details cannot certify a shortlist. The evaluator's winner decision, benchmark measurements and AUTO authority are unchanged.
Four display/contradiction cases failed on baseline. All six source-linked receipt/display cases passed, including real Core DTO JSON readback, and all four edited sources parsed. Seven directly compiled plan contracts passed. The added full Core integration case, native WinUI and live candidate/runtime benchmark: NOT RUN.

## 2026-12-11 -- Refuse unsuccessful Ollama JavaScript stream endings

The pinned JavaScript SDK probe no longer passes a text stream that ends with an explicit error, cancellation or another unsupported termination, even after it yielded visible content. Normal stop, the configured token cap and older streams without a reason remain accepted. Client cancellation, credential scope and Core behavior are unchanged.
The error case falsely passed before the change. All five Node tests passed with the real locked Ollama 0.6.4 SDK and a synthetic loopback server, including seven explicit termination subcases; two syntax checks and seven directly compiled plan contracts passed. Actual Core, native Windows, live model inference and physical cancellation: NOT RUN.

## 2026-12-11 -- Refuse unsuccessful Ollama Python text-completion receipts

The Python acceptance runner no longer lets buffered text or an earlier streamed chunk turn an explicit error, cancellation or unsupported termination into PASS. Normal stop, the configured token cap and older replies with no reason still pass when the reply is otherwise complete. No bridge, network, cancellation or authorization behavior changed.
Five unsuccessful-reason subcases falsely passed before the change. All five Python tests passed, including multiple in-memory HTTP scenarios with the real SHA-verified Ollama 0.6.5 wheel; seven directly compiled plan contracts passed. Actual Core, native Windows, live model inference and physical cancellation: NOT RUN.

## 2026-12-11 -- Require complete GPU inventory for Settings tuning advice

Settings no longer reports a normalized accelerator as eligible or suggests GPU tuning if physical enumeration failed, reports an error, or contains an incomplete adapter list. Saved speed stays visible as historical evidence; complete physical inventory and ordinary CUDA/Vulkan recommendations are unchanged. This does not change Core backend selection, measured VRAM or runtime admission.
The six new AMD/Intel fixtures failed on the previous presenter. All 30 directly compiled presenter cases and seven directly compiled plan contracts passed. Native Windows, Settings/WinUI and physical AMD/Intel or eGPU telemetry: NOT RUN.

## 2026-12-11 -- Fit media discovery controls in narrow Model Hub layouts

Media search uses the shared measured details/action panel rather than a fixed-width field and horizontal row. Refresh keeps its status underneath and both action labels may wrap. Existing control identities, request admission and search/refresh actions are preserved.
Twelve directly compiled layout and source-wiring checks, two source syntax parses and seven directly compiled plan contracts passed. Native Windows, DPI 100/125/150 percent, keyboard focus and real discovery: NOT RUN.

## 2026-12-11 -- Keep saved symbol review text on one line per value

Saved symbol search and exact file outlines now use the same Unicode line-break refusal as indexed location copy. A provider row cannot split its symbol name or relative path onto an extra line; ordinary non-ASCII names stay literal. This changes neither declaration projection nor any file-opening authority.
Two separator fixtures failed before the change. Fourteen directly compiled query, receipt and location-copy checks, two source syntax parses and seven directly compiled plan contracts passed. Native WinUI, LSP and editor interaction: NOT RUN.

## 2026-12-11 -- Add an open-only filter to published coding findings

The coding review card can now hide settled findings without changing the saved review. It can combine open-only and the existing file filter across all pages; toggling resets pagination, while a review-only refresh retains the choice for the same card. Apply, Undo, file access and findings state are untouched.
Nineteen directly compiled paging, open/file filter and review-refresh checks, three source syntax parses and seven directly compiled plan contracts passed. Native WinUI, screen-reader focus and editor integration: NOT RUN.

## 2026-12-11 -- Reject competing external token reports outside the terminal envelope

An external response with explicit usage on a non-terminal frame can no longer attach later terminal counts to the reply. A null placeholder remains compatible and does not consume the one exact report. Visible text, errors, provider routing and tool behavior are unchanged.
Four contradictory or unusable report cases previously kept the counts eligible. Fifty-one source-linked accounting, framing and bridge checks, three source syntax parses and seven directly compiled plan contracts passed. Real provider, token measurement and native Windows: NOT RUN.

## 2026-12-11 -- Make both start-image aspect tolerance boundaries exact

The Desktop advisory and Core start-image validator now compare the exact cross products of the dimensions. Both edges of the existing two-percent tolerance are inclusive, while just-outside references still refuse. Graph fit, image bytes, and media routing are unchanged.
Both exact boundary cases previously failed. Nineteen directly compiled advisory, header-validator and bounds cases passed, plus two source syntax parses and seven directly compiled plan contracts. Native Windows preview, upload, and rendering: NOT RUN.

## 2026-12-11 -- Confirm legacy workflow queue results against the submitted revision

The existing Windows Run dialog no longer equates a parseable legacy reply with a confirmed task graph. It verifies the exact saved revision, step count and distinct task IDs, and labels a mismatch or interrupted reply unconfirmed with duplicate-avoidance guidance. The legacy call is still sent once; recoverable checks and queueing policy are unchanged.
Fourteen directly compiled receipt cases, three source syntax parses and seven directly compiled plan contracts passed. Actual Core transfer, queue execution and native WinUI: NOT RUN.

## 2026-12-11 -- Frame the actual indexed 3D mesh in Chat previews

The GLB wireframe now frames the referenced triangles instead of every accessor position. Unreferenced outliers no longer make an otherwise valid mesh tiny, and a point-only triangle set cannot acquire extent from unused positions. Full indexed bounds, strict position and index validation, triangle sampling, camera controls and editing authority are preserved.
Three baseline fixture outcomes failed; five focused bounds cases and three existing camera, clipping and ruler regressions passed against the actual renderer, plus seven directly compiled plan contracts. Native Windows GLB preview, import and DPI interaction: NOT RUN.

## 2026-12-11 -- Keep one quiescent phase throughout the 4B VRAM baseline

The Windows idle-release watcher now brackets every baseline reading with the same quiescent Core status that preceded the five-sample window. A new job or a replaced terminal receipt during or between readings yields NOT RUN; unchanged terminal receipts do not certify assistant memory attribution. No Core lifecycle, hardware query or release threshold changed.
Fifty-three offline phase checks and seven directly compiled plan contracts passed. The unconfigured cloud invocation exited NOT RUN without querying hardware or Core. Native Windows and real VRAM recovery: NOT RUN.

## 2026-12-11 -- Match discovered media card links to the reviewed publisher file

Discovered media offers now use the same canonical immutable URL as explicit search: each path segment is escaped before it reaches the catalogue card. A missing or invalid publisher identity offers no download URL. Legacy catalogue entries, eligibility, hardware estimates and approval are unchanged.
The previous projection failed nine cases, including paths with spaces or non-ASCII names and absent revisions. Twelve directly compiled URL cases, thirteen offline Trending fixture tests and seven directly compiled plan contracts passed. Native Model Hub, publisher access and download: NOT RUN.

## 2026-12-11 -- Bind offline Trending acceptance to the canonical file URL

The saved-metadata check now reconstructs the exact immutable Hugging Face URL for the retained Trending row and the unrelated explicit lookup. An unchanged but incorrect URL no longer passes; path bounds count UTF-16 units as Core does. No URLs are opened, reported, or used to download anything. Discovery, recommendation, and AUTO authority are unchanged.
The previous checker accepted incorrect URL fixtures and an oversized non-BMP path segment. Thirteen offline fixture tests, the unconfigured NOT RUN exit path, and seven directly compiled plan contracts passed. Native Windows discovery, provider access, download, and measured promotion: NOT RUN.

## 2026-12-11 -- Audit recoverable workflow queue requests in Corporate

The control audit now includes the existing desktop-only recoverable queue request, recording only its fixed action, principal fingerprint and HTTP outcome. A repeat response does not assert a new run, and the read-only queue receipt lookup stays out of the audit. No request fields, response data or authorization changes.
The previous middleware recorded no row for the recoverable control fixture. Seven named in-memory audited outcome and read-isolation cases, two source syntax parses and seven plan contracts passed. Actual Core hosting, execution and native Corporate: NOT RUN.

## 2026-12-11 -- Keep Discover card actions readable at narrow widths

Discover cards no longer reserve a fixed right-hand action column when too little room remains for details. The panel measures existing controls in DIPs and stacks the same children under the details when needed. Localized labels wrap, while existing action admission and polling are unchanged.
Eleven direct layout and source-contract checks, three source syntax parses and seven plan contracts passed. Actual WinUI, keyboard focus/traversal and native DPI 100/125/150 percent: NOT RUN.

## 2026-12-11 -- Report same-adapter benchmark memory as a whole-device delta

The engine matrix no longer subtracts the first hardware row at two times or labels the difference as engine VRAM. It verifies the same single NVIDIA adapter and total between samples, emits no raw identifier, and keeps missing, mixed, or invalid samples unmeasured. Generation results remain separate, with no change to process ownership or release decisions.
Eleven synthetic memory/report checks, three PowerShell parses and seven plan contracts passed. No engine, provider, or GPU sampler was started. Native Windows benchmark and GPU attribution: NOT RUN.

## 2026-12-11 -- Separate unverified AMD/Intel memory from measured exhaustion

Counter values beyond the selected adapter physical dedicated capacity no longer appear as measured zero headroom. Valid zero headroom remains distinct, including plausible use beyond the dynamic budget. Unknown readings still permit no accelerator admission. NVIDIA and shared-memory paths are unchanged.
The previous predicate returned zero for an out-of-range observation. Twenty-three named GPU resolver, budget and presentation cases, two source syntax parses and seven plan contracts passed. Native DXGI/PDH sampling, mixed adapters and Windows UI: NOT RUN.

## 2026-12-11 -- Give comic drafts a dedicated in-chat prose revision action

The latest owned comic draft has a localized compose-only prose revision action. An occupied composer, stale draft, changed reference, or busy/Gaming state cannot start it. Comic turns no longer use generic Edit and continue, which used to overwrite that turn and drop later history; the local story workflow still preserves the previous draft and panel descriptions. No turn is saved or sent by the button.
Twelve named parser, discussion and UI source-contract cases plus fifteen source-linked admission checks, six source syntax parses and seven plan contracts passed. Native WinUI, actual prose inference, pixel generation and visual continuity: NOT RUN.

## 2026-12-11 -- Scope Ollama token evidence to its returned choice

Streaming and buffered Ollama adapters now withhold exact counts if a nonempty choices envelope is ambiguous or names an alternate index. The displayed answer, finish reason, tool behavior, and compatible omitted index remain unchanged.
The previous streamed reply attached aggregate totals to the visible choice in a fixture. Forty-four named source-linked SSE, usage and buffered-frame cases, four source syntax parses and seven plan contracts passed. Actual Core endpoints and native Ollama clients: NOT RUN.

## 2026-12-11 -- Keep external token counts scoped to the visible choice

The external stream continues to display its existing answer text. Exact token reporting now requires an observed, unambiguous single choice; the optional completion ID and terminal SSE evidence remain mandatory where previously applicable. Empty heartbeats remain compatible and no estimate or zero replaces missing usage.
The previous predicate accepted totals after a multi-choice frame. Forty-one named source-linked accounting, SSE framing, cache and wiring cases, two syntax parses and seven plan contracts passed. Actual provider and native reporting: NOT RUN.

## 2026-12-11 -- Find indexed C# finalizers without replacing existing identities

The bounded Roslyn projection appends distinct finalizer rows after the existing budget priorities. It stores only the display heading and physical identifier line. Advancing the C# witness refreshes unchanged C# files, retains existing file and method identities and preserves owner relations. No semantic binding or call inference.
The previous parser omitted both finalizers in the fixture. Nine named parser and real temporary SQLite cases passed (including unchanged-source witness refresh and prior symbol/link regressions), plus three source syntax parses and seven plan contracts. Native editor, LSP and the Windows scale benchmark: NOT RUN.

## 2026-12-11 -- Bind the uploaded start frame to the final video request

Fresh and resumed clips reject a disconnected or changed source frame before observing or submitting the graph. The exact accepted upload name must flow through the built-in Wan or LTX sampler and video output. A later clip cannot silently fall back to text-only. Unconditioned jobs and speech-to-video authority are unchanged.
The previous missing graph gate allowed a detached start link in a fixture. Thirty-nine source-linked bundled graph cases, three source syntax parses and seven plan contracts passed. Actual Core/ComfyUI HTTP, renderer input-byte proof, native codec and visual continuity: NOT RUN.

## 2026-12-11 -- Confirm cache acknowledgements only for the current media process

A successful response is no longer treated as evidence after the managed listener changes, Gaming starts, the endpoint changes, or the request expires. The final strict native owner check is bracketed by the exact process/endpoint fence. An acknowledged request no longer claims VRAM was freed. Dedicated assistant cleanup, authority and retry behavior are unchanged.
The previous success-only predicate falsely confirmed a superseded listener in a fixture. Twenty-seven source-linked acknowledgement, timer, coordinator and cancellation cases, three source syntax parses and seven plan contracts passed. Actual ComfyUI HTTP, native TCP ownership, Gaming transitions and GPU memory recovery: NOT RUN.

## 2026-12-11 -- Explain missing local voice assets without retrying synthesis

The Kokoro one-shot and resident worker emit an exact typed refusal for unavailable local assets. A verified refusal never triggers the one-shot fallback, and cancellation and Gaming fences remain authoritative; other worker failures retain the existing fallback. The standard preview shows a localized recovery hint rather than a playback error. No download, installation or activation.
The previous fallback launched once after a definitive missing-assets fixture; after the change it launched zero times. Twenty-one named source-linked managed cases, six embedded Python worker protocol fixtures, ten source syntax parses and seven plan contracts passed. Actual Core HTTP, Kokoro inference, native WinUI and playback: NOT RUN.

## 2026-12-11 -- Require exact saved citation evidence before displaying ready research drafts

This commit unifies the Windows initial and exact settled review checks. An unapproved or out-of-budget saved collection is withheld; an unsupported draft citation withholds only the draft, with validated sources and known non-ready outcomes preserved. No new searches, changes, or publication.
The previous ready predicate accepted a non-matching quote in a baseline fixture. Fifty-six named read-only presenter, status and citation cases, four source syntax parses and seven plan contracts passed. Actual source retrieval, Core HTTP, and native WinUI: NOT RUN.

## 2026-12-11 -- Require the selected source STL before every bound revision

This commit requires the existing selected file digest on the public API revision path and checks it against regenerated source bytes before a hole or height change. The bore undo retains its existing verification. A legacy or inconsistent revision request cannot fall back to a model or emit an altered copy. Normal Chat sends the same verified receipt for each kind of revision.
The prior Core emitted a revised STL from a non-matching recipe in a before fixture. Six named source-receipt cases, seven existing hole undo and height reset cases, five source syntax parses and seven plan contracts passed. The managed tests use real generated binary geometry and a model stub that fails if called. Native Windows dialogs, actual HTTP and physical printing: NOT RUN.

## 2026-12-11 -- Bind measured shortlist rows to exact reviewed publisher bytes

This commit confirms each challenger digest and length from Core’s verified identity on the response row. The Desktop presenter will not label speeds or a review outcome if the row has an older, missing, mismatched or swapped proof. The reference row carries no challenger pin. No change to measured workloads, admission, routing or AUTO.
Two prior presenter failures reproduced the false attribution. Twenty-four named offline presenter and Core shortlist cases passed, including JSON round trips with fake launch identity, plus seven plan contracts. Full build, native WinUI and physical performance comparison: NOT RUN.

## 2026-12-11 -- Open comic discussion directly from its Chat bubble

This commit replaces the ineffective generic Regenerate action on a comic draft with Discuss this story. The click and existing text command share the exact current owned draft and reference admission; a stale selection is refused. Re-entry preserves the local discussion and never sends or saves on click.
Seven source-linked admission checks, nine named discussion/wiring checks, three source syntax parses and seven plan contracts passed. Native WinUI, actual model discussion and image generation: NOT RUN.

## 2026-12-11 -- Discard text replies to a superseded comic draft

This commit rechecks the exact latest owned draft at the final checkpoint and re-resolves the current reference metadata instead of trusting the captured attachment. Same-length history edits or a changed selection cannot save a late reply. The original text and images are unchanged.
The previous source saved a superseded revision in a direct fixture. Three source-linked flows using a fake Core handler and checkpoint, nine focused prose/ending checks and seven plan contracts passed. Actual Core inference, native history and WinUI: NOT RUN.

## 2026-12-11 -- Remove guessed text transfer controls from Discover recommendations

This commit (base `fe685ce`) retires the filename-stem heuristic from Discover cards and tiers. Text model review is unchanged; the new Manage downloads link leads to exact transfer rows, subject to existing edition policy. Inline media controls remain bound to the exact observed transfer.
Sixteen named Discover and transfer cases, four source syntax parses and seven plan contracts passed. Actual transfer, WinUI and live queue control: NOT RUN.

## 2026-12-11 -- Keep explicit discovery responses within the reviewed repositories

This commit (base `af33ac1`) adds a Core scope guard before applying any explicit adapter response. An unrelated returned row rejects the entire batch, leaving the previously observed candidates and broad receipt intact. Same-repository canonical case normalization is accepted.
One direct old-source failure reproduced the incorrect success; seven named isolated C# tests, two syntax parses and seven plan contracts passed. No provider requests, native WinUI, downloads or actual model runs.

## 2026-12-11 -- Keep stale publisher rows out of current starter model cards

This commit (base `126a318`) validates the advice catalogue time and each online starter row’s own UTC and affirmative public evidence. Settings no longer presents an invalid timestamp as an update. Dated offline cached rows and first-offline examples remain distinct; no download or route changes.
Eighteen named presenter cases, three source syntax parses and seven plan contracts passed. Online publisher API, native WinUI, downloads and actual inference: NOT RUN.

## 2026-12-11 -- Keep a recommended media download separate from model selection

This commit (base `3f54db9`) changes the Settings recommendation action to download only. A matching historical receipt can confirm the transfer, but cannot select whatever file currently has that basename. The existing managed placement, explicit manual selection and guided setup remain unchanged.
Twenty-two named receipt, Discover and Settings wiring cases, four C# syntax parses and seven plan contracts passed. Actual transfer, checkpoint choice, activation and WinUI: NOT RUN.

## 2026-12-11 -- Edit one panel text field without leaving comic discussion

This commit (base `811ba13`) lets the active local discussion save one literal caption or image-description revision, under the same owner/draft/pin fence. The discussion follows only the verified saved child. Unrelated chat actions stay blocked and no renderer or text inference is needed.
Eight named discussion cases, nine literal edit regressions and four source-linked Chat flows with a stub checkpoint passed. Native WinUI, actual persistence and image generation/editing remain NOT RUN.

## 2026-12-11 -- Continue discussing the same story after a text revision

This commit (base `b8427dc`) accepts an exact prose or ending rewrite in local comic discussion, without sending earlier questions to the revision endpoint. Rebind requires a saved owned child of the exact preceding draft and its unchanged pin; the original draft remains.
Seven named offline discussion checks and the source-linked App integration compile passed. Native WinUI, actual inference and image rendering remain NOT RUN.

## 2026-12-11 -- Recognize natural illustrated-story requests in normal Chat

This commit (base `a6f4cc9`) adds bounded English and Italian writing verbs, exact “in”/“with” panel phrasing, Italian vignette terms and singular elision. The existing managed-local text route is unchanged. Ambiguous counts and mixed publication requests are refused; unrelated storytelling remains on its original route.
Twenty-one named checks passed; no actual local inference, WinUI or image generation was run.

## 2026-12-11 -- Preserve confirmed backup restoration when only the view refresh fails

This commit (base `c96af13`) preserves exact confirmed Core restore evidence independently of subsequent view reloads. Reads use current committed settings and do not persist a fallback backup; a retired view or cancelled refresh cannot make the import appear failed. Safe guidance says restart without re-importing. Existing import confirmation, rollback reporting and authority remain unchanged.
Six inert refresh callback cases, three existing receipt regressions, four source syntax parses and seven plan contracts passed. Actual backup, Core HTTP, Windows UI and rollback: NOT RUN.

## 2026-12-11 -- Protect a cancelled training job from late recovery and duplicate starts

This commit (base `2fb651b`) fences one exact training executor, pending recovery and owner cancellation. A duplicate cannot prepare or clear the active process, and process publication shares the short final exclusion with Cancel. Per-entry durable update attempts are ordered separately from state locking. This does not certify crash recovery across OS process start or enable direct GGUF training.
Ten focused managed cases with fake process tokens, two source syntax parses and seven plan contracts passed. Actual process, Windows and durable restart behavior: NOT RUN.

## 2026-12-11 -- Rewrite the complete comic narrative without replacing its panels

This commit (base `3f328df`) adds a natural English/Italian prose-only rewrite with an exact owned parent, bounded revised text and distinct Core acknowledgement. Ordinary draft/discussion/ending protocol remains compatible. Existing art and descriptions are unchanged and might not match the new text. No external provider, actual rendering or silent scope fallback.
Seven named new offline prose cases, two ending regressions, four source syntax parses and seven plan contracts passed. Actual local inference, WinUI and pixel edits: NOT RUN.

## 2026-12-11 -- Warn before rebuilding after an index path casing refusal

This commit (base `503f5b6`) explains recovery from the unchanged case-only incremental refusal. Restoring exact saved spelling and retrying is preferred; an explicit full rebuild may replace indexed identities and remove relationships. The fixture proves the refusal retains an owner link that the existing explicit full path can discard. No automatic rebuild, rename support, permissions or database behavior changes.
Five named SQLite cases in separate isolated processes, two C# syntax parses and seven plan contracts passed. Native NTFS/Windows remains NOT RUN.

## 2026-12-11 -- Show the exact settled research result in the current Windows review

This commit (base `08cc0b3`) uses the existing bounded explicit status read to show only a matching, settled run and its exact approved scope and saved output. A previous run is never substituted, and a later stale/unavailable response retires exact feedback. No host permissions, retry, Stop semantics, source or publication action changes.
Fifty focused offline cases including twelve new settled-run cases, workflow view syntax and seven plan contracts passed. Actual WinUI, live Stop/Gaming pause and interrupted-run recovery: NOT RUN.

## 2026-12-11 -- Label previous-version indexed text in document search

This commit (base `643fb6a`) adds a backward-compatible indexed-file flag for retained previous text and passes it through existing hit hydration to the Documents card. The warning survives restart and skips the metadata-only retry shortcut; exact SHA-256 restoration or a successful replacement removes the flag. No extra query-time reads or citation/ranking changes. Previous unknown failures are not retroactively claimed.
Five focused direct tests including synthetic DOCX and real SQLite old-schema migration, five changed C# source parses and seven plan contracts passed. Actual Core HTTP, Windows WinUI/Office and full suite: NOT RUN.

## 2026-12-11 -- Separate Windows workspace smoke from native renderer isolation evidence

This commit (base `0a265ef`) exposes separate NOT RUN states for AppContainer egress and private resident media isolation in the existing local validation report. Startup, workspace execution and inherited-environment smoke remain distinct. No new native test is launched, no renderer enabled and no other release gate is relaxed.
The isolated architecture/evidence script and seven plan contracts passed. Actual Windows smoke, native egress and resident media worker: NOT RUN.

## 2026-12-11 -- Keep the last searchable document when replacement decoding fails

This commit (base `8356c55`) preserves prior structured or text projection and metadata if an ordinary replacement fails to decode, with a source warning identifying it as a prior version. Failed replacement metadata is never stamped as successfully indexed. Recovery and confirmed deletion use their original distinct paths, and no new-file/metadata-only/archive/cancellation behavior changes.
Four named direct managed cases with temporary SQLite and synthetic DOCX, two C# syntax parses and seven plan contracts passed. Native Windows, real documents and the full suite: NOT RUN.

## 2026-12-11 -- Edit one comic caption or picture description as a new draft

This commit (base `686724b`) handles bilingual literal single-panel edits and saves a parent-linked same-chat revision. It leaves original prose, other panels, previous drafts and media unchanged; it invokes neither inference nor rendering. Oversized, stale or invalid inputs are consumed without falling through to generic Chat.
Nine focused offline cases, three application syntax checks and seven plan contracts passed. Actual WinUI, panel rendering and pixel edits: NOT RUN.

## 2026-12-11 -- Keep media transfer receipts separate from installed model evidence

This commit (base `404cf8b`) removes same-name transfer inference from guided image/video cards and tiers. Only the exact unique pinned transfer can bind card controls, rechecked before action; a completed verified receipt is historical only. Ambiguous records do not permit controls. New publisher review and the independent Downloads manager are retained.
Twelve named managed cases with actual transfer DTOs, Discover syntax and seven plan contracts passed. Actual WinUI, downloads, installed file and runtime: NOT RUN.

## 2026-12-11 -- Continue a local comic discussion without repeating a prefix

This commit (base `fc1973c`) adds an explicit visible local comic discussion in normal Chat with a clear exit. The current owned draft and optional exact pin govern follow-up text; up to three same-mode question/reply pairs stay in transient local context. Other commands require exit, and a stale question is refused instead of falling through. No ordinary provider, story mutation, image operation or mode persistence.
Four named parser, scope and rolling-context cases, inert desktop/Core checks, five source syntax parses, composer XAML structure and seven plan contracts passed. Actual WinUI, local model, provider behavior and rendering: NOT RUN.

## 2026-12-11 -- Checkpoint ordered comic panel attempts without replay

This commit (base `919c025`) adds an isolated sequential panel coordinator and private SQLite journal tied to the exact saved chat draft. It records an attempt before dispatch, verifies the exact job, preserves stable panel IDs and refuses ambiguous replay or stale storage. No Chat route is wired; the journal rejects completed attachment adoption until it can be made crash-safe.
Seven coordinator fixtures, five real temporary SQLite fixtures, application seam syntax and seven plan contracts passed. Actual local renderer, Windows and image output: NOT RUN.
