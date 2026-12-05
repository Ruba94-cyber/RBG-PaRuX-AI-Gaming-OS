package com.parux.android.ui.goals

import com.parux.android.R
import com.parux.android.core.network.MobileResearchDetailsDto
import com.parux.android.core.network.MobileResearchScheduleDto
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.SetMobileResearchScheduleDto
import com.parux.android.core.network.StopMobileResearchRunDto
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import retrofit2.HttpException

internal data class ResearchScheduleUiState(
    val paired: Boolean = false,
    val loaded: Boolean = false,
    val busy: Boolean = false,
    val entries: List<MobileResearchScheduleDto> = emptyList(),
    val details: MobileResearchDetailsDto? = null,
    val message: String? = null,
    val reviewNonce: Any = Any()
)

internal class ResearchScheduleController(
    private val clients: StateFlow<PaRuXHttpClient.AuthenticatedClient?>,
    private val getString: (Int) -> String,
    private val scope: CoroutineScope
) {
    private val _state = MutableStateFlow(ResearchScheduleUiState())
    val state: StateFlow<ResearchScheduleUiState> = _state.asStateFlow()
    private var current: PaRuXHttpClient.AuthenticatedClient? = null
    private var session: ResearchScheduleSession? = null
    private var active: Job? = null

    init {
        scope.launch {
            clients.collect { client ->
                if (current !== client) {
                    active?.cancel()
                    active = null
                    current = client
                    session = client?.let(::ResearchScheduleSession)
                    _state.value = ResearchScheduleUiState(paired = client != null)
                    if (client != null) refresh()
                }
            }
        }
    }

    fun refresh() = start(mutation = false, detailsCall = false) { client ->
        val entries = client.api.listResearchSchedules()
        ResearchScheduleUiState(paired = true, loaded = true, entries = entries)
    }

    fun open(revision: String) {
        if (_state.value.entries.none { it.schedule.approval.revision == revision }) return
        start(mutation = false, detailsCall = true) { client ->
            val detail = client.api.getResearchSchedule(revision)
            check(detail.overview.schedule.approval.revision == revision)
            _state.value.copy(details = detail, reviewNonce = Any())
        }
    }

    fun setEnabled(reviewed: MobileResearchDetailsDto, enabled: Boolean) {
        if (session?.canApply(clients.value, reviewed, _state.value.details, enabled) != true) return
        val revision = reviewed.overview.schedule.approval.revision
        start(mutation = true, detailsCall = true) { client ->
            val changed = client.api.updateResearchSchedule(revision, SetMobileResearchScheduleDto(enabled, confirmEnable = enabled))
            check(changed.overview.schedule.approval.revision == revision && changed.overview.schedule.enabled == enabled)
            _state.value.copy(
                entries = _state.value.entries.map { if (it.schedule.approval.revision == revision) changed.overview else it },
                details = changed,
                message = getString(if (enabled) R.string.research_schedule_enabled else R.string.research_schedule_paused)
            )
        }
    }

    fun stopActiveRun(reviewed: MobileResearchDetailsDto) {
        if (session?.canStop(clients.value, reviewed, _state.value.details) != true) return
        val schedule = reviewed.overview.schedule
        val runId = schedule.activeRunId ?: return
        val revision = schedule.approval.revision
        start(mutation = true, detailsCall = true) { client ->
            val receipt = client.api.stopResearchRun(revision, StopMobileResearchRunDto(runId))
            check(receipt.runId == runId && receipt.status == "requested")
            val pending = reviewed.overview.copy(schedule = schedule.copy(stopRequested = true))
            _state.value.copy(
                entries = _state.value.entries.map { if (it.schedule.approval.revision == revision) pending else it },
                details = reviewed.copy(overview = pending),
                message = getString(R.string.research_schedule_stop_requested)
            )
        }
    }

    fun closeDetails() {
        if (!_state.value.busy) _state.value = _state.value.copy(details = null, message = null)
    }

    private fun start(
        mutation: Boolean,
        detailsCall: Boolean,
        block: suspend (PaRuXHttpClient.AuthenticatedClient) -> ResearchScheduleUiState
    ) {
        val client = current ?: return
        val owner = session ?: return
        if (_state.value.busy || !owner.isCurrent(clients.value)) return
        _state.value = _state.value.copy(busy = true, message = null)
        active = scope.launch {
            try {
                val result = block(client)
                if (session === owner && owner.isCurrent(clients.value)) _state.value = result.copy(busy = false)
            } catch (e: CancellationException) {
                if (session === owner && owner.isCurrent(clients.value))
                    _state.value = _state.value.copy(busy = false, details = null)
                throw e
            } catch (e: Exception) {
                if (session !== owner || !owner.isCurrent(clients.value)) return@launch
                val id = when {
                    mutation -> R.string.research_schedule_change_unknown
                    e is HttpException && e.code() == 404 && !detailsCall -> R.string.research_schedule_older_core
                    e is HttpException && (e.code() == 403 || e.code() == 404) -> R.string.research_schedule_access
                    else -> R.string.research_schedule_unavailable
                }
                // Do not keep showing evidence whose access may have been withdrawn, or retry a mutation.
                _state.value = ResearchScheduleUiState(paired = true, message = getString(id))
            }
        }
    }
}
