package com.parux.android.ui.goals

import com.parux.android.core.network.*
import kotlinx.serialization.json.Json
import org.junit.Assert.*
import org.junit.Test

class SavedDraftStageReceiptTest {
    private val savedId = "d56fdfff-f037-42d3-afa7-67790333280f"
    private val differentId = "f269dc4a-c6bb-4224-9005-a6ddecef8fd6"
    private val literal = "The compact tray fits on a narrow desk."
    private val extraction = ResearchStageRouteDto("standard", "standard", "text-vulkan")
    private val synthesis = ResearchStageRouteDto("reasoning", "standard", "text-cuda")
    private val design = ResearchDesignObservationDto("local_model", "small-coder.gguf",
        route = ResearchStageRouteDto("coding", "coding", "text-cuda"))

    @Test fun exactAuthorizedReadbackKeepsIndependentStageReceipts() {
        val detail = detail()
        val draft = detail.sharedDraft()!!
        assertEquals(SavedDraftStageReceipt("small-extractor.gguf", extraction, false),
            detail.savedDraftStageReceipt(draft, SavedDraftStage.EXTRACTION))
        assertEquals(SavedDraftStageReceipt("small-drafter.gguf", synthesis, true),
            detail.savedDraftStageReceipt(draft, SavedDraftStage.SYNTHESIS))
        assertEquals(SavedDraftStageReceipt("small-coder.gguf", design.route!!, false),
            detail.savedDraftStageReceipt(draft, SavedDraftStage.DESIGN, draft.ideas!!.single()))
        assertNull(detail.savedDraftStageReceipt(draft, SavedDraftStage.DESIGN, draft.ideas.single().copy()))
    }

    @Test fun validWireReopenRequiresTheNewExactDraftAndNewExactIdeaInstances() {
        val old = detail()
        val wire = Json.encodeToString(MobileResearchDetailsDto.serializer(), old)
        val reopened = Json.decodeFromString(MobileResearchDetailsDto.serializer(), wire)
        val previous = old.sharedDraft()!!
        val current = reopened.sharedDraft()!!
        assertEquals(previous, current)
        assertNull(reopened.savedDraftStageReceipt(previous, SavedDraftStage.EXTRACTION))
        assertNull(reopened.savedDraftStageReceipt(current, SavedDraftStage.DESIGN, previous.ideas!!.single()))
        assertNotNull(reopened.savedDraftStageReceipt(current, SavedDraftStage.DESIGN, current.ideas!!.single()))
    }

    @Test fun completedPreviousDraftKeepsHistoricalTraceDuringAnotherExactRun() {
        val previous = detail().withSchedule {
            it.copy(lastSettledRunId = null, lastOutcome = null, running = true,
                activeRunId = differentId, waitingToResume = true, enabled = false)
        }
        assertEquals(SavedCollectionOrigin.PREVIOUS, previous.savedCollectionOrigin())
        assertNotNull(previous.savedDraftStageReceipt(previous.sharedDraft()!!, SavedDraftStage.SYNTHESIS))
        val afterLaterFailure = detail().withSchedule { it.copy(lastSettledRunId = differentId, lastOutcome = "failed") }
        assertNotNull(afterLaterFailure.savedDraftStageReceipt(afterLaterFailure.sharedDraft()!!, SavedDraftStage.SYNTHESIS))
    }

    @Test fun activeUnknownAndContradictorySavedRunCannotCertifyStageButKeepAuthorizedText() {
        val detail = detail()
        val cases = listOf(
            detail.withSchedule { it.copy(lastSettledRunId = differentId, running = true, activeRunId = savedId) },
            detail.withSchedule { it.copy(lastSettledRunId = null, lastOutcome = null) },
            detail.withSchedule { it.copy(running = true, activeRunId = savedId.uppercase()) },
            detail.withSchedule { it.copy(running = true, activeRunId = null) },
            detail.withSchedule { it.copy(running = false, activeRunId = differentId) },
            detail.withSchedule { it.copy(lastOutcome = "draft_finished") },
            detail.withSchedule { it.copy(lastOutcome = "failed") }
        )
        cases.forEach { candidate ->
            val displayed = candidate.sharedDraft()!!
            assertEquals("Sort desk cables", displayed.ideas!!.single().idea)
            assertNull(candidate.savedDraftStageReceipt(displayed, SavedDraftStage.EXTRACTION))
            assertNull(candidate.savedDraftStageReceipt(displayed, SavedDraftStage.SYNTHESIS))
        }
    }

