package com.parux.android.ui.tools

import com.parux.android.R
import com.parux.android.core.network.EndpointRouter
import com.parux.android.core.network.PaRuXApi
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.StopAllResult
import com.parux.android.core.network.StopAllStatus
import com.parux.android.core.network.UniversalStopCall
import com.parux.android.core.network.UniversalStopDispatch
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.ResponseBody.Companion.toResponseBody
import org.junit.Assert.*
import org.junit.Test
import retrofit2.Response
import java.io.IOException
import java.lang.reflect.Proxy
import kotlin.coroutines.Continuation
import kotlin.coroutines.intrinsics.COROUTINE_SUSPENDED
import kotlin.coroutines.resume

@OptIn(ExperimentalCoroutinesApi::class)
class UniversalStopControllerTest {
    @Test fun exactStopShowsCountsOnlyAfterSameLeasePauseStatus() = runTest {
        val calls = mutableListOf<String>()
        val pc = client { method, args ->
            calls += method
            assertTrue((args[0] as UniversalStopDispatch).current())
            when (method) {
                "stopAllAgents" -> Response.success(200, stop)
                "getStopAllStatus" -> Response.success(200, StopAllStatus(true))
                else -> error("Unexpected call")
            }
        }
        val controller = controller(pc)
        controller.run(controller.view.value.selection, UniversalStopAction.STOP)
        runCurrent()
        assertEquals(listOf("stopAllAgents", "getStopAllStatus"), calls)
        assertEquals(R.string.tools_stopped_all, controller.view.value.notice)
        assertEquals(2 to 1, controller.view.value.counts)
    }

    @Test fun contradictoryStopAndResumeStatusDoNotReportSuccessOrReplay() = runTest {
        for (intent in listOf(UniversalStopAction.STOP, UniversalStopAction.RESUME)) {
            var mutations = 0
            var checks = 0
            val pc = client { method, _ ->
                when (method) {
                    "stopAllAgents" -> { mutations++; Response.success(200, stop) }
                    "resumeAutomations" -> { mutations++; Response.success<Unit>(204, null) }
                    "getStopAllStatus" -> { checks++; Response.success(200, StopAllStatus(intent == UniversalStopAction.RESUME)) }
                    else -> error("Unexpected call")
                }
            }
            val controller = controller(pc)
            controller.run(controller.view.value.selection, intent)
            runCurrent()
            assertEquals(1, mutations)
            assertEquals(1, checks)
            assertEquals(R.string.tools_stop_unconfirmed, controller.view.value.notice)
            assertNull(controller.view.value.counts)
        }
    }

    @Test fun unsupportedStatusAndIncompleteStopReceiptNeverCertifyTheMutation() = runTest {
        for (bad in listOf(Response.success(202, stop), Response.success(200, stop.copy(tasksCancelled = -1)),
            Response.success(200, stop.copy(timestampUtc = "")), Response.success(200, stop.copy(automationsPaused = false)))) {
            var mutations = 0
            val pc = client { method, _ ->
                check(method == "stopAllAgents")
                mutations++
                bad
            }
            val controller = controller(pc)
            controller.run(controller.view.value.selection, UniversalStopAction.STOP)
            runCurrent()
            assertEquals(1, mutations)
            assertEquals(R.string.tools_stop_unconfirmed, controller.view.value.notice)
            assertNull(controller.view.value.counts)
        }
    }

    @Test fun resumeNeverTreatsNoContentAsReadbackAndIndependentCheckIsReadOnly() = runTest {
        var mutations = 0
        var checks = 0
        val pc = client { method, _ ->
            when (method) {
                "resumeAutomations" -> { mutations++; Response.success<Unit>(204, null) }
                "getStopAllStatus" -> {
                    checks++
                    if (checks == 1) throw IOException("synthetic read failure")
                    else Response.success(200, StopAllStatus(false))
                }
                else -> error("Unexpected call")
            }
        }
        val controller = controller(pc)
        controller.run(controller.view.value.selection, UniversalStopAction.RESUME)
        runCurrent()
        assertEquals(R.string.tools_stop_unconfirmed, controller.view.value.notice)
        controller.run(controller.view.value.selection, UniversalStopAction.CHECK)
        runCurrent()
        assertEquals(R.string.tools_automation_status_available, controller.view.value.notice)
        controller.run(controller.view.value.selection, UniversalStopAction.RESUME)
        runCurrent()
        assertEquals(R.string.tools_resumed, controller.view.value.notice)
        assertEquals(2, mutations)
        assertEquals(3, checks)
    }

