package com.parux.android.ui.goals

import com.parux.android.R
import com.parux.android.core.network.MobileResearchDetailsDto
import com.parux.android.core.network.ResearchDraftQuoteDto
import com.parux.android.core.network.ResearchDraftIdeaDto
import com.parux.android.core.network.MobileResearchScheduleDto
import com.parux.android.core.network.ResearchScheduleOverviewDto
import com.parux.android.core.network.ResearchScopeApprovalDto
import com.parux.android.core.network.ResearchSourceScopeDto
import com.parux.android.core.network.SetMobileResearchScheduleDto
import com.parux.android.core.network.ResearchSavedDraftDto
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ResearchSchedulePolicyTest {
    private val source = ResearchSourceScopeDto("public trends", listOf("one.example.com"), 4)
    private fun details(canChange: Boolean = true, enabled: Boolean = false) = MobileResearchDetailsDto(
        MobileResearchScheduleDto(ResearchScheduleOverviewDto(
            ResearchScopeApprovalDto("immutable-revision", source, 60), enabled, running = false
        ), canChange)
    )

    @Test fun reviewOnlyAppliesToItsExactPcSessionAndCurrentDetail() {
        val pc = listOf("same-address")
        val review = details()
        val lease = ResearchScheduleSession(pc)
        assertTrue(lease.canApply(pc, review, review, true))
        assertFalse(lease.canApply(listOf("same-address"), review, review, true))
        assertFalse(lease.canApply(pc, review, details(), true))
        assertFalse(lease.canApply(pc, review, null, true))
        assertFalse(lease.canApply(null, review, review, true))
    }

    @Test fun viewersCannotApplyAndOperatorsCanOnlyChangeState() {
        val pc = Any()
        val lease = ResearchScheduleSession(pc)
        val view = details(canChange = false)
        val active = details(enabled = true)
        val inactive = details()
        assertFalse(lease.canApply(pc, view, view, true))
        assertFalse(lease.canApply(pc, active, active, true))
        assertFalse(lease.canApply(pc, inactive, inactive, false))
        assertTrue(lease.canApply(pc, active, active, false))
        assertTrue(lease.canApply(pc, inactive, inactive, true))
    }
    @Test fun waitingForThePcIsNotDisplayedAsRunningAndCanStillBeStopped() {
        val pc = Any()
        val lease = ResearchScheduleSession(pc)
        val current = details(enabled = true)
        val old = current.overview.schedule
        val olderCore = Json.decodeFromString<ResearchScheduleOverviewDto>(Json.encodeToString(ResearchScheduleOverviewDto.serializer(), old))
        assertFalse(olderCore.waitingToResume)
        val waiting = old.copy(running = true, activeRunId = "active-claim", waitingToResume = true)
        val decoded = Json.decodeFromString<ResearchScheduleOverviewDto>(Json.encodeToString(ResearchScheduleOverviewDto.serializer(), waiting))
        assertTrue(decoded.waitingToResume)
        assertEquals(R.string.research_schedule_waiting_to_resume, decoded.statusLabel())
        assertEquals(R.string.research_schedule_paused, decoded.copy(enabled = false).statusLabel())
        assertEquals(R.string.research_schedule_stop_requested, decoded.copy(stopRequested = true).statusLabel())
        val pending = current.copy(overview = current.overview.copy(schedule = decoded))
        assertTrue(lease.canStop(pc, pending, pending))
        assertFalse(lease.canStop(Any(), pending, pending))
    }

    @Test fun deserializesDesktopSharedEvidenceAndReadOnlyState() {
        val json = Json { ignoreUnknownKeys = true }
        val payload = """
            {
              "overview": {
                "schedule": {
                  "approval": {"revision":"abc","scope":{"searchPhrase":"design","approvedHosts":["one.example.com"],"maxPages":4},
                    "intervalMinutes":60,"approvedUtc":"2026-12-05T12:00:00Z"},
                  "enabled":true,"nextDueUtc":"2026-12-05T14:00:00Z","running":false,"lastOutcome":"collected"
                },
                "canChangeSchedule":false
              },
              "lastCollection": {"runId":"run","savedUtc":"2026-12-05T13:02:00Z","result":{
                "pages":[{"url":"https://one.example.com/source","title":"Article","excerpt":"Observed","truncated":false,
                  "retrievedUtc":"2026-12-05T13:01:00Z","declaredPublication":{"value":"2026-12-01","precision":"date"}}],
                "attemptedPages":1,"duplicateExcerpts":0,"unavailableHosts":0,"unreadablePages":0
              }}
            }
        """.trimIndent()
        val decoded = json.decodeFromString<MobileResearchDetailsDto>(payload)
        assertFalse(decoded.overview.canChangeSchedule)
        assertEquals("abc", decoded.overview.schedule.approval.revision)
        assertEquals("Observed", decoded.lastCollection?.result?.pages?.single()?.excerpt)
        assertEquals("2026-12-01", decoded.lastCollection?.result?.pages?.single()?.declaredPublication?.value)
        assertEquals("2026-12-05T13:01:00Z", decoded.lastCollection?.result?.pages?.single()?.retrievedUtc)
    }

    @Test fun socialDraftLabelIsAdditiveForOlderCoreVersions() {
        val base = """{"runId":"fixture-run","outcome":"ready"}"""
        assertFalse(Json.decodeFromString<ResearchSavedDraftDto>(base).socialDraftOnly)
        val current = """{"runId":"fixture-run","outcome":"ready","socialDraftOnly":true}"""
        assertTrue(Json.decodeFromString<ResearchSavedDraftDto>(current).socialDraftOnly)
    }

    @Test fun sharedDraftRequiresPermissionAndExactSavedSourceReceipt() {
        val payload = """
            {
              "overview": {
                "schedule": {
                  "approval":{"revision":"abc","scope":{"searchPhrase":"design","approvedHosts":["one.example.com"],"maxPages":4},"intervalMinutes":60},
                  "enabled":true,"running":false,"localDraft":true,"lastOutcome":"draft_ready"
                },
                "canChangeSchedule":false,"canReadDraft":true
              },
              "lastCollection":{"runId":"run","savedUtc":"2026-12-05T13:02:00Z","result":{
                "pages":[{"url":"https://one.example.com/source","title":"Article","excerpt":"Tested lightweight mounts on replicas.","truncated":false,
                  "retrievedUtc":"2026-12-05T13:01:00Z"}],
                "attemptedPages":1,"duplicateExcerpts":0,"unavailableHosts":0,"unreadablePages":0
              }},
              "lastDraft":{"runId":"run","outcome":"ready","evidence":[{"sourceIndex":1,"quote":"Tested lightweight mounts on replicas."}],
                "ideas":[{"idea":"Try a lightweight mount.","uncertainty":"Weight not reported.","evidenceIds":[1],
                  "printablePairRecorded":true,
                  "design":{"kind":"local_model","modelFile":"design.gguf","usedStandardFallback":true,
                  "route":{"requestedRole":"coding","resolvedRole":"standard","runtimeBackend":"text-vulkan"}}}],
                "extractionModel":"small.gguf","synthesisModel":"draft.gguf","printableDesignRequested":true,
                "synthesisRoute":{"requestedRole":"reasoning","resolvedRole":"standard","runtimeBackend":"text-cuda"}}
            }
        """.trimIndent()
        val detail = Json.decodeFromString<MobileResearchDetailsDto>(payload)
        assertFalse(detail.overview.canChangeSchedule)
        val draft = detail.sharedDraft()!!
        assertEquals("Try a lightweight mount.", draft.ideas!!.single().idea)
        assertTrue(draft.printableDesignRequested)
        assertTrue(draft.ideas.single().printablePairRecorded)
        val design = draft.ideas.single().design!!
        assertEquals("design.gguf", design.modelFile)
        assertTrue(design.isDisplayable())
        assertFalse(design.copy(modelFile = "private/design.gguf").isDisplayable())
        assertFalse(design.copy(route = design.route?.copy(requestedRole = "standard")).isDisplayable())
        assertFalse(design.copy(kind = "reference_template").isDisplayable())
        assertEquals("draft.gguf", draft.synthesisModel)
        assertEquals("reasoning", draft.synthesisRoute?.requestedRole)
        assertEquals("standard", draft.synthesisRoute?.resolvedRole)
        assertEquals("text-cuda", draft.synthesisRoute?.runtimeBackend)
        assertEquals(null, draft.extractionRoute)
        assertEquals(null, detail.copy(overview = detail.overview.copy(canReadDraft = false)).sharedDraft())
        assertEquals(null, detail.copy(lastDraft = draft.copy(runId = "other run")).sharedDraft())
        assertEquals(null, detail.copy(lastCollection = null).sharedDraft())
        assertEquals(null, detail.copy(lastDraft = draft.copy(
            evidence = listOf(ResearchDraftQuoteDto(1, "This quote was not observed."))
        )).sharedDraft())
        assertEquals(null, detail.copy(lastDraft = draft.copy(
            ideas = listOf(ResearchDraftIdeaDto("An idea", "Unclear", listOf(2)))
        )).sharedDraft())
    }

    @Test fun writeContractCannotCarryNewQueryHostsOrCadence() {
        val encoded = Json.encodeToString(SetMobileResearchScheduleDto.serializer(), SetMobileResearchScheduleDto(enabled = true, confirmEnable = true))
        assertEquals(setOf("enabled", "confirmEnable"), Json.parseToJsonElement(encoded).jsonObject.keys)
    }
}
