# Requirements traceability matrix

Initial confirmed release evidence for the 2 December 2026 tranche. This is
not the full set of mandatory requirements. Historical tests only support their
original source and artifact. See the [gap register](MASTER_GAP_REGISTER.md).
Raw local reports are not for commit or public sharing.

| Requirement | Component / implementation | Acceptance test | Result | Evidence revision |
|---|---|---|---|---|
| PRX-COR-001: strict acceptance cannot pass when a required stage is missing or malformed | Corporate evaluator | `tests/corporate/test-grounded-acceptance.ps1` | PASS, PowerShell on Linux | `180ef301` |
| PRX-COR-002: clean standard-user CPU-only package starts offline and answers from a synthetic corpus | Corporate Windows package | `tests/corporate/measure-corporate-lite.ps1 -ZipPath <bundled-zip> -EnforceAcceptance -UnicodeSpacesPath -ReadOnlyDataRoot` | BLOCKED in available Linux environment | None for current candidate |
| PRX-QA-001a: missing, failed and zero-test reports cannot pass | TRX parser | `tools/validation-runs/test-trx-evidence.ps1` and actual Linux PASS/FAIL TRX cross-check | PASS | `12d43af0` |
| PRX-QA-001b: Windows suites generate unique evidence by suite and reject skipped AppContainer execution | Local Windows runner | `tools/validation-runs/verify-main-local.ps1 -FullSuite -SandboxSmoke -UiSmoke` | NOT RUN on Windows; Linux platform refusal and selection of 31 compiled focused classes checked | `e70753fd` (source and portable evidence only) |
| PRX-MEDIA-001: selected artifacts resolve only within saved-output boundaries | Core output validation and recovery | `ComfySavedOutputValidatorTests`, `MediaJobRecoveryTests` | PASS in a selected Linux suite (81/81); Windows NOT RUN | `4ea017b9` |
| PRX-AND-001: completed non-private turn is available in history after Core restart | Android companion/Core | Pair and send known turn; restart isolated Core with the same data directory; reopen history and verify exact conversation and turns | 102 Gradle unit tests PASS; paired-device acceptance NOT RUN | `0ddd71f1`, `c65dde2c` |
| PRX-AND-002: completed media has an authorized durable conversation reference | Android companion/Core | Reopen after both components restart; verify status/preview and no second submission | 68 Core and 102 Android tests PASS for migration, pairing-scoped references and media-only history; paired device NOT RUN | `d2dd4c33`, `c65dde2c` |
| PRX-GAM-001: lifecycle, user theme safety and performance | Playnite/Aniky, resource manager, physical Windows PC | Native lock/rollback, console return, pad/HDR/eGPU, paired FPS baseline and PaRuX runs | BLOCKED on native environment; distinct Linux Playnite lock test failed | No current native evidence |
| PRX-GAM-002: add labels only for measured raw input layout without changing bindings | Controller live diagnostics | `ControllerLiveModelTests`, `PadMappingPresetsTests`, Windows device check | 58 selected Linux tests PASS, native device NOT RUN | `1f11cfbc` |
| PRX-QA-003: prerequisite report never counts an inferred hardware result | Local prerequisite inventory | Run inventory on Linux and verify BLOCKED, then compare Windows discovery with actual host | Linux platform result PASS; Windows branch NOT RUN | Current checkpoint |
| PRX-RAG-001: failed RAG writes do not replace previously indexed content and can recover | SQLite Knowledge index | Commit a known corpus, force SQLite page exhaustion, reopen and retry; separately exhaust a disposable Windows volume | 43 selected Linux xUnit tests PASS; Windows volume NOT RUN | `7ef0ed8d` |
| PRX-RAG-002: nested supported documents preserve virtual citations and bounded reads | Archive extraction | Test nested PDF/DOCX/PPTX/XLSX/7z citations, limits and no staged content; validate remaining archive/document formats | 36 extractor test methods PASS against fresh Linux production build; further scope and native acceptance pending | `7b6a7662` |
| PRX-AI-001: only the current Model Hub refresh can publish data, errors or busy state | WinUI refresh ownership | Inject delayed/non-cooperative providers and overlapping refresh requests; repeat lifecycle through WinUI | 17 portable tests PASS; WinUI NOT RUN | `3a4b1cd6` |
| PRX-GAM-003: opted-in portable archives obey the install quota before publication | GameDownloadManager, HTTP transfer and portable installer | Announce a response over the 8 GiB quota from a loopback server without allocating it; confirm no archive, install or registration. Native transfer and torrent separately | Combined Linux xUnit 168/168; Windows/torrent NOT RUN | `3bd0b098` |
| PRX-RAG-003: RAR handling is bounded before any decompression | SharpCompress or isolated decoder | Genuine supported archive, safe redirection refusal and independently bounded memory; no fixture decoding yet | BLOCKED; RAR not enabled | SharpCompress 0.50.4 API and source review |
| PRX-GAM-004: Console startup and stop do not race | Shell session coordinator and Core support-app routes | Inject delayed start, stop results, rapid re-entry; verify physical Playnite/XOutput and manual processes | 74 selected Linux xUnit tests PASS; native Windows NOT RUN | `04608079` |
| PRX-GAM-005: conflicting recorded ZIP overlays are not installed | Mod install service and receipts | Case-insensitive same-target fixtures, restart, tampered files and preserved destination | 39 selected Linux xUnit tests PASS; real loader NOT RUN | `c82d0609` |
| PRX-PKG-001: reproducible installables and signing handoff | Windows MSI, Corporate Portable and Android build | Clean MSI install/upgrade/uninstall, packaged Corporate validation, APK build and device validation; bind exact MSI bytes to distinct clean/upgrade reports | Android technical APK build and portable MSI evidence tests PASS; native lifecycle and full candidate set NOT RUN | `c65dde2c`, `d08718f8` |

Release readiness is **not established**. Coverage and completion percentages
are unreported until there is a complete, deduplicated eligible denominator
and mandatory outcomes bound to the candidate source/artifacts.