    @Test fun lateReadFromOldPairCannotPublishOrDispatchFromAnOldButtonAtTheSameAddress() = runTest {
        var late: Continuation<Response<StopAllStatus>>? = null
        var newCalls = 0
        val oldPc = client { method, args ->
            when (method) {
                "stopAllAgents" -> Response.success(200, stop)
                "getStopAllStatus" -> {
                    @Suppress("UNCHECKED_CAST")
                    late = args.last() as Continuation<Response<StopAllStatus>>
                    COROUTINE_SUSPENDED
                }
                else -> error("Unexpected call")
            }
        }
        val newPc = client { _, _ -> newCalls++; Response.success(200, StopAllStatus(false)) }
        val clients = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(oldPc)
        val controller = UniversalStopController(clients, backgroundScope) { it === clients.value }
        runCurrent()
        val oldSelection = controller.view.value.selection
        controller.run(oldSelection, UniversalStopAction.STOP)
        runCurrent()
        assertNotNull(late)
        clients.value = newPc
        runCurrent()
        controller.run(oldSelection, UniversalStopAction.STOP)
        late!!.resume(Response.success(200, StopAllStatus(true)))
        runCurrent()
        assertNull(controller.view.value.notice)
        assertNull(controller.view.value.busy)
        assertEquals(0, newCalls)
        controller.run(controller.view.value.selection, UniversalStopAction.CHECK)
        runCurrent()
        assertEquals(1, newCalls)
    }

    @Test fun routeRoundTripBeforePostReceiptCannotReadOrConfirmOnNewRouteEpoch() = runTest {
        var posts = 0
        var reads = 0
        val router = router()
        val pc = client(router) { method, _ ->
            when (method) {
                "stopAllAgents" -> {
                    posts++
                    router.reportLanUnreachable()
                    router.refresh()
                    Response.success(200, stop)
                }
                "getStopAllStatus" -> { reads++; Response.success(200, StopAllStatus(true)) }
                else -> error("Unexpected call")
            }
        }
        val controller = controller(pc)
        val reviewed = controller.view.value.selection
        controller.run(reviewed, UniversalStopAction.STOP)
        runCurrent()
        assertEquals(1, posts)
        assertEquals(0, reads)
        assertNull(controller.view.value.notice)
        assertNotSame(reviewed, controller.view.value.selection)
    }

    @Test fun stopPreemptsOnlyAReadOnlyCheckAndDoesNotDuplicateAnInFlightMutation() = runTest {
        var stops = 0
        var resumes = 0
        var reads = 0
        val late = mutableListOf<Continuation<Response<StopAllStatus>>>()
        val pc = client { method, args ->
            when (method) {
                "stopAllAgents" -> { stops++; Response.success(200, stop) }
                "resumeAutomations" -> { resumes++; Response.success<Unit>(204, null) }
                "getStopAllStatus" -> {
                    reads++
                    @Suppress("UNCHECKED_CAST")
                    late.add(args.last() as Continuation<Response<StopAllStatus>>)
                    COROUTINE_SUSPENDED
                }
                else -> error("Unexpected call")
            }
        }
        val controller = controller(pc)
        val reviewed = controller.view.value.selection
        controller.run(reviewed, UniversalStopAction.CHECK)
        runCurrent()
        controller.run(reviewed, UniversalStopAction.STOP)
        controller.run(reviewed, UniversalStopAction.STOP)
        controller.run(reviewed, UniversalStopAction.RESUME)
        runCurrent()
        late[0].resume(Response.success(200, StopAllStatus(false)))
        runCurrent()
        assertNull(controller.view.value.notice)
        late[1].resume(Response.success(200, StopAllStatus(true)))
        runCurrent()
        assertEquals(1, stops)
        assertEquals(0, resumes)
        assertEquals(2, reads)
        assertEquals(R.string.tools_stopped_all, controller.view.value.notice)
    }

