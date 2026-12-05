package com.parux.android.ui.goals

import com.parux.android.core.network.MobileResearchDetailsDto
import com.parux.android.core.network.MobileResearchScheduleDto
import com.parux.android.core.network.PaRuXApi
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.ResearchScheduleOverviewDto
import com.parux.android.core.network.ResearchScopeApprovalDto
import com.parux.android.core.network.ResearchSourceScopeDto
import com.parux.android.core.network.SetMobileResearchScheduleDto
import com.parux.android.core.network.StopMobileResearchRunDto
import com.parux.android.core.network.StopMobileResearchRunReceiptDto
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.yield
import okhttp3.OkHttpClient
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.lang.reflect.Proxy
import kotlin.coroutines.Continuation
import kotlin.coroutines.intrinsics.COROUTINE_SUSPENDED
import kotlin.coroutines.resume

class ResearchScheduleControllerTest {
    @Test fun resultFromAnOldPcCannotChangeTheNewPcAndLateReviewsDoNotMutate() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            val a = details("revision-a")
            val b = details("revision-b")
            var pending: Continuation<MobileResearchDetailsDto>? = null
            var changesA = 0
            var changesB = 0
            val pcA = client("pc-a", a) { args ->
                assertEquals(SetMobileResearchScheduleDto(true, true), args[1])
                changesA++
                @Suppress("UNCHECKED_CAST")
                pending = args.last() as Continuation<MobileResearchDetailsDto>
                COROUTINE_SUSPENDED
            }
            val pcB = client("pc-b", b) { changesB++; details("revision-b", true) }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pcA)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope))
            await { state.state.value.loaded }
            state.open("revision-a")
            await { state.state.value.details != null }
            state.setEnabled(a, true)
            await { pending != null }
            state.setEnabled(a, true)
            assertEquals(1, changesA)

            clients.value = pcB
            await { state.state.value.entries.singleOrNull()?.schedule?.approval?.revision == "revision-b" }
            state.open("revision-b")
            await { state.state.value.details === b }
            pending!!.resume(details("revision-a", true))
            yield()
            assertEquals(b, state.state.value.details)
            state.setEnabled(a, true)
            yield()
            assertEquals(0, changesB)
            assertFalse(state.state.value.busy)
        } finally { scope.cancel() }
    }

    @Test fun aFailedPutIsNotRetriedAndRequiresFreshStatus() = runBlocking {
        val scope = SupervisorJob(coroutineContext[Job])
        try {
            var attempts = 0
            val entry = details("revision-a")
            val pc = client("pc-a", entry) { attempts++; throw IllegalStateException("before reply") }
            val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(pc)
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope))
            await { state.state.value.loaded }
            state.open("revision-a")
            await { state.state.value.details === entry }
            state.setEnabled(entry, true)
            await { state.state.value.message != null }
            assertNull(state.state.value.details)
            assertFalse(state.state.value.loaded)
            state.setEnabled(entry, true)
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
            val state = ResearchScheduleController(clients, { it.toString() }, CoroutineScope(coroutineContext + scope))
            await { state.state.value.loaded }
            state.open("revision-a")
            await { state.state.value.details === active }
            state.stopActiveRun(active)
            await { state.state.value.details?.overview?.schedule?.stopRequested == true }
            val pending = state.state.value.details!!
            assertTrue(pending.overview.schedule.running)
            assertTrue(pending.overview.schedule.enabled)
            assertEquals("run-one", pending.overview.schedule.activeRunId)
            state.stopActiveRun(active)
            state.stopActiveRun(pending)
            yield()
            assertEquals(1, stops)
        } finally { scope.cancel() }
    }

    private fun details(revision: String, enabled: Boolean = false) = MobileResearchDetailsDto(
        MobileResearchScheduleDto(ResearchScheduleOverviewDto(
            ResearchScopeApprovalDto(revision, ResearchSourceScopeDto("test", listOf("one.example.com"), 4), 60),
            enabled, running = false
        ), true)
    )

    private fun client(name: String, detail: MobileResearchDetailsDto,
        stop: (Array<out Any?>) -> Any? = { error("Unexpected Stop request") },
        update: (Array<out Any?>) -> Any?): PaRuXHttpClient.AuthenticatedClient {
        val api = Proxy.newProxyInstance(PaRuXApi::class.java.classLoader, arrayOf(PaRuXApi::class.java)) { _, method, args ->
            when (method.name) {
                "listResearchSchedules" -> listOf(detail.overview)
                "getResearchSchedule" -> detail
                "updateResearchSchedule" -> update(args)
                "stopResearchRun" -> stop(args)
                else -> error("Unexpected API call: ${method.name}")
            }
        } as PaRuXApi
        return PaRuXHttpClient.AuthenticatedClient(OkHttpClient(), api, name, "synthetic-token")
    }

    private suspend fun await(predicate: () -> Boolean) = withTimeout(5_000) {
        while (!predicate()) yield()
    }
}
