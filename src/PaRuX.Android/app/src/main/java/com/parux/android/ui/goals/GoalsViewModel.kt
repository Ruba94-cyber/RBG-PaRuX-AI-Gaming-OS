package com.parux.android.ui.goals

import com.parux.android.R
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.parux.android.core.AppContainer
import com.parux.android.core.network.CreateGoalModeTaskRequestDto
import com.parux.android.core.network.CreateGoalSpecificationRequestDto
import com.parux.android.core.network.GoalTaskBindingDto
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

/** A selected task for review, not a new submission receipt. */
data class GoalTaskSelection(
    val id: String,
    val binding: GoalTaskBindingDto,
    val specification: GoalSpecificationVersionDto,
    val role: String? = null,
    val queuedAtSubmission: Boolean = false,
)

data class GoalsUiState(
    val latestSpecification: GoalSpecificationVersionDto? = null,
    val latestTask: GoalTaskSelection? = null,
    val reviewSession: Any? = null,
    val taskObservation: GoalTaskObservation? = null,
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
                    _state.value = GoalsUiState(reviewSession = if (client == null) null else Any())
                }
            }
        }
    }

    private fun owns(owner: GoalClientEpoch.Lease<PaRuXHttpClient.AuthenticatedClient>): Boolean =
        pairing.owns(owner, container.client.value) && container.ownsCurrentClient(owner.client)

    private fun publishError(error: Exception, messageId: Int) {
        val message = container.appContext.getString(messageId)
        if ((error as? HttpException)?.code() in listOf(401, 403)) _state.value = GoalsUiState(error = message, reviewSession = Any())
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
            var taskPostAttempted = false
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
                check(GoalReceiptBinding.confirmsNewGoal(specification, normalizedGoal, criteria))
                taskPostAttempted = true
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
                check(GoalReceiptBinding.confirmsQueuedTask(specification, task))
                val selected = GoalTaskSelection(task.task.id, task.binding, specification, task.task.role, queuedAtSubmission = true)
                _state.value = GoalsUiState(
                    latestSpecification = specification,
                    latestTask = selected,
                    reviewSession = _state.value.reviewSession,
                    loading = false,
                    message = container.appContext.getString(R.string.goals_created, specification.version)
                )
                refreshVerification(selected)
            } catch (e: CancellationException) {
                throw e
            } catch (error: Exception) {
                if (owns(owner)) {
                    val message = if (GoalReceiptBinding.isTaskAdmissionUnconfirmed(taskPostAttempted,
                            (error as? HttpException)?.code())) R.string.goals_task_unconfirmed
                        else R.string.goals_err_create
                    publishError(error, message)
                }
            }
        }
    }

    fun reopenTask(requestedId: String, reviewSession: Any) {
        val owner = pairing.borrow(container.client.value) ?: return
        if (_state.value.loading || _state.value.reviewSession !== reviewSession || !owns(owner)) return
        if (!GoalReceiptBinding.isCanonicalTaskId(requestedId)) {
            _state.value = _state.value.copy(error = container.appContext.getString(R.string.goals_reopen_invalid))
            return
        }
        fun stillCurrent() = owns(owner) && _state.value.reviewSession === reviewSession && _state.value.loading
        verification?.cancel()
        _state.value = _state.value.copy(loading = true, error = null, message = null)
        verification = viewModelScope.launch {
            if (!stillCurrent()) return@launch
            try {
                val (detail, records) = GoalReceiptBinding.reviewExistingTask(requestedId, ::stillCurrent,
                    owner.client.api::getGoalTaskDetail, owner.client.api::getGoalVerificationRecords) ?: return@launch
                if (!stillCurrent()) return@launch
                _state.value = GoalsUiState(
                    latestSpecification = detail.specification,
                    latestTask = GoalTaskSelection(requestedId, detail.binding, detail.specification),
                    reviewSession = reviewSession,
                    taskObservation = GoalTaskObservation.fromWire(detail.taskStatus),
                    verificationRecords = records,
                )
            } catch (e: CancellationException) {
                throw e
            } catch (error: Exception) {
                if (stillCurrent()) publishError(error, when ((error as? HttpException)?.code()) {
                    401, 403 -> R.string.goals_reopen_access_denied
                    404 -> R.string.goals_reopen_not_found
                    else -> R.string.goals_err_reopen
                })
            }
        }
    }

    fun refreshVerification(selected: GoalTaskSelection) {
        if (_state.value.latestTask !== selected) return
        val taskId = selected.id
        val owner = pairing.borrow(container.client.value) ?: return
        if (_state.value.loading || !owns(owner)) return
        fun stillCurrent() = owns(owner) && _state.value.latestTask === selected
        verification?.cancel()
        verification = viewModelScope.launch {
            if (!stillCurrent()) return@launch
            try {
                val detail = owner.client.api.getGoalTaskDetail(taskId)
                currentCoroutineContext().ensureActive()
                if (!stillCurrent()) return@launch
                check(GoalReceiptBinding.confirmsDetail(taskId, selected.binding, selected.specification, detail))
                // Status comes from the exact selected task even if its separate verification read is unavailable.
                _state.value = _state.value.copy(taskObservation = GoalTaskObservation.fromWire(detail.taskStatus))
                if (!stillCurrent()) return@launch
                val records = owner.client.api.getGoalVerificationRecords(taskId)
                currentCoroutineContext().ensureActive()
                if (!stillCurrent()) return@launch
                check(GoalReceiptBinding.confirmsVerification(taskId, selected.binding, records))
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
