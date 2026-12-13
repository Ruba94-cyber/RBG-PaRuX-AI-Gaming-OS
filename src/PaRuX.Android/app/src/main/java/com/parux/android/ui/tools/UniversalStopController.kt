package com.parux.android.ui.tools

import com.parux.android.R
import com.parux.android.core.network.EndpointRouter
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.StopAllResult
import com.parux.android.core.network.UniversalStopCall
import com.parux.android.core.network.UniversalStopDispatch
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import java.time.OffsetDateTime

internal enum class UniversalStopAction { CHECK, STOP, RESUME }

internal data class UniversalStopView(
    val selection: Any = Any(),
    val paired: Boolean = false,
    val busy: UniversalStopAction? = null,
    val notice: Int? = null,
    val counts: Pair<Int, Int>? = null,
)

internal class UniversalStopController(
    private val clients: StateFlow<PaRuXHttpClient.AuthenticatedClient?>,
    private val scope: CoroutineScope,
    private val ownsPersistedClient: (PaRuXHttpClient.AuthenticatedClient) -> Boolean,
) {
    private data class Owner(
        val client: PaRuXHttpClient.AuthenticatedClient,
        val router: EndpointRouter,
        val route: EndpointRouter.StopRoute,
    )

    private class Operation(val owner: Owner, val selection: Any, val action: UniversalStopAction)

    private val _view = MutableStateFlow(UniversalStopView())
    val view = _view.asStateFlow()
    @Volatile private var owner: Owner? = null
    @Volatile private var operation: Operation? = null
    private var active: Job? = null

    init {
        scope.launch {
            clients.collectLatest { client ->
                adoptCurrent()
                client?.router?.route?.collect { adoptCurrent() }
            }
        }
    }

    private fun adoptCurrent() {
        val client = clients.value
        val router = client?.router
        val route = router?.stopRoute()
        val previous = owner
        val next = if (client != null && router != null && route != null && ownsPersistedClient(client) &&
            clients.value === client && router.ownsStopRoute(route)) Owner(client, router, route) else null
        if (previous?.client === next?.client && previous?.route == next?.route) return
        owner = next
        operation = null
        active?.cancel()
        active = null
        _view.value = UniversalStopView(paired = next != null)
    }

    private fun owns(op: Operation): Boolean {
        fun same(): Boolean = operation === op && owner === op.owner &&
            clients.value === op.owner.client && _view.value.selection === op.selection &&
            op.owner.router.ownsStopRoute(op.owner.route)
        return same() && ownsPersistedClient(op.owner.client) && same()
    }

    fun run(reviewedSelection: Any, action: UniversalStopAction) {
        adoptCurrent()
        val selected = owner ?: return
        if (_view.value.selection !== reviewedSelection) return
        if (operation != null) {
            // A read-only check never gets in the way of an explicit emergency Stop.
            if (action != UniversalStopAction.STOP || operation?.action != UniversalStopAction.CHECK) return
            operation = null
            active?.cancel()
        }
        val selection = if (action == UniversalStopAction.CHECK) reviewedSelection else Any()
        val op = Operation(selected, selection, action)
        operation = op
        _view.value = _view.value.copy(selection = selection, busy = action, notice = null, counts = null)

        active = scope.launch {
            fun dispatch(call: UniversalStopCall) = UniversalStopDispatch(selected.router, selected.route, call) { owns(op) }
            try {
                if (!owns(op)) return@launch
                val api = selected.client.api
                var stop: StopAllResult? = null
                val admitted = when (action) {
                    UniversalStopAction.STOP -> {
                        val response = withTimeoutOrNull(12_000) { api.stopAllAgents(dispatch(UniversalStopCall.STOP)) }
                        response?.errorBody()?.close()
                        stop = response?.body()
                        response?.code() == 200 && stop?.let(::validStopReceipt) == true
                    }
                    UniversalStopAction.RESUME -> {
                        val response = withTimeoutOrNull(12_000) { api.resumeAutomations(dispatch(UniversalStopCall.RESUME)) }
                        response?.errorBody()?.close()
                        response?.code() == 204
                    }
                    UniversalStopAction.CHECK -> true
                }
                currentCoroutineContext().ensureActive()
                if (!owns(op)) return@launch
                val status = if (admitted) withTimeoutOrNull(5_000) {
                    val response = api.getStopAllStatus(dispatch(UniversalStopCall.STATUS))
                    response.errorBody()?.close()
                    response.body()?.takeIf { response.code() == 200 }
                } else null
                currentCoroutineContext().ensureActive()
                if (!owns(op)) return@launch

                val notice = when {
                    status == null -> R.string.tools_stop_unconfirmed
                    action == UniversalStopAction.CHECK -> if (status.automationsPaused)
                        R.string.tools_automation_status_paused else R.string.tools_automation_status_available
                    action == UniversalStopAction.STOP && status.automationsPaused -> R.string.tools_stopped_all
                    action == UniversalStopAction.RESUME && !status.automationsPaused -> R.string.tools_resumed
                    else -> R.string.tools_stop_unconfirmed
                }
                val counts = stop?.takeIf { notice == R.string.tools_stopped_all }?.let {
                    it.tasksCancelled to it.autopilotRunsCancelled
                }
                _view.value = _view.value.copy(notice = notice, counts = counts)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                if (owns(op)) _view.value = _view.value.copy(notice = R.string.tools_stop_unconfirmed)
            } finally {
                if (operation === op) {
                    if (owns(op)) {
                        operation = null
                        _view.value = _view.value.copy(busy = null)
                    } else {
                        operation = null
                        owner = null
                        _view.value = UniversalStopView()
                        adoptCurrent()
                    }
                }
            }
        }
    }

    private fun validStopReceipt(value: StopAllResult): Boolean =
        value.automationsPaused && value.tasksCancelled >= 0 && value.autopilotRunsCancelled >= 0 &&
            value.timestampUtc.length in 20..40 && runCatching { OffsetDateTime.parse(value.timestampUtc) }.isSuccess
}
