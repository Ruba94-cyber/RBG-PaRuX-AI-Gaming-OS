package com.parux.android.ui.goals

import com.parux.android.R
import com.parux.android.core.network.MobileResearchDetailsDto
import com.parux.android.core.network.ResearchDraftQuoteDto
import com.parux.android.core.network.ResearchDeclaredPublicationDto
import com.parux.android.core.network.ResearchDraftIdeaDto
import com.parux.android.core.network.MobileResearchScheduleDto
import com.parux.android.core.network.ResearchScheduleOverviewDto
import com.parux.android.core.network.ResearchScopeApprovalDto
import com.parux.android.core.network.ResearchSourceScopeDto
import com.parux.android.core.network.ReviewedMobileResearchScheduleDto
import com.parux.android.core.network.ReviewedMobileResearchPolicyReceipt
import okhttp3.ResponseBody.Companion.toResponseBody
import okio.Buffer
import com.parux.android.core.network.ResearchSavedDraftDto
import com.parux.android.core.network.ResearchScheduleBatchDto
import com.parux.android.core.network.ResearchSchedulePageDto
import com.parux.android.core.network.ResearchScheduleCollectionDto
import java.time.OffsetDateTime
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ResearchSchedulePolicyTest {
    private val source = ResearchSourceScopeDto("public trends", listOf("one.example.com"), 4)
    private fun details(canChange: Boolean = true, enabled: Boolean = false) = MobileResearchDetailsDto(
        MobileResearchScheduleDto(ResearchScheduleOverviewDto(
            ResearchScopeApprovalDto("immutable-revision", source, 60), enabled, running = false
        ), canChange), reviewedPolicyVersion = 1, policyRevision = 0
    )

    @Test fun distinguishesTheExactLatestCollectionFromPreviousOrUnverifiedEvidence() {
        val latest = "d56fdfff-f037-42d3-afa7-67790333280f"
        val previous = "f269dc4a-c6bb-4224-9005-a6ddecef8fd6"
        val initial = details()
        val overview = initial.overview.copy(schedule = initial.overview.schedule.copy(lastSettledRunId = latest))
        val collection = ResearchScheduleCollectionDto(latest, "2026-12-05T13:02:00Z",
            ResearchScheduleBatchDto(emptyList(), 1, 0, 0, 0))
        val current = initial.copy(overview = overview, lastCollection = collection)

        assertNull(initial.savedCollectionOrigin())
        assertEquals(SavedCollectionOrigin.LATEST_SETTLED, current.savedCollectionOrigin())
        assertEquals(SavedCollectionOrigin.LATEST_SETTLED, current.copy(overview =
            overview.copy(schedule = overview.schedule.copy(running = true, activeRunId = previous))).savedCollectionOrigin())
        assertEquals(SavedCollectionOrigin.PREVIOUS, current.copy(lastCollection =
            collection.copy(runId = previous)).savedCollectionOrigin())
        assertEquals(SavedCollectionOrigin.UNVERIFIED, current.copy(overview =
            overview.copy(schedule = overview.schedule.copy(lastSettledRunId = null))).savedCollectionOrigin())
        assertEquals(SavedCollectionOrigin.UNVERIFIED, current.copy(lastCollection =
            collection.copy(runId = "invalid-private-text")).savedCollectionOrigin())
        assertEquals(SavedCollectionOrigin.UNVERIFIED, current.copy(lastCollection =
            collection.copy(runId = "00000000-0000-0000-0000-000000000000")).savedCollectionOrigin())
        assertEquals(OffsetDateTime.parse("2026-12-05T13:02:00Z"), collection.savedUtc.savedCollectionTime())
        assertNull("private text is not a timestamp".savedCollectionTime())
        assertNull(" ".repeat(240).savedCollectionTime())

        val old = current.copy(lastCollection = collection.copy(runId = previous),
            lastDraft = ResearchSavedDraftDto(previous, "model_unavailable"))
        assertNull(old.sharedDraft())
        val shared = old.copy(overview = old.overview.copy(canReadDraft = true,
            schedule = old.overview.schedule.copy(localDraft = true)))
        assertEquals(SavedCollectionOrigin.PREVIOUS, shared.savedCollectionOrigin())
        assertEquals(previous, shared.sharedDraft()?.runId)
        assertNull(shared.copy(lastDraft = ResearchSavedDraftDto(latest, "model_unavailable")).sharedDraft())
    }

    @Test fun runningAndParkedClaimsKeepAProvenOlderCollectionDistinctFromTheActiveRun() {
        val retainedRun = "d56fdfff-f037-42d3-afa7-67790333280f"
        val activeRun = "f269dc4a-c6bb-4224-9005-a6ddecef8fd6"
        val initial = details()
        val running = initial.overview.schedule.copy(running = true, activeRunId = activeRun)
        val saved = ResearchScheduleCollectionDto(retainedRun, "2026-12-05T13:02:00Z",
            ResearchScheduleBatchDto(emptyList(), 1, 0, 0, 1))
        fun review(schedule: ResearchScheduleOverviewDto) = initial.copy(
            overview = initial.overview.copy(schedule = schedule), lastCollection = saved)
        for (observation in listOf(running, running.copy(waitingToResume = true, enabled = false))) {
            val current = review(observation)
            assertEquals(SavedCollectionOrigin.PREVIOUS, current.savedCollectionOrigin())
            assertEquals(SavedCollectionCoverage(0, 1, 0, 1, 0), current.savedCollectionCoverage(saved))
        }
        for (observation in listOf(running.copy(activeRunId = retainedRun), running.copy(activeRunId = null),
                running.copy(activeRunId = "UNKNOWN"), running.copy(running = false),
                running.copy(lastSettledRunId = ""), running.copy(lastOutcome = "draft_ready"))) {
            assertEquals(SavedCollectionOrigin.UNVERIFIED, review(observation).savedCollectionOrigin())
            assertNull(review(observation).savedCollectionCoverage(saved))
        }
    }

    @Test fun savedCoverageDescribesOnlyTheExactDisplayedLatestOrRetainedCollection() {
        val latest = "d56fdfff-f037-42d3-afa7-67790333280f"
        val previous = "f269dc4a-c6bb-4224-9005-a6ddecef8fd6"
        val initial = details(canChange = false)
        val overview = initial.overview.copy(schedule = initial.overview.schedule.copy(lastSettledRunId = latest))
        val one = ResearchSchedulePageDto(
            "https://one.example.com/article", "Article", "Excerpt", false, "2026-12-05T13:02:00Z")
        val saved = ResearchScheduleCollectionDto(latest, "2026-12-05T13:02:00Z",
            ResearchScheduleBatchDto(listOf(one), 4, 1, 1, 2))
        val current = initial.copy(overview = overview, lastCollection = saved)

        assertEquals(SavedCollectionCoverage(1, 4, 1, 2, 1), current.savedCollectionCoverage(saved))
        assertNull(current.savedCollectionCoverage(saved.copy()))
        val retained = saved.copy(runId = previous)
        assertEquals(SavedCollectionCoverage(1, 4, 1, 2, 1),
            current.copy(lastCollection = retained).savedCollectionCoverage(retained))
        assertNull(current.copy(overview = overview.copy(schedule =
            overview.schedule.copy(running = true, activeRunId = latest))).savedCollectionCoverage(saved))
        assertNull(initial.copy(lastCollection = saved).savedCollectionCoverage(saved))
        val malformed = saved.copy(runId = "unknown")
        assertNull(current.copy(lastCollection = malformed).savedCollectionCoverage(malformed))
    }

    @Test fun savedCoverageNeverTreatsContradictoryOrUnboundedCountsAsAnObservation() {
        val id = "d56fdfff-f037-42d3-afa7-67790333280f"
        val initial = details()
        val overview = initial.overview.copy(schedule = initial.overview.schedule.copy(lastSettledRunId = id))
        val zero = ResearchScheduleBatchDto(emptyList(), 0, 0, 1, 0)
        fun coverage(batch: ResearchScheduleBatchDto): SavedCollectionCoverage? {
            val saved = ResearchScheduleCollectionDto(id, "2026-12-05T13:02:00Z", batch)
            return initial.copy(overview = overview, lastCollection = saved).savedCollectionCoverage(saved)
        }

        assertEquals(SavedCollectionCoverage(0, 0, 0, 0, 1), coverage(zero))
        assertNull(coverage(zero.copy(attemptedPages = -1)))
        assertNull(coverage(zero.copy(attemptedPages = 5, duplicateExcerpts = 5)))
        assertNull(coverage(zero.copy(attemptedPages = 4, duplicateExcerpts = 2, unreadablePages = 1)))
        assertNull(coverage(zero.copy(attemptedPages = 4, duplicateExcerpts = 2, unreadablePages = 3)))
        assertNull(coverage(zero.copy(duplicateExcerpts = -1)))
        assertNull(coverage(zero.copy(unreadablePages = Int.MAX_VALUE)))
        assertNull(coverage(zero.copy(unavailableHosts = 2)))
    }

    @Test fun manualDetailsRefreshIsReadOnlyAndNeedsExactIdleSelection() {
        val pc = listOf("same-address")
        val lease = ResearchScheduleSession(pc)
        val viewer = details(canChange = false)
        val active = viewer.copy(overview = viewer.overview.copy(schedule =
            viewer.overview.schedule.copy(running = true, activeRunId = "active")))
        assertTrue(lease.canRefreshDetails(pc, viewer, viewer))
        assertFalse(lease.canRefreshDetails(listOf("same-address"), viewer, viewer))
        assertFalse(lease.canRefreshDetails(pc, viewer, viewer.copy()))
        assertFalse(lease.canRefreshDetails(pc, active, active))
        assertFalse(viewer.overview.schedule.copy(stopRequested = true).canRefreshDetails())
        assertFalse(viewer.overview.schedule.copy(waitingToResume = true).canRefreshDetails())
        assertFalse(viewer.overview.schedule.copy(activeRunId = "active").canRefreshDetails())
    }

    @Test fun manualRunCheckNeedsTheExactCurrentReviewAndAnObservedActiveClaim() {
        val pc = listOf("same-address")
        val lease = ResearchScheduleSession(pc)
        val viewer = details(canChange = false)
        val active = viewer.copy(overview = viewer.overview.copy(schedule =
            viewer.overview.schedule.copy(running = true, activeRunId = "active")))
        assertTrue(lease.canCheckRun(pc, active, active))
        val stopPending = active.copy(overview = active.overview.copy(schedule =
            active.overview.schedule.copy(stopRequested = true)))
        assertTrue(lease.canCheckRun(pc, stopPending, stopPending))
        assertFalse(lease.canCheckRun(listOf("same-address"), active, active))
        assertFalse(lease.canCheckRun(pc, active, active.copy()))
        assertFalse(lease.canCheckRun(pc, viewer, viewer))
        assertFalse(active.overview.schedule.copy(activeRunId = null).canCheckRun())
        assertFalse(active.overview.schedule.copy(activeRunId = " ").canCheckRun())
    }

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

    private fun sharedDetailsFixture(): MobileResearchDetailsDto {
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
        return Json.decodeFromString<MobileResearchDetailsDto>(payload)
    }

    @Test fun sharedDraftRequiresPermissionAndExactSavedSourceReceipt() {
        val detail = sharedDetailsFixture()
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

    private fun canonicalCitationFixture(): MobileResearchDetailsDto {
        val existing = sharedDetailsFixture()
        val latest = "d56fdfff-f037-42d3-afa7-67790333280f"
        val collection = existing.lastCollection!!
        val original = collection.result.pages.single()
        val source = original.copy(url = "https://one.example.com/second",
            excerpt = "A differently spelled and explicitly approved observation.",
            declaredPublication = ResearchDeclaredPublicationDto("2026-12-01", "date"))
        val draft = existing.lastDraft!!
        return existing.copy(lastCollection = collection.copy(runId = latest,
            result = collection.result.copy(pages = listOf(original, source))), lastDraft = draft.copy(runId = latest,
            evidence = listOf(ResearchDraftQuoteDto(2, source.excerpt), draft.evidence!!.single())))
    }

    @Test fun draftCitationShowsLiteralEvidenceAndExactSameRunSourceDateAndRetrieval() {
        val detail = canonicalCitationFixture()
        val draft = detail.sharedDraft()!!
        val idea = draft.ideas!!.single()
        val cited = detail.citationProvenance(draft, idea)!!.single()
        assertEquals(1, cited.evidenceNumber)
        assertEquals(2, cited.sourceNumber)
        assertEquals("A differently spelled and explicitly approved observation.", cited.literalQuote)
        assertEquals("https://one.example.com/second", cited.source.url)
        assertEquals("2026-12-01", cited.source.declaredDay.toString())
        assertNull(cited.source.declaredInstant)
        assertEquals(OffsetDateTime.parse("2026-12-05T13:01:00Z"), cited.source.retrieved)
    }

    @Test fun replacedDraftWrongRunOrRevokedSharingCannotSupplyInlineCitationProvenance() {
        val detail = canonicalCitationFixture()
        val draft = detail.sharedDraft()!!
        val idea = draft.ideas!!.single()
        assertNull(detail.citationProvenance(draft.copy(), idea))
        assertNull(detail.citationProvenance(draft, idea.copy()))
        val otherRun = detail.copy(lastCollection = detail.lastCollection!!.copy(
            runId = "f269dc4a-c6bb-4224-9005-a6ddecef8fd6"))
        assertNull(otherRun.citationProvenance(draft, idea))
        val disabled = detail.copy(overview = detail.overview.copy(canReadDraft = false))
        assertNull(disabled.citationProvenance(draft, idea))
    }

    @Test fun malformedForeignUrlsAndImpossibleDatesStayUnknownInsteadOfLookingVerified() {
        val detail = canonicalCitationFixture()
        val original = detail.lastCollection!!.result.pages[1]
        val hosts = detail.overview.schedule.approval.scope.approvedHosts
        for (invalid in listOf("https://one.example.com:8443/path", "http://one.example.com/path",
            "https://owner@one.example.com/path", "https://other.example.com/path", "https://one.example.com/path#fragment",
            "https://one.example.com/private text")) {
            assertNull(original.copy(url = invalid).reviewProvenance(hosts).url)
        }
        for (invalid in listOf("2026-12-06", "2026-12-32", "raw private date")) {
            assertNull(original.copy(declaredPublication = ResearchDeclaredPublicationDto(invalid, "date"))
                .reviewProvenance(hosts).declaredDay)
        }
        val invalid = original.copy(retrievedUtc = "2026-12-05T13:01:00-00:00").reviewProvenance(hosts)
        assertNull(invalid.retrieved)
        assertNull(invalid.declaredDay)
        val later = original.copy(declaredPublication = ResearchDeclaredPublicationDto("2026-12-05T13:02:00Z", "instant"))
        assertNull(later.reviewProvenance(hosts).declaredInstant)
        val supported = original.copy(declaredPublication = ResearchDeclaredPublicationDto("2026-12-05T09:00:00-03:00", "instant"))
        assertEquals(OffsetDateTime.parse("2026-12-05T09:00:00-03:00"), supported.reviewProvenance(hosts).declaredInstant)
    }

    @Test fun lastRunDoesNotClaimDraftReadyWithoutExactLatestSharedReadyReceipt() {
        val existing = sharedDetailsFixture()
        val latest = "d56fdfff-f037-42d3-afa7-67790333280f"
        val current = existing.copy(
            overview = existing.overview.copy(schedule = existing.overview.schedule.copy(
                lastOutcome = "draft_ready", lastSettledRunId = latest)),
            lastCollection = existing.lastCollection!!.copy(runId = latest),
            lastDraft = existing.lastDraft!!.copy(runId = latest)
        )
        assertEquals(R.string.research_schedule_result_draft, current.latestRunOutcomeLabel())
        val neutral = R.string.research_schedule_result_draft_unconfirmed
        assertEquals(neutral, current.copy(overview = current.overview.copy(schedule =
            current.overview.schedule.copy(lastOutcome = "draft_finished"))).latestRunOutcomeLabel())
        assertEquals(neutral, current.copy(lastDraft = null).latestRunOutcomeLabel())
        assertEquals(neutral, current.copy(overview = current.overview.copy(canReadDraft = false)).latestRunOutcomeLabel())
        assertEquals(neutral, current.copy(overview = current.overview.copy(schedule =
            current.overview.schedule.copy(lastSettledRunId = null))).latestRunOutcomeLabel())
        assertEquals(neutral, current.copy(overview = current.overview.copy(schedule =
            current.overview.schedule.copy(lastSettledRunId = "f269dc4a-c6bb-4224-9005-a6ddecef8fd6"))).latestRunOutcomeLabel())
        for (outcome in listOf("no_evidence", "model_unavailable", "rejected")) {
            assertEquals(neutral, current.copy(lastDraft = ResearchSavedDraftDto(latest, outcome)).latestRunOutcomeLabel())
        }
        assertEquals(neutral, current.copy(lastDraft = current.lastDraft!!.copy(evidence = emptyList())).latestRunOutcomeLabel())
        assertEquals(R.string.research_schedule_result_failed, current.copy(overview = current.overview.copy(schedule =
            current.overview.schedule.copy(lastOutcome = "failed"))).latestRunOutcomeLabel())
    }

    @Test fun socialFieldsKeepTheExactSharedTextAndRespectTheOriginalReadGate() {
        val hook = " A useful idea  "
        val body = "Test it on a spare part. 🚀"
        val cta = "Save it for later."
        val idea = "$hook\n$body\n$cta"
        val fixture = sharedDetailsFixture()
        val draft = fixture.lastDraft!!.let { original ->
            original.copy(socialDraftOnly = true, ideas = original.ideas!!.map { it.copy(idea = idea) })
        }
        val shared = fixture.copy(lastDraft = draft)
        assertEquals(listOf(SharedSocialFields(hook, body, cta)), shared.sharedSocialFields())
        assertEquals(idea, shared.sharedDraft()!!.ideas!!.single().idea)
        assertEquals(null, shared.copy(lastCollection = null).sharedSocialFields())
        assertEquals(null, shared.copy(overview = shared.overview.copy(canReadDraft = false)).sharedSocialFields())
        assertEquals(null, shared.copy(lastDraft = draft.copy(runId = "other run")).sharedSocialFields())
        assertEquals(null, shared.copy(lastDraft = draft.copy(socialDraftOnly = false)).sharedSocialFields())
    }

    @Test fun malformedOrMixedSocialRowsKeepTheUnchangedPlainDraft() {
        val fixture = sharedDetailsFixture()
        val row = fixture.lastDraft!!.ideas!!.single()
        val valid = row.copy(idea = "${"h".repeat(65)}\n${"b".repeat(230)}\n${"c".repeat(60)}")
        val draft = fixture.lastDraft.copy(socialDraftOnly = true, ideas = listOf(valid))
        assertEquals(1, fixture.copy(lastDraft = draft).sharedSocialFields()!!.size)

        for (invalid in listOf(
            "legacy plain text", "one\ntwo", "one\ntwo\nthree\n", "one\r\ntwo\nthree",
            "one\n \nthree", "one\ntw\to\nthree", "one\ntw\u200Do\nthree",
            "one\ntw\u2028o\nthree", "one\ntw\uD800o\nthree",
            "one\nhttps://example.test\nthree", "one\nWWW.example.test\nthree",
            "one\ntwo\n@three", "${"h".repeat(66)}\nbody\ncta",
            "hook\n${"b".repeat(231)}\ncta", "hook\nbody\n${"c".repeat(61)}"
        )) {
            val mixed = fixture.copy(lastDraft = draft.copy(ideas = listOf(valid, row.copy(idea = invalid))))
            assertEquals(null, mixed.sharedSocialFields())
            assertEquals(invalid, mixed.sharedDraft()!!.ideas!!.last().idea)
        }
    }

    @Test fun writeContractCannotCarryNewQueryHostsOrCadence() {
        val request = ReviewedMobileResearchScheduleDto(requireNotNull(details().reviewedPolicyChange(true)))
        val body = request.oneShotBody()
        assertTrue(body.isOneShot())
        val buffer = Buffer()
        body.writeTo(buffer)
        val root = Json.parseToJsonElement(buffer.readUtf8()).jsonObject
        assertEquals(setOf("reviewedPolicy"), root.keys)
        val reviewed = root.getValue("reviewedPolicy").jsonObject
        assertEquals(setOf("observedPolicyRevision", "observedEnabled", "activeRunId", "lastSettledRunId",
            "waitingToResume", "stopRequested", "enabled", "confirmEnable"), reviewed.keys)
        assertEquals("null", reviewed.getValue("activeRunId").toString())
        assertEquals("false", reviewed.getValue("observedEnabled").toString())
    }

    @Test fun unsupportedOrIncoherentPolicyNeverAuthorizesAnAction() {
        val valid = details(enabled = true)
        val active = valid.copy(overview = valid.overview.copy(schedule = valid.overview.schedule.copy(
            running = true, activeRunId = "00000000-0000-0000-0000-000000000001"
        )))
        assertTrue(active.reviewedPolicyChange(false) != null)
        assertTrue(ResearchScheduleSession(this).canStop(this, active, active))
        for (detail in listOf(active.copy(reviewedPolicyVersion = null), active.copy(reviewedPolicyVersion = 2),
            active.copy(policyRevision = null), active.copy(policyRevision = -1), active.copy(policyRevision = Long.MAX_VALUE),
            valid.copy(overview = valid.overview.copy(schedule = valid.overview.schedule.copy(waitingToResume = true))))) {
            assertNull(detail.reviewedPolicyChange(false))
        }
        val legacy = active.copy(reviewedPolicyVersion = null, policyRevision = null)
        assertTrue(ResearchScheduleSession(this).canStop(this, legacy, legacy))
    }

    @Test fun onlyExactBoundedReceiptsCanConfirmTheReviewedChange() {
        val pending = requireNotNull(details().reviewedPolicyChange(true))
        val exact = """{"revision":"immutable-revision","outcome":"applied","enabled":true,"policyRevision":1}"""
        fun decode(json: String) = ReviewedMobileResearchPolicyReceipt.read(json.toResponseBody())
        assertTrue(decode(exact).matches("immutable-revision", pending))
        assertFalse(decode(exact).matches("different-revision", pending))
        assertFalse(decode(exact.replace(":1}", ":2}")).matches("immutable-revision", pending))
        assertTrue(decode("""{"revision":"immutable-revision","outcome":"review-changed"}""")
            .matches("immutable-revision", pending))
        assertFalse(decode(exact.replace("applied", "review-changed")).matches("immutable-revision", pending))
        assertTrue(runCatching { decode(exact + " ".repeat(384)) }.isFailure)
    }
}
