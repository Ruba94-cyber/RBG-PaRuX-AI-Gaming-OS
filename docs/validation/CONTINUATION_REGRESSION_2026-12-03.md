# PaRuX continuation regression, 3 December 2026

| Evidence | Result |
|---|---|
| Verified checkout identity | `0095fd636812f32ee5db9efa429fb5ff32e74bf2`; every tracked path matched the fetched revision |
| Platform and runner | Linux, .NET SDK 10.0.302, Release managed assembly |
| Current-run TRX | **1,042 executed, 1,042 passed, 0 failed, 0 reported skipped**, 54 test classes |
| Test duration | 41 seconds for this selection on the validation host; not startup or production performance |
| Portable packaging checks | Four PowerShell ASTs, inert exact receipt/clean Git/unchanged artifact/no-overwrite checks passed; 67 Python test-tool checks passed |
| Native scope | **NOT RUN**: clean Windows MSI/Corporate install or portable lifecycle, Windows UI/speech, physical Playnite/controller/GPU/FPS, Android connection and live provider tests |

The selection is an integration regression over recent PaRuX changes: document
retrieval and archive behavior; storage and desktop contracts; Gaming downloads,
mod placement and local emulator saves; Corporate model admission and local
resource safeguards; audio queue/preview; MCP and restricted connector fixtures;
and media output recovery. It is not the full managed suite. Some existing test
bodies intentionally do not exercise Windows-only paths on Linux even if the
runner did not report a skip. Do not convert that to native PASS.

The managed coverage row is a separate [instrumented
measurement](BRANCH_COVERAGE_BASELINE_2026-12-02.md); this 1,042-test run was
not instrumented and does not establish 90% branch coverage. Neither the
regression nor the separate unsigned Android technical APK establishes release
readiness.

## Reproduction

Build the same checkout in Release using the local SDK and dependencies. Join
the following literal filter fragments using `|`, prefixing each with
`FullyQualifiedName~`. Pass that as `--filter` to
`dotnet test tests/PaRuX.Server.Tests/PaRuX.Server.Tests.csproj -c Release`.
Keep the explicit TRX and verify nonzero execution.

```text
GameDownloadManagerTests
GameDownloadTorrentTests
PortableGameInstallServiceTests
GenericExtractorTests
KnowledgeIndexTests
StreamingMcpToolLoopTests
KnowledgeLargePdfTests
KnowledgeAnnTests
KnowledgeLksTests
KnowledgeRerankTests
KnowledgeRetrievalModeTests
KnowledgeAutoRecoveryTests
KnowledgeWatchAndRetrievalTests
KnowledgeSkillsTests
KnowledgeBrowserToolsTests
KnowledgeSpreadsheetHeaderTests
ArchiveWorkerProtocolTests
ArchiveWorkerAdmissionTests
PlayniteThemeFileTests
StoreEditionPolicyTests
SafeArchiveExtractorTests.ExtractAsync_writes_nested_entries_inside_destination
SafeArchiveExtractorTests.ExtractAsync_uses_archive_signature_when_extension_says_7z
SafeArchiveExtractorTests.ExtractAsync_reads_7z_entries_sequentially
SafeArchiveExtractorTests.ExtractAsync_enforces_expanded_size_limit_using_real_bytes
SafeArchiveExtractorTests.Zip_decoder_never_overwrites_a_preexisting_destination_file
SafeArchiveExtractorTests.Zip_duplicate_entries_preserve_first_complete_file_without_staging_debris
CorporateSmallModelFallbackTests
CorporateCpuMemoryPlannerTests
CorporateCommitAdmissionTests
CorporateDynamicMemoryTests
CorporateRuntime
VramProbe
McpOAuthCallbackStateTests
McpRemoteServerTests
McpEndpointPolicyTests
McpTransportModeTests
GoogleDriveFolderReaderTests
MicrosoftGraphInboxReaderTests
MicrosoftInboxGrantCoordinatorTests
GameModDropIn
GameAssetModEndpointsTests
GamesToolsViewContractTests
EmulatorSaveFolder
EmulatorAlternateChoiceTests
EmulatorAlternateUiPolicyTests
GameSaveBackupServiceTests
GameSaveRestoreTests
GameSaveLocationHintsTests
SpeechPcmPlaybackQueueTests
VoicePreviewSessionTests
SpeechTimingPresenterTests
SpeechPcmWavStreamWriterTests
HistoryBackupSafetyTests
ProfileSurfaceUiContractTests
SeptemberCloseoutHardeningContractTests
SqlitePoolIsolationTests
MediaJobRecoveryTests
ComfySavedOutputValidatorTests
OnnxIdleUnloadConcurrencyTests
```
