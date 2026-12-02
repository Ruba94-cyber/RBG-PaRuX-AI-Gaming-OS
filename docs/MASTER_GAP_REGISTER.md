# Master gap register

This register supplements the [canonical execution plan](../PARUX_EXECUTION_PLAN.md);
it does not replace the plan or change release scope. The historical [1 December audit](PLAN_AUDIT_2026-12-01.md)
contains the detailed pre-baseline inventory. Its 127 MISSING-CODE classifications
are an audit snapshot, not today's deduplicated count of missing mandatory requirements.
Reconcile historical rows against source, current scope and tests before importing or closing
them. Several plan rows describe the same behavior; some were superseded or implemented later.


Export the historical inputs with `python3 tools/export-gap-audit.py --summary` or
`python3 tools/export-gap-audit.py > audit-input.tsv`. The output assigns durable
audit IDs and overlays [explicit current decisions](gap-reconciliation.json)
without changing the historical classification. Unreviewed rows remain
`NOT RECONCILED`; use `--raw` for the untouched audit. The 669 raw rows
include references and mixed classifications and are not a completion
denominator. For each row, record the exact revision, evidence and next
step, including a reason when scope supersedes historical work.

## Confirmed active register: 2 December 2026

Starting revision: `4e255875f464793b40a1112240df07e7401ed949`.
The table is an initial confirmed tranche, not a complete backlog.