    @Test fun revokedPersistedCredentialCannotConfirmAReceiptEvenBeforeClientFlowReplacement() = runTest {
        var owns = true
        var reads = 0
        val pc = client { method, _ ->
            when (method) {
                "stopAllAgents" -> { owns = false; Response.success(200, stop) }
                "getStopAllStatus" -> { reads++; Response.success(200, StopAllStatus(true)) }
                else -> error("Unexpected call")
            }
        }
        val controller = UniversalStopController(MutableStateFlow(pc), backgroundScope) { owns }
        runCurrent()
        controller.run(controller.view.value.selection, UniversalStopAction.STOP)
        runCurrent()
        assertEquals(0, reads)
        assertFalse(controller.view.value.paired)
        assertNull(controller.view.value.notice)
    }

    @Test fun mutationDeadlineReleasesOnlyItsLeaseWithoutAutomaticRetry() = runTest {
        var posts = 0
        var late: Continuation<Response<StopAllResult>>? = null
        val pc = client { method, args ->
            assertEquals("stopAllAgents", method)
            posts++
            @Suppress("UNCHECKED_CAST")
            late = args.last() as Continuation<Response<StopAllResult>>
            COROUTINE_SUSPENDED
        }
        val controller = controller(pc)
        controller.run(controller.view.value.selection, UniversalStopAction.STOP)
        runCurrent()
        advanceTimeBy(12_001)
        late!!.resume(Response.success(200, stop))
        runCurrent()
        assertEquals(1, posts)
        assertNull(controller.view.value.busy)
        assertEquals(R.string.tools_stop_unconfirmed, controller.view.value.notice)
    }

    @Test fun priorRenderedSelectionCannotReplayAfterACompletedStop() = runTest {
        var mutations = 0
        val pc = client { method, _ ->
            when (method) {
                "stopAllAgents" -> { mutations++; Response.success(200, stop) }
                "getStopAllStatus" -> Response.success(200, StopAllStatus(true))
                else -> error("Unexpected call")
            }
        }
        val controller = controller(pc)
        val reviewed = controller.view.value.selection
        controller.run(reviewed, UniversalStopAction.STOP)
        runCurrent()
        controller.run(reviewed, UniversalStopAction.STOP)
        runCurrent()
        assertEquals(1, mutations)
        assertEquals(R.string.tools_stopped_all, controller.view.value.notice)
    }

    @Test fun missingStatusBooleanAndCountsDoNotDecodeAsDefaultValues() {
        val json = kotlinx.serialization.json.Json { ignoreUnknownKeys = true }
        assertThrows(kotlinx.serialization.SerializationException::class.java) {
            json.decodeFromString(StopAllStatus.serializer(), "{}")
        }
        assertThrows(kotlinx.serialization.SerializationException::class.java) {
            json.decodeFromString(StopAllResult.serializer(),
                """{"automationsPaused":true,"timestampUtc":"2026-12-13T19:50:00Z"}""")
        }
    }

    @Test fun wireFenceRefusesOtherPathsOtherRouteEpochsAndSecondSend() {
        val router = router()
        var current = true
        val route = router.stopRoute()!!
        val dispatch = UniversalStopDispatch(router, route, UniversalStopCall.STOP) { current }
        val post = Request.Builder().url("https://pc.invalid/api/v1/system/stop-all").post("".toRequestBody()).build()
        val actual = dispatch.prepare(post, router, "inert")
        assertTrue(dispatch.canSend(actual))
        assertFalse(dispatch.canSend(actual))
        assertThrows(IOException::class.java) {
            dispatch.prepare(post.newBuilder().url("https://pc.invalid/api/v1/system/resume-automations").build(), router, "inert")
        }
        val verify = UniversalStopDispatch(router, route, UniversalStopCall.STOP) { current }
        assertFalse(verify.canSend(post.newBuilder().url("https://tunnel.invalid/api/v1/system/stop-all").build()))
        current = false
        assertFalse(verify.canSend(actual))
        current = true
        router.reportLanUnreachable()
        router.refresh()
        assertFalse(verify.canSend(actual))
    }

