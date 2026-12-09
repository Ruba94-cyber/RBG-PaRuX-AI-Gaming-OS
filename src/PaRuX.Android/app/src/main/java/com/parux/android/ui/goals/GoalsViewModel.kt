package com.parux.android.ui.goals

import com.parux.android.R
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.parux.android.core.AppContainer
import com.parux.android.core.network.CreateGoalModeTaskRequestDto
import com.parux.android.core.network.CreateGoalSpecificationRequestDto
import com.parux.android.core.network.GoalModeTaskResponseDto
import com.parux.android.core.network.GoalSpecificationVersionDto
import com.parux.android.core.network.GoalVerificationRecordDto
import com.parux.android.core.network.PaRuXHttpClient
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import retrofit2.HttpException

data class GoalsUiState(
    val latestSpecification: GoalSpecificationVersionDto? = null,
    val latestTask: GoalModeTaskResponseDto? = null,
    val verificationRecords: List<GoalVerificationRecordDto> = emptyList(),
    val loading: Boolean = false,
    val message: String? = null,
    val error: String? = null
)

class GoalsViewModel(private val container: AppContainer) : ViewModel() {
    internal val researchSchedules = ResearchScheduleController(
        container.client, { container.appContext.getString(it) }, viewModelScope, container::ownsCurrentClient
    )
    private val _state = MutableStateFlow(GoalsUiState())
    val state: StateFlow<GoalsUiState> = _state.asStateFlow()
    private val pairing = GoalClientEpoch<PaRuXHttpClient.AuthenticatedClient>()
    private var creation: Job? = null
    private var verification: Job? = null

    init {
        viewModelScope.launch {
            container.client.collect { client ->
                if (pairing.adopt(client)) {
                    creation?.cancel()
                    verification?.cancel()
                    _state.value = GoalsUiState()
                }
            }
        }
    }

    private fun owns(owner: GoalClientEpoch.Lease<PaRuXHttpClient.AuthenticatedClient>): Boolean =
        pairing.owns(owner, container.client.value) && container.ownsCurrentClient(owner.client)

    private fun publishError(error: Exception, messageId: Int) {
        val message = container.appContext.getString(messageId)
        if ((error as? HttpException)?.code() in listOf(401, 403)) _state.value = GoalsUiState(error = message)
        else _state.value = _state.value.copy(loading = false, error = message)
    }

    fun createAndRun(goal: String, criteriaText: String, role: String) {
        val owner = pairing.borrow(container.client.value) ?: return
        if (_state.value.loading || !owns(owner)) return
        val normalizedGoal = goal.trim()
        val criteria = criteriaText.lineSequence()
            .map { it.trim().removePrefix("-").removePrefix("•").trim() }
            .filter { it.isNotBlank() }
            .distinct()
            .take(24)
            .toList()
        if (normalizedGoal.isBlank()) {
            _state.value = _state.value.copy(error = container.appContext.getString(R.string.goals_err_required))
            return
        }
        if (criteria.isEmpty()) {
            _state.value = _state.value.copy(error = container.appContext.getString(R.string.goals_err_criteria))
            return
        }
        verification?.cancel()
        _state.value = _state.value.copy(loading = true, error = null, message = null)
        creation = viewModelScope.launch {
            if (!owns(owner)) return@launch
            try {
                val specification = owner.client.api.createGoal(
                    CreateGoalSpecificationRequestDto(
                        goal = normalizedGoal,
                        acceptanceCriteria = criteria,
                        changeReason = "created-from-android"
                    )
                )
                currentCoroutineContext().ensureActive()
                if (!owns(owner)) return@launch
                val task = owner.client.api.createGoalTask(
                    CreateGoalModeTaskRequestDto(
                        goalId = specification.goalId,
                        goalVersion = specification.version,
                        role = role,
                        maxRepairAttempts = if (role == "coding") 2 else 1
                    )
                )
                currentCoroutineContext().ensureActive()
                if (!owns(owner)) return@launch
                _state.value = GoalsUiState(
                    latestSpecification = specification,
                    latestTask = task,
                    loading = false,
                    message = container.appContext.getString(R.string.goals_created, specification.version)
                )
                refreshVerification()
            } catch (e: CancellationException) {
                throw e
            } catch (error: Exception) {
                if (owns(owner)) publishError(error, R.string.goals_err_create)
            }
        }
    }

    fun refreshVerification() {
        val taskId = _state.value.latestTask?.task?.id ?: return
        val owner = pairing.borrow(container.client.value) ?: return
        if (_state.value.loading || !owns(owner)) return
        fun stillCurrent() = owns(owner) && _state.value.latestTask?.task?.id == taskId
        verification?.cancel()
        verification = viewModelScope.launch {
            if (!stillCurrent()) return@launch
            try {
                val detail = owner.client.api.getGoalTaskDetail(taskId)
                currentCoroutineContext().ensureActive()
                if (!stillCurrent()) return@launch
                val records = owner.client.api.getGoalVerificationRecords(taskId)
                currentCoroutineContext().ensureActive()
                if (!stillCurrent()) return@launch
                _state.value = _state.value.copy(
                    latestSpecification = detail.specification,
                    verificationRecords = records,
                    error = null
                )
            } catch (e: CancellationException) {
                throw e
            } catch (error: Exception) {
                if (stillCurrent()) publishError(error, R.string.goals_err_refresh)
            }
        }
    }

    fun dismissMessage() { _state.value = _state.value.copy(message = null) }
    fun dismissError() { _state.value = _state.value.copy(error = null) }
}