    @Test fun crossCollectionUnsharedAndQuoteMismatchDoNotExposeTrace() {
        val detail = detail()
        val draft = detail.lastDraft!!
        val cases = listOf(
            detail.copy(lastCollection = detail.lastCollection!!.copy(runId = differentId)),
            detail.withSchedule { it.copy(localDraft = false) },
            detail.copy(overview = detail.overview.copy(canReadDraft = false)),
            detail.copy(lastDraft = draft.copy(evidence = listOf(ResearchDraftQuoteDto(1,
                "This passage is not in the approved collection."))))
        )
        cases.forEach { candidate ->
            assertNull(candidate.sharedDraft())
            assertNull(candidate.savedDraftStageReceipt(draft, SavedDraftStage.EXTRACTION))
        }
    }

    @Test fun crossStageRemoteAndContradictoryFallbackFactsAreUnconfirmedWithoutHidingOtherStage() {
        val cases = listOf(
            extraction.copy(requestedRole = "reasoning") to false,
            extraction.copy(resolvedRole = "reasoning") to true,
            extraction.copy(resolvedRole = "remote") to false,
            extraction.copy(runtimeBackend = "cloud") to false,
            null to true,
            null to false
        )
        cases.forEach { (route, fallback) ->
            val detail = detail().withDraft { it.copy(extractionRoute = route, extractionUsedFallback = fallback) }
            val displayed = detail.sharedDraft()!!
            assertNull(detail.savedDraftStageReceipt(displayed, SavedDraftStage.EXTRACTION))
            assertEquals(SavedDraftStageReceipt("small-drafter.gguf", synthesis, true),
                detail.savedDraftStageReceipt(displayed, SavedDraftStage.SYNTHESIS))
        }
    }

    @Test fun absentOrPathLikeModelLabelsAreNotPrintedAsCompletedRouteEvidence() {
        listOf(null, "C:\\private\\hidden.gguf", "relative/name.gguf", "remote:alias.gguf",
            "unsafe\u202e.gguf", "newline\n.gguf", " Model.gguf", "name.txt", "a".repeat(256) + ".gguf")
            .forEach { label ->
                val detail = detail().withDraft { it.copy(extractionModel = label) }
                assertNull(detail.savedDraftStageReceipt(detail.sharedDraft()!!, SavedDraftStage.EXTRACTION))
            }
    }

    @Test fun printableModelIsBoundToExactIdeaAndOrdinaryDraftCannotBorrowIt() {
        val detail = detail().withDraft { it.copy(printableDesignRequested = false) }
        val draft = detail.sharedDraft()!!
        assertNull(detail.savedDraftStageReceipt(draft, SavedDraftStage.DESIGN, draft.ideas!!.single()))
        val templateDraft = detail().withDraft { it.copy(ideas = listOf(it.ideas!!.single().copy(
            design = ResearchDesignObservationDto("reference_template")))) }
        val displayed = templateDraft.sharedDraft()!!
        assertTrue(displayed.ideas!!.single().design!!.isDisplayable())
        assertNull(templateDraft.savedDraftStageReceipt(displayed, SavedDraftStage.DESIGN, displayed.ideas.single()))
    }

    private fun detail(): MobileResearchDetailsDto {
        val scope = ResearchSourceScopeDto("desk organization", listOf("desk.example"), 2)
        val approval = ResearchScopeApprovalDto("reviewed", scope, 60)
        val schedule = ResearchScheduleOverviewDto(approval, true, running = false,
            lastOutcome = "draft_ready", lastSettledRunId = savedId, localDraft = true)
        val pages = listOf(ResearchSchedulePageDto("https://desk.example/summary", "Desk tray",
            literal, false, "2026-12-05T13:02:00Z"))
        val collection = ResearchScheduleCollectionDto(savedId, "2026-12-05T13:05:00Z",
            ResearchScheduleBatchDto(pages, 1, 0, 0, 0))
        val draft = ResearchSavedDraftDto(savedId, "ready", listOf(ResearchDraftQuoteDto(1, literal)),
            listOf(ResearchDraftIdeaDto("Sort desk cables", "Fits one tray", listOf(1), design)),
            "small-extractor.gguf", "small-drafter.gguf", synthesisUsedFallback = true,
            extractionRoute = extraction, synthesisRoute = synthesis, printableDesignRequested = true)
        return MobileResearchDetailsDto(MobileResearchScheduleDto(schedule, true, true), collection, draft)
    }

    private fun MobileResearchDetailsDto.withDraft(change: (ResearchSavedDraftDto) -> ResearchSavedDraftDto) =
        copy(lastDraft = change(lastDraft!!))

    private fun MobileResearchDetailsDto.withSchedule(change: (ResearchScheduleOverviewDto) -> ResearchScheduleOverviewDto) =
        copy(overview = overview.copy(schedule = change(overview.schedule)))
}