    @Test fun productionInterceptorsUsePinnedSelectedRouteAndNeverFallbackOrReprobeForStop() {
        var probes = 0
        val router = EndpointRouter("https://pc.invalid", "https://tunnel.invalid", { probes++; true })
        val trust = com.parux.android.core.network.RoutingTrustManager("pc.invalid", null, "tunnel.invalid")
        val wire = PaRuXHttpClient.createRoutedOkHttpClient("synthetic", trust, router)
        val app = wire.interceptors.single()
        val net = wire.networkInterceptors.single()

        fun chain(request: Request, proceed: (Request) -> okhttp3.Response): okhttp3.Interceptor.Chain =
            Proxy.newProxyInstance(okhttp3.Interceptor.Chain::class.java.classLoader,
                arrayOf(okhttp3.Interceptor.Chain::class.java)) { _, method, args ->
                when (method.name) {
                    "request" -> request
                    "proceed" -> proceed(args[0] as Request)
                    else -> error("Unexpected inert interceptor call")
                }
            } as okhttp3.Interceptor.Chain

        fun withLease(request: Request): Request = request.newBuilder()
            .tag(UniversalStopDispatch::class.java,
                UniversalStopDispatch(router, router.stopRoute()!!, UniversalStopCall.STOP) { true })
            .build()

        val post = Request.Builder().url("https://pc.invalid/api/v1/system/stop-all").post("".toRequestBody()).build()
        assertThrows(IOException::class.java) {
            app.intercept(chain(post) { error("Unscoped control must not reach I/O") })
        }

        var writes = 0
        assertThrows(java.net.ConnectException::class.java) {
            app.intercept(chain(withLease(post)) { prepared ->
                net.intercept(chain(prepared) {
                    writes++
                    assertEquals("pc.invalid", it.url.host)
                    assertEquals("synthetic", it.header("X-PaRuX-Device-Token"))
                    throw java.net.ConnectException("inert")
                })
            })
        }
        assertEquals(1, writes)
        assertEquals(EndpointRouter.Route.LAN, router.route.value)

        router.reportLanUnreachable()
        app.intercept(chain(withLease(post)) { prepared ->
            net.intercept(chain(prepared) {
                writes++
                assertEquals("tunnel.invalid", it.url.host)
                okhttp3.Response.Builder().request(it).protocol(okhttp3.Protocol.HTTP_1_1)
                    .code(200).message("inert").body("".toResponseBody()).build()
            })
        }).close()
        assertEquals(2, writes)
        assertEquals(0, probes)
    }

    private val stop = StopAllResult(2, 1, true, "2026-12-13T19:50:00Z")

    private fun TestScope.controller(pc: PaRuXHttpClient.AuthenticatedClient): UniversalStopController =
        UniversalStopController(MutableStateFlow(pc), backgroundScope) { it === pc }.also { runCurrent() }

    private fun router() = EndpointRouter("https://pc.invalid", "https://tunnel.invalid", { true })

    private fun client(router: EndpointRouter = router(), reply: (String, Array<out Any?>) -> Any?): PaRuXHttpClient.AuthenticatedClient {
        val api = Proxy.newProxyInstance(PaRuXApi::class.java.classLoader, arrayOf(PaRuXApi::class.java)) { _, method, args ->
            reply(method.name, args)
        } as PaRuXApi
        return PaRuXHttpClient.AuthenticatedClient(OkHttpClient(), api, "https://pc.invalid", "inert", router)
    }
}
