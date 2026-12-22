package com.parux.android.ui.goals

import com.parux.android.R
import com.parux.android.core.network.MobileEndpointBoundary
import com.parux.android.core.network.ResearchProposalRequiresLan
import com.parux.android.core.network.MobileResearchDetailsDto
import com.parux.android.core.network.MobileResearchScheduleDto
import com.parux.android.core.network.PaRuXApi
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.ResearchProposalReceiptDto
import com.parux.android.core.network.SubmitResearchProposalDto
import com.parux.android.core.network.ResearchScheduleOverviewDto
import com.parux.android.core.network.ResearchScopeApprovalDto
import com.parux.android.core.network.ResearchSourceScopeDto
import com.parux.android.core.network.ReviewedMobileResearchScheduleDto
import kotlinx.serialization.json.Json
import okhttp3.RequestBody
import okhttp3.ResponseBody
import okhttp3.ResponseBody.Companion.toResponseBody
import okio.Buffer
import com.parux.android.core.network.StopMobileResearchRunDto
import com.parux.android.core.network.StopMobileResearchRunReceiptDto
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.yield
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.OkHttpClient
import okhttp3.ResponseBody.Companion.toResponseBody
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import retrofit2.HttpException
import retrofit2.Response
import java.io.IOException
import java.lang.reflect.Proxy
import java.util.UUID
import kotlin.coroutines.Continuation
import kotlin.coroutines.intrinsics.COROUTINE_SUSPENDED
import kotlin.coroutines.resume