| ID | Module | Gap / initial state | Priority / severity | Required change, dependencies and verification | Evidence / commit | State |
|---|---|---|---|---|---|---|
| PRX-COR-001 | Corporate test harness | Missing or malformed mandated stage results could pass strict evaluation; positive fixture stale / PARTIAL | P0 / high release-gate impact | Require Boolean PASS when required, test missing/false/malformed/true, then run strict package on Windows under PRX-COR-002 | Portable evaluator passed; baseline failed. `180ef3014432a616acae3c43a9083d35c8da1eb5`; recovery evidence hardened in `ea05dd50` | CLOSED (evaluator only) |
| PRX-COR-002 | Corporate package | Current build has no clean-machine evidence / PARTIAL | P0 / high | Windows CPU-only 8–16 GB, non-admin clean profile, model-bearing package, strict offline RAG, Unicode/read-only, recovery and low-memory evidence | NOT RUN; Windows host and candidate package required | BLOCKED |
| PRX-QA-001 | Validation runner | Filter could exit successfully without usable current-run proof / PARTIAL | P0 / high release-gate impact | Separate run directories and parse test counts from fresh TRX. Preserve skipped counts and require execution for AppContainer smoke | Parser and portable tests PASS; actual TRX and all 31 focused compiled classes verified, missing classes rejected (`e70753fd`) | IMPLEMENTED; Windows runner NOT RUN |
| PRX-QA-002 | Release matrix | Matched mandatory-requirement and execution totals not current / PARTIAL | P0 / high | Reconcile current code and scoped tests against the plan; count blocked and failed gates separately | Historical input export and initial register; no completion denominator yet | IN DEVELOPMENT |
| PRX-MEDIA-001 | Core media recovery | Engine-reported separators interpreted differently across hosts / FAILED | P1 / medium | Use consistent saved-output path handling and match current host containment semantics; test nested outputs and recovery | Focused Linux suite 81 PASS, 0 FAIL, 0 skipped. `4ea017b93e7c16b382d7edf269d22b0cd34a6940` | VERIFIED on Linux; NOT RUN on Windows |
| PRX-AND-001 | Android text history | Save and refresh unordered; unconfirmed saves silent / PARTIAL | P1 / high | Order writes and refresh, guard session identity, report failures; unit/build then real paired Core restart and history round trip | Integrated `0ddd71f1`; 102 Android Gradle unit tests PASS, including chat ordering and media policy. Paired device restart remains NOT RUN | PARTIAL |
| PRX-AND-002 | Android media history | Media receipt session-only / PARTIAL | P1 / medium | Persist authorized minimal media references per conversation; test restart, authorization and absence of duplicate submission | Core scoped references, legacy compatibility and accepted-vs-unconfirmed receipt verified in 66 selected Linux tests (`5b9da462`); Android saved-chat support (`0ddd71f1`), media-only entries and older result navigation (`c65dde2c`) integrated. 68 scoped Core tests and 102 Android unit tests PASS; real paired restart, expired results and Windows remain to verify | PARTIAL |
| PRX-GAM-001 | Console / Playnite | Native lifecycle and peripherals not accepted on current source / PARTIAL | P0 / high | Windows Playnite and Aniky, owner-managed rules, theme-swap and restore; physical controller, HDR/TV, eGPU; repeat FPS tests with matched conditions | Broad Linux diagnostic 113 PASS / 2 FAIL; media failure corrected in a separate run. Playnite folder-lock behavior remains not verified on Windows | BLOCKED for Windows acceptance |
| PRX-GAM-002 | Controller diagnostics | Only raw indexes shown for every layout / PARTIAL | P2 / low | Label buttons only where the hardware identity and mapping are established. Preserve raw indexes and bindings; verify on device | Stadia measured-layout mapping implemented; 58 selected Linux tests passed, WinUI and device NOT RUN. `1f11cfbc` | PARTIAL |
| PRX-QA-003 | Windows acceptance prerequisites | No shareable prerequisite inventory / MISSING | P1 / medium | Read-only inventory of host platform and observed software, without identifiers or inferred acceptance | Linux output records BLOCKED and omits Windows hardware. Windows discovery NOT RUN | IMPLEMENTED |
| PRX-RAG-001 | Knowledge index | Recovery from failed writes lacked native database evidence / PARTIAL | P1 / high | Verify existing index survives a quota failure and retry; test a real disposable Windows volume separately | Native SQLite quota case, 43 selected Linux xUnit tests PASS (`7ef0ed8d`); volume-level Windows test NOT RUN | PARTIAL |
| PRX-RAG-002 | Nested archives | Supported types and virtual source fidelity incomplete / PARTIAL | P1 / medium | Index supported documents under shared quotas without staging; validate remaining formats and end-to-end citations | 32 extractor test methods against a fresh production build PASS, including nested PDF and DOCX (`b802d2b6`); 40 PASS after bounded PPTX, XLSX, Outlook MSG and Word 97 DOC (`436a9939`); remaining formats and acceptance open | PARTIAL |
| PRX-AI-001 | Model Hub | Delayed refreshes could use a disposed request or publish stale state / PARTIAL | P1 / medium | Test non-cooperative provider completion, superseding refresh, view unload and stale error state | 17 portable tests PASS (`3a4b1cd6`); WinUI NOT RUN | PARTIAL |
| PRX-GAM-003 | Downloads / portable deploy | Transfer could fetch a ZIP exceeding the deployer's own archive limit / PARTIAL | P1 / medium | Share transfer/deploy limit for opt-in ZIP; prevent publication when exceeded; verify lock and retry semantics | Combined Linux xUnit 168/168 at `3bd0b098` including loopback over-limit case and exclusive install lease; native Windows and seeded torrent remain open | PARTIAL |
| PRX-RAG-003 | RAR extraction | Pinned RAR API cannot cap decoder memory before reading / MISSING | P1 / medium | Use a maintained preflight/capped API or isolate decoder resources before accepting RAR input | Pinned SharpCompress 0.50.4 source and installed public API checked; caller output limits cannot cap header-driven dictionary allocation. RAR remains disabled | BLOCKED |
| PRX-GAM-004 | Console support apps | Pending startup could race Console exit / PARTIAL | P1 / medium | Join dispatched start and confirmed owner-scoped stop; validate all launch paths and real process lifecycle | 74 selected Linux xUnit tests PASS for explicit start/stop (`04608079`); 50 linked tests PASS for owned Desktop handoff (`14ea27ce`); direct routes and native Playnite/XOutput NOT RUN | PARTIAL |
| PRX-GAM-005 | Mod overlays | Multiple verified ZIPs could target the same asset / PARTIAL | P1 / medium | Refuse duplicate/conflicting recorded assets without writing; provide read-only preview and verify real loader | 59 backend tests and 10 linked policy tests PASS for preview and backup (`e48c6f84`, `0f4b5512`); no actual disable/re-enable or live loader acceptance | PARTIAL |
| PRX-RAG-004 | Retrieval cancellation | A delayed reranker could publish fallback hits after the user cancelled / FAILED | P1 / high | Distinguish cancellation of the search from independent provider failure; no index init or stale hits after cancellation | 74 selected Linux xUnit tests PASS (`acf6050b`); native RAG interaction NOT RUN | PARTIAL |
| PRX-COR-003 | Sensitive path policy | Windows path lexical cases and policy skip evidence failed in Linux diagnostics / FAILED | P1 / high | Block reserved roots and sensitive leaves without content reads; verify native ACL and actual Corporate folder imports | 22 focused Linux xUnit tests PASS (`49253624`); current Windows ACL and clean package NOT RUN | PARTIAL |
| PRX-QA-004 | Critical branch coverage | No measured, complete, mandatory critical scope at 90% / PARTIAL | P0 / high | Freeze required scope and tests, attach passing TRX and branch counters, add missing cases | [Measured scoped baseline](validation/BRANCH_COVERAGE_BASELINE_2026-12-02.md) below target; numeric checker tested (`913f2840`) | PARTIAL |
| PRX-PKG-001 | MSI / Corporate / Android | No current unsigned candidate set / MISSING | P0 / high | Build supported artifacts, test clean install/upgrade/uninstall or portable lifecycle, produce SBOM, checksums and signing handoff | Structured Corporate report can bind tested archive SHA-256 and declared manifest source (`b05b0538`); MSI harness requires disposable clean Windows, distinct evidence, and observed upgrade/downgrade proof (`5020e376`), and binds each lifecycle report to the measured MSI SHA-256 and requires both correctly bound acceptance lanes (`d08718f8`, `7051e3da`); Android technical unsigned APK built at `c65dde2c`, with SHA-256 `8d0f275b71c7b9ef4cb011df10e4d71f94c4ae07d1e36a662fb6462b6341a3c4`; no full candidate set | PARTIAL |

Standard Portable was previously discontinued; the current plan lists MSI, Corporate Lite
portable and Android companion. Do not revive a discontinued distribution or use its historical
pass as proof for the current candidate. Refer to the [traceability matrix](REQUIREMENTS_TRACEABILITY_MATRIX.md).

Related open issues: [#7 Corporate low-memory recovery](https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/issues/7),
[#10 Playnite focus and launch](https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/issues/10) and
[#11 HDR/VRR lifecycle](https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/issues/11).
Do not close them based on source-only or simulated results.