class ResearchScheduleControllerTest {
    @Test fun resultFromAnOldPcCannotChangeTheNewPcAndLateReviewsDoNotMutate() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val a = details("revision-a")
            val b = details("revision-b")
            var pending: Continuation<Response<ResponseBody>>? = null
            var changesA = 0
            var changesB = 0
            val pcA = client("pc-a", a) { args ->
                val request = wire(args)
                assertTrue(request.enabled)
                assertTrue(request.confirmEnable)
                assertEquals(0L, request.observedPolicyRevision)
                changesA++
                @Suppress("UNCHECKED_CAST")
                pending = args.last() as Continuation<Response<ResponseBody>>
                COROUTINE_SUSPENDED
            }
            val pcB = client("pc-b", b) { changesB++; details("revision-b", true) }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pcA)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details != null }
            state.setEnabled(a, state.state.value.reviewNonce, true)
            await { pending != null }
            state.setEnabled(a, state.state.value.reviewNonce, true)
            assertEquals(1, changesA)

            clients.value = pcB
            await { state.state.value.entries.singleOrNull()?.schedule?.approval?.revision == "revision-b" }
            state.openFixture("revision-b")
            await { state.state.value.details === b }
            pending!!.resume(policyReceipt("revision-a", true))
            yield()
            assertEquals(b, state.state.value.details)
            state.setEnabled(a, state.state.value.reviewNonce, true)
            yield()
            assertEquals(0, changesB)
            assertFalse(state.state.value.busy)
        } finally { scope.cancel() }
    }

    @Test fun exactStopRetiresAStatusReadEvenIfItIgnoresCancellation() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        val runId = "00000000-0000-0000-0000-000000000001"
        val ordinary = details("revision-a", true)
        val active = ordinary.copy(overview = ordinary.overview.copy(schedule =
            ordinary.overview.schedule.copy(running = true, activeRunId = runId)))
        var oldRead: Continuation<MobileResearchDetailsDto>? = null
        var pendingStop: Continuation<Response<StopMobileResearchRunReceiptDto>>? = null
        try {
            var gets = 0
            var stops = 0
            var updates = 0
            val pc = client("pc-a", active, read = { args ->
                assertEquals("revision-a", args.first())
                if (++gets == 1) active else {
                    @Suppress("UNCHECKED_CAST")
                    oldRead = args.last() as Continuation<MobileResearchDetailsDto>
                    COROUTINE_SUSPENDED
                }
            }, stop = { args ->
                assertEquals("revision-a", args.first())
                assertEquals(StopMobileResearchRunDto(runId), args[1])
                stops++
                @Suppress("UNCHECKED_CAST")
                pendingStop = args.last() as Continuation<Response<StopMobileResearchRunReceiptDto>>
                COROUTINE_SUSPENDED
            }) { updates++; error("Do not unlock a schedule mutation") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            val nonce = state.state.value.reviewNonce
            state.checkRun(active, nonce)
            await { oldRead != null }
            state.stopActiveRun(active.copy(), nonce)
            state.stopActiveRun(active, Any())
            state.setEnabled(active, nonce, false)
            yield()
            assertEquals(0, stops)
            assertEquals(0, updates)

            state.stopActiveRun(active, nonce)
            state.stopActiveRun(active, nonce)
            yield()
            assertEquals(1, stops)
            assertTrue(state.state.value.busy)
            oldRead!!.resume(ordinary) // Cancellation-ignoring dispatcher delivers stale ended status.
            oldRead = null
            yield()
            assertTrue(state.state.value.busy)
            assertTrue(state.state.value.details === active)
            assertTrue(state.state.value.reviewNonce === nonce)

            pendingStop!!.resume(Response.success(202, StopMobileResearchRunReceiptDto(runId, "requested")))
            pendingStop = null
            await { state.state.value.details?.overview?.schedule?.stopRequested == true && !state.state.value.busy }
            val pending = state.state.value.details!!
            state.checkRun(pending, state.state.value.reviewNonce)
            await { oldRead != null }
            state.stopActiveRun(pending, state.state.value.reviewNonce)
            assertEquals(1, stops)
            assertEquals(0, updates)
            oldRead!!.resume(pending)
            oldRead = null
            await { !state.state.value.busy }
        } finally {
            oldRead?.resume(ordinary)
            pendingStop?.resume(Response.success(202, StopMobileResearchRunReceiptDto(runId, "requested")))
            scope.cancel()
        }
    }

    @Test fun retiringThePairWithAnInFlightCheckStillRefusesStop() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        val runId = "00000000-0000-0000-0000-000000000002"
        val ordinary = details("revision-a", true)
        val active = ordinary.copy(overview = ordinary.overview.copy(schedule =
            ordinary.overview.schedule.copy(running = true, activeRunId = runId)))
        var oldRead: Continuation<MobileResearchDetailsDto>? = null
        try {
            var gets = 0
            var stops = 0
            val pc = client("same-address", active, read = { args ->
                if (++gets == 1) active else {
                    @Suppress("UNCHECKED_CAST")
                    oldRead = args.last() as Continuation<MobileResearchDetailsDto>
                    COROUTINE_SUSPENDED
                }
            }, stop = { stops++; StopMobileResearchRunReceiptDto(runId, "requested") }) { error("Unexpected update") }
            val replacement = client("same-address", details("revision-b")) { error("Unexpected update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            var persisted: PaRuXHttpClient.AuthenticatedClient? = pc
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { it === persisted }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            val nonce = state.state.value.reviewNonce
            state.checkRun(active, nonce)
            await { oldRead != null }
            persisted = replacement
            state.stopActiveRun(active, nonce)
            yield()
            assertEquals(0, stops)
            assertNull(state.state.value.details)
            clients.value = replacement
            await { state.state.value.entries.singleOrNull()?.schedule?.approval?.revision == "revision-b" }
            oldRead!!.resume(active)
            oldRead = null
            yield()
            assertNull(state.state.value.details)
            assertEquals(0, stops)
        } finally {
            oldRead?.resume(ordinary)
            scope.cancel()
        }
    }

    @Test fun persistedPairingChangeBeforeFlowPublicationPreventsExactStop() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val ordinary = details("revision-a", true)
            val entry = ordinary.copy(overview = ordinary.overview.copy(schedule =
                ordinary.overview.schedule.copy(running = true, activeRunId = "active-claim")))
            var stops = 0
            val pc = client("same-address", entry, stop = {
                stops++
                StopMobileResearchRunReceiptDto("active-claim", "requested")
            }) { error("Unexpected schedule change") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            var persisted: PaRuXHttpClient.AuthenticatedClient? = pc
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) {
                it === persisted
            }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === entry }

            persisted = null // Forget persisted; the old client is still in the flow.
            state.stopActiveRun(entry, state.state.value.reviewNonce)
            yield()
            assertEquals(0, stops)
            assertNull(state.state.value.details)
            assertTrue(state.state.value.entries.isEmpty())
            assertFalse(state.state.value.paired)
        } finally { scope.cancel() }
    }

    @Test fun receiptFromRevokedCredentialClearsOldResultsBeforeTheClientFlowChanges() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val entry = details("revision-a", true)
            var pending: Continuation<Response<ResponseBody>>? = null
            val pc = client("same-address", entry) { args ->
                val request = wire(args)
                assertFalse(request.enabled)
                assertFalse(request.confirmEnable)
                @Suppress("UNCHECKED_CAST")
                pending = args.last() as Continuation<Response<ResponseBody>>
                COROUTINE_SUSPENDED
            }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            var persisted: PaRuXHttpClient.AuthenticatedClient? = pc
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) {
                it === persisted
            }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === entry }
            state.setEnabled(entry, state.state.value.reviewNonce, false)
            await { pending != null }

            val replacement = client("same-address", details("revision-b")) { error("Unexpected schedule change") }
            persisted = replacement
            pending!!.resume(policyReceipt("revision-a", false))
            await { !state.state.value.busy }
            assertNull(state.state.value.details)
            assertNull(state.state.value.message)
            assertTrue(state.state.value.entries.isEmpty())

            clients.value = replacement
            await { state.state.value.entries.singleOrNull()?.schedule?.approval?.revision == "revision-b" }
            assertTrue(state.state.value.paired)
            assertNull(state.state.value.details)
        } finally { scope.cancel() }
    }

    @Test fun aFailedPutIsNotRetriedAndRequiresFreshStatus() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            var attempts = 0
            val entry = details("revision-a")
            val pc = client("pc-a", entry) { attempts++; throw IllegalStateException("before reply") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === entry }
            state.setEnabled(entry, state.state.value.reviewNonce, true)
            await { state.state.value.message != null }
            assertNull(state.state.value.details)
            assertFalse(state.state.value.loaded)
            state.setEnabled(entry, state.state.value.reviewNonce, true)
            state.refresh()
            await { state.state.value.loaded }
            assertEquals(1, attempts)
            assertTrue(state.state.value.entries.isNotEmpty())
        } finally { scope.cancel() }
    }

    @Test fun exactStopReceiptMarksPendingWithoutClaimingTheRunEndedOrPausingTheSchedule() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val ordinary = details("revision-a", true)
            val active = ordinary.copy(overview = ordinary.overview.copy(schedule =
                ordinary.overview.schedule.copy(running = true, activeRunId = "run-one")))
            var stops = 0
            val pc = client("pc-a", active, stop = { args ->
                assertEquals("revision-a", args[0])
                assertEquals(StopMobileResearchRunDto("run-one"), args[1])
                stops++
                StopMobileResearchRunReceiptDto("run-one", "requested")
            }) { error("Stop must not alter scheduling") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active, state.state.value.reviewNonce)
            await { state.state.value.details?.overview?.schedule?.stopRequested == true }
            val pending = state.state.value.details!!
            assertNull(pending.policyRevision)
            assertTrue(pending.overview.schedule.running)
            assertTrue(pending.overview.schedule.enabled)
            assertEquals("run-one", pending.overview.schedule.activeRunId)
            state.stopActiveRun(active, state.state.value.reviewNonce)
            state.stopActiveRun(pending, state.state.value.reviewNonce)
            yield()
            assertEquals(1, stops)
        } finally { scope.cancel() }
    }

    @Test fun exactStopUsesOnlyReadChecksAndAcceptsOnlyTheExactTerminalReceipt() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val active = running()
            val terminal = active.copy(overview = active.overview.copy(schedule = active.overview.schedule.copy(
                running = false, activeRunId = null, stopRequested = false, lastSettledRunId = "run-one", lastOutcome = "interrupted"
            )))
            var reads = 0
            var stops = 0
            val pc = client("pc-a", active, stop = {
                stops++
                StopMobileResearchRunReceiptDto("run-one", "requested")
            }, read = { args ->
                assertEquals("revision-a", args[0])
                if (++reads == 3) terminal else active
            }) { error("Stop must not alter scheduling") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active, state.state.value.reviewNonce)
            await { state.state.value.details?.overview?.schedule?.stopRequested == true }
            assertFalse(state.state.value.busy)
            await { state.state.value.details === terminal }
            assertEquals(terminal.overview, state.state.value.entries.single())
            assertEquals(R.string.research_schedule_stop_confirmed.toString(), state.state.value.message)
            assertEquals(1, stops)
            assertEquals(3, reads)
        } finally { scope.cancel() }
    }

    @Test fun exactLooking200And206AndForeign202CannotAdmitStop() = runBlocking {
        for ((code, runId) in listOf(200 to "run-one", 206 to "run-one", 202 to "different-run")) {
            val scope = SupervisorJob(coroutineContext[Job])
            try {
                val active = running()
                var stops = 0
                var reads = 0
                val pc = client("pc-a", active, stop = {
                    stops++
                    Response.success(code, StopMobileResearchRunReceiptDto(runId, "requested"))
                }, read = { reads++; active }) { error("Stop must not alter scheduling") }
                val state = ResearchScheduleController(MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc),
                    { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
                await { state.state.value.loaded }
                state.openFixture("revision-a")
                await { state.state.value.details === active }
                state.stopActiveRun(active, state.state.value.reviewNonce)
                await { !state.state.value.busy }
                assertEquals(R.string.research_schedule_change_unknown.toString(), state.state.value.message)
                assertNull(state.state.value.details)
                assertEquals(1, stops)
                assertEquals(1, reads)
            } finally { scope.cancel() }
        }
    }

    @Test fun manualStopReadRetainsExactAcknowledgementThroughUnavailableCoreAndTransport() = runBlocking {
        exerciseManualStopReadFailures(listOf(503, null))
    }

    @Test fun manualStopReadRevokesTheReviewOnAuthenticatedAccessFailure() = runBlocking {
        for (access in listOf(401, 403, 404)) exerciseManualStopReadFailures(listOf(access), revoked = true)
    }

    private suspend fun exerciseManualStopReadFailures(failures: List<Int?>, revoked: Boolean = false) {
        val ctx = kotlin.coroutines.coroutineContext
        val scope = SupervisorJob(ctx[Job])
        try {
            val runId = "461ca52d-4516-4dc5-8cea-4a838ee1f209"
            val original = running()
            val active = original.copy(overview = original.overview.copy(schedule =
                original.overview.schedule.copy(activeRunId = runId)))
            val settled = active.copy(overview = active.overview.copy(schedule = active.overview.schedule.copy(
                running = false, activeRunId = null, stopRequested = false,
                lastSettledRunId = runId, lastOutcome = "interrupted"
            )))
            var reads = 0
            var stops = 0
            val pc = client("pc-a", active, stop = {
                stops++
                StopMobileResearchRunReceiptDto(runId, "requested")
            }, read = { args ->
                val n = reads++
                if (n == 0) active
                else if (n <= failures.size) {
                    val status = failures[n - 1]
                    if (status != null)
                        throw HttpException(Response.error<MobileResearchDetailsDto>(status, "".toResponseBody()))
                    // Match Retrofit's suspend contract, not Java Proxy's checked-exception wrapper.
                    @Suppress("UNCHECKED_CAST")
                    val continuation = args.last() as Continuation<MobileResearchDetailsDto>
                    continuation.resumeWith(Result.failure(IOException("Synthetic link unavailable")))
                    COROUTINE_SUSPENDED
                } else settled
            }) { error("Stop readback must not change scheduling") }
            val state = ResearchScheduleController(MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc),
                { it.toString() }, CoroutineScope(ctx + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active, state.state.value.reviewNonce)
            await { state.state.value.details?.overview?.schedule?.stopRequested == true && !state.state.value.busy }
            val pending = state.state.value.details!!
            val nonce = state.state.value.reviewNonce
            for (ignored in failures) {
                val beforeRead = reads
                state.checkRun(pending, nonce)
                await { reads == beforeRead + 1 && !state.state.value.busy }
                if (revoked) {
                    assertNull(state.state.value.details)
                    assertTrue(state.state.value.entries.isEmpty())
                    assertEquals(R.string.research_schedule_access.toString(), state.state.value.message)
                } else {
                    assertTrue(state.state.value.details === pending)
                    assertTrue(state.state.value.reviewNonce === nonce)
                    assertTrue(state.state.value.entries.single().schedule.stopRequested)
                    assertEquals(R.string.research_schedule_stop_unconfirmed.toString(), state.state.value.message)
                }
                state.stopActiveRun(pending, nonce)
                assertEquals(1, stops)
            }
            if (!revoked) {
                state.checkRun(pending, nonce)
                await { state.state.value.details === settled }
                assertEquals(R.string.research_schedule_stop_confirmed.toString(), state.state.value.message)
            }
            assertEquals(1, stops)
            assertEquals(1 + failures.size + if (revoked) 0 else 1, reads)
        } finally { scope.cancel() }
    }

    @Test fun contradictoryExactTerminalCannotConfirmStopAndManualReadNeverResendsIt() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val active = running()
            val contradictory = active.copy(overview = active.overview.copy(schedule = active.overview.schedule.copy(
                running = false, activeRunId = null, stopRequested = true, lastOutcome = "interrupted",
                lastSettledRunId = "run-one"
            )))
            val otherOutcome = contradictory.copy(overview = contradictory.overview.copy(
                schedule = contradictory.overview.schedule.copy(stopRequested = false, lastOutcome = "collected")))
            val settled = contradictory.copy(overview = contradictory.overview.copy(
                schedule = contradictory.overview.schedule.copy(stopRequested = false)))
            var reads = 0
            var stops = 0
            val pc = client("pc-a", active, stop = {
                stops++
                StopMobileResearchRunReceiptDto("run-one", "requested")
            }, read = {
                when (++reads) {
                    1 -> active
                    2 -> contradictory
                    3 -> otherOutcome
                    else -> settled
                }
            }) { error("Stop must not alter scheduling") }
            val state = ResearchScheduleController(MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc),
                { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active, state.state.value.reviewNonce)
            await { reads == 2 }
            await { state.state.value.message != R.string.research_schedule_stop_requested.toString() }
            val pending = state.state.value.details!!
            assertTrue(pending.overview.schedule.running)
            assertTrue(pending.overview.schedule.stopRequested)
            assertEquals(R.string.research_schedule_stop_unconfirmed.toString(), state.state.value.message)
            state.checkRun(pending, state.state.value.reviewNonce)
            await { !state.state.value.busy }
            assertTrue(state.state.value.details === pending)
            assertEquals(R.string.research_schedule_stop_unconfirmed.toString(), state.state.value.message)
            state.checkRun(pending, state.state.value.reviewNonce)
            await { state.state.value.details === settled }
            assertEquals(R.string.research_schedule_stop_confirmed.toString(), state.state.value.message)
            assertEquals(1, stops)
            assertEquals(4, reads)
        } finally { scope.cancel() }
    }

    @Test fun unrelatedTerminalDoesNotReplaceThePendingReviewOrReplayStop() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val active = running()
            val other = active.copy(overview = active.overview.copy(schedule = active.overview.schedule.copy(
                running = false, activeRunId = null, lastSettledRunId = "unrelated-run"
            )))
            var reads = 0
            var stops = 0
            val pc = client("pc-a", active, stop = {
                stops++
                StopMobileResearchRunReceiptDto("run-one", "requested")
            }, read = { if (++reads == 1) active else other }) { error("Must not change schedule") }
            val state = ResearchScheduleController(MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc), { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active, state.state.value.reviewNonce)
            await { reads == 2 }
            delay(850)
            assertEquals("run-one", state.state.value.details?.overview?.schedule?.activeRunId)
            assertTrue(state.state.value.details!!.overview.schedule.stopRequested)
            assertEquals(2, reads)
            assertEquals(1, stops)
        } finally { scope.cancel() }
    }

    @Test fun closingTheReviewCancelsFollowUpReadWithoutReplayingStop() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val active = running()
            var reads = 0
            var stops = 0
            val pc = client("pc-a", active, stop = {
                stops++
                StopMobileResearchRunReceiptDto("run-one", "requested")
            }, read = { reads++; active }) { error("Must not change schedule") }
            val state = ResearchScheduleController(MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc), { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active, state.state.value.reviewNonce)
            await { state.state.value.details?.overview?.schedule?.stopRequested == true }
            state.closeDetails()
            delay(850)
            assertNull(state.state.value.details)
            assertEquals(1, reads)
            assertEquals(1, stops)
        } finally { scope.cancel() }
    }

    @Test fun persistedPairingRevocationDuringObservationDiscardsItsLateResult() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val active = running()
            var reads = 0
            var stops = 0
            var late: Continuation<MobileResearchDetailsDto>? = null
            val pc = client("pc-a", active, stop = {
                stops++
                StopMobileResearchRunReceiptDto("run-one", "requested")
            }, read = { args ->
                if (++reads == 1) active else {
                    @Suppress("UNCHECKED_CAST")
                    late = args.last() as Continuation<MobileResearchDetailsDto>
                    COROUTINE_SUSPENDED
                }
            }) { error("Must not change schedule") }
            var persisted: PaRuXHttpClient.AuthenticatedClient? = pc
            val state = ResearchScheduleController(MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc), { it.toString() }, CoroutineScope(coroutineContext + scope)) {
                it === persisted
            }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active, state.state.value.reviewNonce)
            await { late != null }
            persisted = null
            late!!.resume(active)
            await { !state.state.value.paired }
            assertNull(state.state.value.details)
            assertTrue(state.state.value.entries.isEmpty())
            assertEquals(2, reads)
            assertEquals(1, stops)
        } finally { scope.cancel() }
    }

    @Test fun observationBudgetKeepsTheSamePendingRunWithoutMoreMutations() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val run = running()
            val active = run.copy(overview = run.overview.copy(schedule =
                run.overview.schedule.copy(waitingToResume = true)))
            var reads = 0
            var stops = 0
            val pc = client("pc-a", active, stop = {
                stops++
                StopMobileResearchRunReceiptDto("run-one", "requested")
            }, read = { reads++; active }) { error("Must not change schedule") }
            val state = ResearchScheduleController(MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc),
                { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active, state.state.value.reviewNonce)
            await { reads == 4 } // One explicit review, then three reads while the exact run is still active.
            delay(850)
            assertEquals(4, reads)
            assertEquals(1, stops)
            assertTrue(state.state.value.details!!.overview.schedule.stopRequested)
            assertFalse(state.state.value.busy)
            assertEquals(R.string.research_schedule_stop_unconfirmed.toString(), state.state.value.message)
        } finally { scope.cancel() }
    }

    @Test fun changedReadRightsClearThePendingPrivateReview() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val run = running()
            val active = run.copy(overview = run.overview.copy(canReadDraft = true))
            var reads = 0
            val pc = client("pc-a", active, stop = {
                StopMobileResearchRunReceiptDto("run-one", "requested")
            }, read = {
                if (++reads == 1) active else run
            }) { error("Must not change schedule") }
            val state = ResearchScheduleController(MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc),
                { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active, state.state.value.reviewNonce)
            await { !state.state.value.loaded }
            assertEquals(2, reads)
            assertTrue(state.state.value.paired)
            assertTrue(state.state.value.entries.isEmpty())
            assertNull(state.state.value.details)
        } finally { scope.cancel() }
    }

    @Test fun aPrivateProposalCannotBeRewrittenFromPinnedLanToInternetTunnel() {
        val lan = "https://192.168.1.7:7420"
        val tunnel = "https://named.example.org"
        assertTrue(MobileEndpointBoundary.requiresPinnedLan("POST", "/api/v2/mobile/research-proposals/"))
        assertFalse(MobileEndpointBoundary.requiresPinnedLan("PUT", "/api/v2/mobile/research-schedules/revision"))
        MobileEndpointBoundary.requireProposalLan(lan.toHttpUrl(), lan, tunnel)
        val unsafe = listOf(
            Triple(tunnel, lan, tunnel),
            Triple(tunnel, null, tunnel),
            Triple("https://192.168.1.7:7421", lan, tunnel),
            Triple(lan, lan, "https://192.168.1.7:7421"),
            Triple("http://192.168.1.7:7420", "http://192.168.1.7:7420", tunnel)
        )
        unsafe.forEach { (active, configured, configuredTunnel) ->
            assertTrue(runCatching {
                MobileEndpointBoundary.requireProposalLan(active.toHttpUrl(), configured, configuredTunnel)
            }.exceptionOrNull() is ResearchProposalRequiresLan)
        }
    }

    @Test fun validatesAndKeepsThePrivateGoalSeparateFromThePublicScope() {
        val form = proposal.copy(hostList = "One.example.com, two.example.org", interval = "60", pages = "6", ideas = "10")
        val id = UUID.randomUUID()
        val dto = form.request(id)!!
        assertEquals(id.toString(), dto.requestId)
        assertEquals(" Private context\nsecond line ", dto.privateGoal)
        assertEquals(ResearchSourceScopeDto("public trend", listOf("one.example.com", "two.example.org"), 6), dto.scope)
        val invalid = listOf(form.copy(publicQuery = "not\na query"), form.copy(privateGoal = "\uD800"),
            form.copy(privateGoal = "x".repeat(1025)), form.copy(hostList = "https://example.com"),
            form.copy(hostList = "192.0.2.1"), form.copy(hostList = "one.example.com,ONE.example.com"),
            form.copy(hostList = "a.home.arpa"), form.copy(hostList = "host.internal"),
            form.copy(interval = "59"), form.copy(interval = "43201"), form.copy(ideas = "11"), form.copy(pages = "7"))
        invalid.forEach { assertNull(it.request(id)) }
    }

    @Test fun proposalReceiptIsExactAndDuplicateTapsDoNotDispatch() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val entry = details("revision-a")
            var calls = 0
            val pc = client("pc-a", entry, proposal = {
                calls++
                val request = it.first() as SubmitResearchProposalDto
                receipt(if (calls == 1) UUID.randomUUID().toString() else request.requestId)
            }) { error("Proposals must not change schedules") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            val nonce = state.state.value.pcNonce
            state.submitProposal(nonce, proposal)
            state.submitProposal(nonce, proposal)
            await { state.state.value.proposalMessage != null }
            assertNull(state.state.value.pendingProposal)
            assertEquals(1, calls)
            state.submitProposal(nonce, proposal) // Deliberate new submission, never an automatic retry
            await { state.state.value.pendingProposal != null }
            assertEquals(2, calls)
            assertNull(state.state.value.proposalMessage)
            assertFalse(state.state.value.entries.single().schedule.enabled)
        } finally { scope.cancel() }
    }

    @Test fun phoneProposalCompletionAndOldFormCannotCrossPcSessions() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            var pending: Continuation<ResearchProposalReceiptDto>? = null
            lateinit var request: SubmitResearchProposalDto
            val pcA = client("same-address", details("revision-a"), proposal = { args ->
                request = args.first() as SubmitResearchProposalDto
                @Suppress("UNCHECKED_CAST")
                pending = args.last() as Continuation<ResearchProposalReceiptDto>
                COROUTINE_SUSPENDED
            }) { error("Unexpected update") }
            val pcB = client("same-address", details("revision-b")) { error("Unexpected update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pcA)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            val oldNonce = state.state.value.pcNonce
            state.submitProposal(oldNonce, proposal)
            await { pending != null }
            clients.value = pcB
            await { state.state.value.entries.singleOrNull()?.schedule?.approval?.revision == "revision-b" }
            state.submitProposal(oldNonce, proposal)
            pending!!.resume(receipt(request.requestId))
            yield()
            assertNull(state.state.value.pendingProposal)
            assertNull(state.state.value.proposalMessage)
            assertFalse(state.state.value.busy)
        } finally { scope.cancel() }
    }

    @Test fun dismissed_proposal_callback_cannot_target_a_new_pc_at_the_same_address() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            var requestsA = 0
            var requestsB = 0
            val pcA = client("same-address", details("revision-a"), proposal = { args ->
                requestsA++
                receipt((args.first() as SubmitResearchProposalDto).requestId)
            }) { error("Unexpected update") }
            val pcB = client("same-address", details("revision-b"), proposal = { args ->
                requestsB++
                receipt((args.first() as SubmitResearchProposalDto).requestId)
            }) { error("Unexpected update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pcA)
            val controller = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { controller.state.value.loaded }
            val oldTap = controller.proposalSubmitter(controller.state.value.pcNonce)

            clients.value = pcB
            await { controller.state.value.entries.singleOrNull()?.schedule?.approval?.revision == "revision-b" }
            oldTap(proposal)
            yield()
            assertEquals(0, requestsA)
            assertEquals(0, requestsB)
            assertNull(controller.state.value.pendingProposal)

            controller.proposalSubmitter(controller.state.value.pcNonce)(proposal)
            await { controller.state.value.pendingProposal != null }
            assertEquals(0, requestsA)
            assertEquals(1, requestsB)
        } finally { scope.cancel() }
    }

    @Test fun refreshUsesOnlyTheExactIdleDetailGetAndUpdatesTheMatchingOverview() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val initial = details("revision-a").let { it.copy(overview = it.overview.copy(canChangeSchedule = false)) }
            val next = initial.copy(overview = initial.overview.copy(schedule =
                initial.overview.schedule.copy(lastOutcome = "interrupted")))
            var gets = 0
            val pc = client("same-address", initial, read = { args ->
                assertEquals("revision-a", args.first())
                if (++gets == 1) initial else next
            }) { error("Unexpected schedule update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) {
                it === pc
            }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === initial }
            val nonce = state.state.value.reviewNonce
            state.refreshDetails(initial.copy())
            assertEquals(1, gets)
            state.refreshDetails(initial)
            state.refreshDetails(initial)
            await { state.state.value.details === next }
            assertEquals(2, gets)
            assertEquals(next.overview, state.state.value.entries.single())
            assertFalse(nonce === state.state.value.reviewNonce)
            state.refreshDetails(initial)
            yield()
            assertEquals(2, gets)
        } finally { scope.cancel() }
    }

    @Test fun oldRefreshResultCannotCrossSameAddressPairing() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val first = details("revision-a")
            val second = details("revision-a").copy(overview = first.overview.copy(canReadDraft = true))
            var pending: Continuation<MobileResearchDetailsDto>? = null
            var readsA = 0
            var readsB = 0
            val a = client("same-address", first, read = { args ->
                if (++readsA == 1) first else {
                    @Suppress("UNCHECKED_CAST")
                    pending = args.last() as Continuation<MobileResearchDetailsDto>
                    COROUTINE_SUSPENDED
                }
            }) { error("Unexpected schedule update") }
            val b = client("same-address", second, read = { readsB++; second }) { error("Unexpected schedule update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(a)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) {
                it === clients.value
            }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === first }
            val originalSession = state.state.value.pcNonce
            state.refreshDetails(first)
            await { pending != null }
            clients.value = b
            await { state.state.value.loaded && state.state.value.pcNonce !== originalSession }
            state.openFixture("revision-a")
            await { state.state.value.details === second }
            pending!!.resume(first)
            state.refreshDetails(first)
            yield()
            assertTrue(state.state.value.details === second)
            assertEquals(1, readsB)
            assertEquals(2, readsA)
        } finally { scope.cancel() }
    }

    @Test fun activeRunCheckCannotReadFromTheReplacementPairingEvenForTheSameRevision() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val first = running()
            val second = first.copy(overview = first.overview.copy(canChangeSchedule = false))
            val settled = second.copy(overview = second.overview.copy(schedule =
                second.overview.schedule.copy(running = false, activeRunId = null, lastSettledRunId = "run-one")))
            var readsA = 0
            var readsB = 0
            val a = client("same-address", first, read = { readsA++; first }) { error("Unexpected update") }
            val b = client("same-address", second, read = { args ->
                assertEquals("revision-a", args.first())
                if (++readsB == 1) second else settled
            }) { error("Unexpected update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(a)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) {
                it === clients.value
            }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === first }
            val originalSession = state.state.value.pcNonce
            val originalReview = state.state.value.reviewNonce
            clients.value = b
            await { state.state.value.loaded && state.state.value.pcNonce !== originalSession }
            state.openFixture("revision-a")
            await { state.state.value.details === second }

            state.checkRun(first, originalReview)
            state.checkRun(second, originalReview)
            state.checkRun(second.copy(), state.state.value.reviewNonce)
            yield()
            assertEquals(1, readsA)
            assertEquals(1, readsB)
            assertTrue(state.state.value.details === second)
            val review = state.state.value.reviewNonce
            state.checkRun(second, review)
            state.checkRun(second, review)
            await { state.state.value.details === settled }
            assertEquals(2, readsB)
            assertEquals(settled.overview, state.state.value.entries.single())
            assertFalse(review === state.state.value.reviewNonce)
            state.checkRun(second, review)
            state.checkRun(settled, state.state.value.reviewNonce)
            yield()
            assertEquals(2, readsB)
        } finally { scope.cancel() }
    }

    @Test fun reopenedSameReceiptDoesNotAcceptAStaleStopOrPauseAction() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val initial = running()
            val entry = initial.copy(overview = initial.overview.copy(schedule =
                initial.overview.schedule.copy(activeRunId = "00000000-0000-0000-0000-000000000001")))
            var stops = 0
            var pauses = 0
            val pc = client("same-address", entry, stop = {
                stops++
                StopMobileResearchRunReceiptDto(entry.overview.schedule.activeRunId!!, "requested")
            }) {
                pauses++
                policyReceipt("revision-a", false)
            }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val controller = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { controller.state.value.loaded }
            controller.openFixture("revision-a")
            await { controller.state.value.details === entry }
            val oldReview = controller.state.value.reviewNonce
            controller.closeDetails()
            controller.openFixture("revision-a")
            await { controller.state.value.details === entry }
            val liveReview = controller.state.value.reviewNonce
            assertFalse(oldReview === liveReview)
            controller.stopActiveRun(entry, oldReview)
            yield()
            controller.setEnabled(entry, oldReview, false)
            yield()
            assertEquals(0, stops)
            assertEquals(0, pauses)
            assertFalse(controller.state.value.busy)
            controller.setEnabled(entry, liveReview, false)
            await { !controller.state.value.busy }
            assertEquals(1, pauses)
            assertNull(controller.state.value.details)
            assertFalse(controller.state.value.loaded)
            assertEquals(R.string.research_schedule_paused.toString(), controller.state.value.message)
        } finally { scope.cancel() }
    }

    @Test fun stopRechecksTheSelectedReviewAfterSynchronousPairingAdmission() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val entry = running()
            var stops = 0
            var closeWhenOwnershipChecked = false
            val pc = client("same-address", entry, stop = {
                stops++
                StopMobileResearchRunReceiptDto(entry.overview.schedule.activeRunId!!, "requested")
            }) { error("Unexpected update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            lateinit var controller: ResearchScheduleController
            controller = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) {
                if (closeWhenOwnershipChecked) {
                    closeWhenOwnershipChecked = false
                    controller.closeDetails()
                }
                true
            }
            await { controller.state.value.loaded }
            controller.openFixture("revision-a")
            await { controller.state.value.details === entry }
            closeWhenOwnershipChecked = true
            controller.stopActiveRun(entry, controller.state.value.reviewNonce)
            yield()
            assertFalse(closeWhenOwnershipChecked)
            assertEquals(0, stops)
            assertNull(controller.state.value.details)
            assertFalse(controller.state.value.busy)
        } finally { scope.cancel() }
    }

    @Test fun activeRunCheckRechecksTheReviewAfterSynchronousPairingAdmission() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val first = running()
            var reads = 0
            var closeWhenOwnershipChecked = false
            val pc = client("same-address", first, read = { reads++; first }) { error("Unexpected update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            lateinit var controller: ResearchScheduleController
            controller = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) {
                if (closeWhenOwnershipChecked) {
                    closeWhenOwnershipChecked = false
                    controller.closeDetails()
                }
                true
            }
            await { controller.state.value.loaded }
            controller.openFixture("revision-a")
            await { controller.state.value.details === first }
            closeWhenOwnershipChecked = true
            controller.checkRun(first, controller.state.value.reviewNonce)
            yield()
            assertFalse(closeWhenOwnershipChecked)
            assertNull(controller.state.value.details)
            assertFalse(controller.state.value.busy)
            assertEquals(1, reads)
        } finally { scope.cancel() }
    }

    @Test fun activeRunCheckDoesNotDispatchIfPersistedPairingChangesBeforeLaunch() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val first = running()
            var reads = 0
            var persisted = true
            val pc = client("same-address", first, read = { reads++; first }) { error("Unexpected update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val controller = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) {
                persisted && it === pc
            }
            await { controller.state.value.loaded }
            controller.openFixture("revision-a")
            await { controller.state.value.details === first }
            controller.checkRun(first, controller.state.value.reviewNonce)
            persisted = false
            yield()
            await { !controller.state.value.busy }
            assertEquals(1, reads)
            assertNull(controller.state.value.details)
            assertFalse(controller.state.value.paired)
        } finally { scope.cancel() }
    }

    @Test fun oldInventoryCannotOpenTheSameRevisionOnAReplacementPc() = runBlocking {
        val job = SupervisorJob(coroutineContext[Job])
        try {
            val a = details("revision-a")
            val b = details("revision-a")
            var callsA = 0
            var callsB = 0
            val pcA = client("same-address", a, read = { callsA++; a }) { error("Unexpected update") }
            val pcB = client("same-address", b, read = { callsB++; b }) { error("Unexpected update") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pcA)
            val controller = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + job)) { true }
            await { controller.state.value.loaded }
            val first = controller.state.value
            clients.value = pcB
            await { controller.state.value.loaded && controller.state.value.pcNonce !== first.pcNonce }
            val second = controller.state.value
            controller.open(first.entries.single(), first.pcNonce)
            controller.open(second.entries.single().copy(), second.pcNonce)
            controller.open(second.entries.single(), first.pcNonce)
            yield()
            assertEquals(0, callsA)
            assertEquals(0, callsB)
            assertNull(controller.state.value.details)
            controller.open(second.entries.single(), second.pcNonce)
            await { controller.state.value.details === b }
            assertEquals(1, callsB)
        } finally { job.cancel() }
    }

    @Test fun changedCoreReviewRetiresTheOldPhoneActionWithoutRetries() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            var attempts = 0
            val entry = details("revision-a")
            val pc = client("pc-a", entry) { args ->
                attempts++
                assertTrue(wire(args).enabled)
                Response.success("""{"revision":"revision-a","outcome":"review-changed"}""".toResponseBody())
            }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope)) { true }
            await { state.state.value.loaded }
            state.openFixture("revision-a")
            await { state.state.value.details === entry }
            val nonce = state.state.value.reviewNonce
            state.setEnabled(entry, nonce, true)
            await { state.state.value.message != null }
            state.setEnabled(entry, nonce, true)
            yield()
            assertEquals(1, attempts)
            assertNull(state.state.value.details)
            assertEquals(R.string.research_schedule_review_changed.toString(), state.state.value.message)
        } finally { scope.cancel() }
    }

    private fun wire(args: Array<out Any?>) = (args[1] as RequestBody).let { body ->
        assertTrue(body.isOneShot())
        val buffer = Buffer()
        body.writeTo(buffer)
        Json.decodeFromString(ReviewedMobileResearchScheduleDto.serializer(), buffer.readUtf8()).reviewedPolicy
    }

    private fun policyReceipt(revision: String, enabled: Boolean): Response<ResponseBody> =
        Response.success("""{"revision":"$revision","outcome":"applied","enabled":$enabled,"policyRevision":1}""".toResponseBody())

    private fun ResearchScheduleController.openFixture(revision: String) {
        val snapshot = state.value
        open(snapshot.entries.single { it.schedule.approval.revision == revision }, snapshot.pcNonce)
    }

    private val proposal = ResearchProposalForm(" Private context\nsecond line ", "public trend", "one.example.com")
    private fun receipt(requestId: String) = ResearchProposalReceiptDto(
        requestId, "a".repeat(64), "pending_review", "2026-12-07T04:00:00+00:00"
    )

    private fun details(revision: String, enabled: Boolean = false) = MobileResearchDetailsDto(
        MobileResearchScheduleDto(ResearchScheduleOverviewDto(
            ResearchScopeApprovalDto(revision, ResearchSourceScopeDto("test", listOf("one.example.com"), 4), 60),
            enabled, running = false
        ), true), reviewedPolicyVersion = 1, policyRevision = 0
    )

    private fun running(): MobileResearchDetailsDto {
        val initial = details("revision-a", true)
        return initial.copy(overview = initial.overview.copy(schedule = initial.overview.schedule.copy(
            running = true, activeRunId = "run-one"
        )))
    }

    private fun client(name: String, detail: MobileResearchDetailsDto,
        stop: (Array<out Any?>) -> Any? = { error("Unexpected Stop request") },
        proposal: (Array<out Any?>) -> Any? = { error("Unexpected proposal request") },
        read: (Array<out Any?>) -> Any? = { detail },
        update: (Array<out Any?>) -> Any?): PaRuXHttpClient.AuthenticatedClient {
        val api = Proxy.newProxyInstance(PaRuXApi::class.java.classLoader, arrayOf(PaRuXApi::class.java)) { _, method, args ->
            when (method.name) {
                "listResearchSchedules" -> listOf(detail.overview)
                "getResearchSchedule" -> read(args)
                "updateReviewedResearchSchedule" -> update(args)
                "stopResearchRun" -> when (val result = stop(args)) {
                    is StopMobileResearchRunReceiptDto -> Response.success(202, result)
                    else -> result
                }
                "submitResearchProposal" -> proposal(args)
                else -> error("Unexpected API call: ${method.name}")
            }
        } as PaRuXApi
        return PaRuXHttpClient.AuthenticatedClient(OkHttpClient(), api, name, "synthetic-token")
    }

    private suspend fun await(predicate: () -> Boolean) = withTimeout(5_000) {
        while (!predicate()) yield()
    }
}
