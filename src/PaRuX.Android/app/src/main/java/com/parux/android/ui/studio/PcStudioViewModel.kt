package com.parux.android.ui.studio

import com.parux.android.R
import android.content.Context
import android.net.Uri
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.parux.android.core.ActiveProjectSelection
import com.parux.android.core.AppContainer
import com.parux.android.core.network.AgentTaskDto
import com.parux.android.core.network.AgentTaskLogEntryDto
import com.parux.android.core.network.AgentUserQuestionDto
import com.parux.android.core.network.AnswerAgentUserQuestionRequest
import com.parux.android.core.network.AttachProjectTaskRequest
import com.parux.android.core.network.CreateAgentTaskRequest
import com.parux.android.core.network.CreateProjectRequest
import com.parux.android.core.network.MobileArtifactDto
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.PcComputerUseApproval
import com.parux.android.core.network.ProjectDto
import com.parux.android.core.network.ProjectKnowledgePackDto
import com.parux.android.core.network.RunWorkflowRequest
import com.parux.android.core.network.TimelineEntry
import com.parux.android.core.network.WorkflowDto
import com.parux.android.core.supervision.PcTaskSupervisor
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import retrofit2.HttpException
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull

/** A human-readable projection of an AgentTask's resultJson for mobile review. */
data class PcTaskResultView(
    val taskId: String,
    val role: String,
    val goal: String,
    val status: String,
    val stage: String?,
    val verificationStatus: String?,
    val summary: String?,
    val branch: String?,
    val worktree: String?,
    val diff: String?,
    val stepsTaken: Int?,
    val rawFallback: String?
)

data class PcStudioUiState(
    val projects: List<ProjectDto> = emptyList(),
    val selectedProjectId: String? = null,
    val projectSelectionInitialized: Boolean = false,
    val tasks: List<AgentTaskDto> = emptyList(),
    val pendingApprovals: List<AgentTaskDto> = emptyList(),
    val approvalTask: AgentTaskDto? = null,
    val userQuestionTask: AgentTaskDto? = null,
    val userQuestion: AgentUserQuestionDto? = null,
    val workflows: List<WorkflowDto> = emptyList(),
    val workflowEpoch: Any = Any(),
    val workflowSubmitting: Boolean = false,
    val confirmedWorkflow: PcStudioConfirmedWorkflow? = null,
    val confirmedWorkflowObservation: PcStudioWorkflowObservation = PcStudioWorkflowObservation.Awaiting,
    val confirmedWorkflowRows: List<AgentTaskDto> = emptyList(),
    val artifacts: List<MobileArtifactDto> = emptyList(),
    val knowledge: ProjectKnowledgePackDto? = null,
    val knowledgeLoading: Boolean = false,
    val timeline: List<TimelineEntry> = emptyList(),
    val selectedTaskId: String? = null,
    val selectedTaskLogs: List<AgentTaskLogEntryDto> = emptyList(),
    val showTaskLogs: Boolean = false,
    val taskResult: PcTaskResultView? = null,
    val continuationParent: AgentTaskDto? = null,
    val downloadingArtifactId: String? = null,
    val loading: Boolean = false,
    val actionInFlight: Boolean = false,
    val message: String? = null,
    val error: String? = null
)

/** Main-thread ownership fence. Cancellation is an optimization; only the current lease may publish. */
internal class PcStudioReadFence<Client : Any, Scope> {
    class Read<Client : Any, Scope>(val client: Client, val scope: Scope)

    private var active: Read<Client, Scope>? = null

    fun begin(client: Client, scope: Scope): Read<Client, Scope> =
        Read(client, scope).also { active = it }

    fun invalidate() { active = null }

    fun owns(read: Read<Client, Scope>, client: Client?): Boolean =
        active === read && read.client === client

    fun allows(read: Read<Client, Scope>, client: Client?, scope: Scope): Boolean =
        owns(read, client) && read.scope == scope

    fun publish(read: Read<Client, Scope>, client: Client?, scope: Scope, action: () -> Unit) {
        if (allows(read, client, scope)) action()
    }
}

class PcStudioViewModel(private val container: AppContainer) : ViewModel() {
    companion object {
        const val UserInputWaitingStage = "Waiting for user input"
        fun isUserInputPending(task: AgentTaskDto): Boolean =
            task.status == "waiting" && task.stage == UserInputWaitingStage
    }

    private val _state = MutableStateFlow(PcStudioUiState())
    val state: StateFlow<PcStudioUiState> = _state.asStateFlow()

    private val json = Json { ignoreUnknownKeys = true; prettyPrint = true }
    private var pollingJob: Job? = null
    private var refreshJob: Job? = null
    private var knowledgeJob: Job? = null
    private var workflowJob: Job? = null
    private val workflowInputSession = PcStudioWorkflowInputSession<PaRuXHttpClient.AuthenticatedClient>()
    internal val workflowInput = workflowInputSession.input
    private val studioReads = PcStudioReadFence<PaRuXHttpClient.AuthenticatedClient, ActiveProjectSelection>()
    private val knowledgeReads = PcStudioReadFence<PaRuXHttpClient.AuthenticatedClient, Pair<String?, ActiveProjectSelection>>()
    private var observedClient = container.client.value

    fun startPolling() {
        if (pollingJob?.isActive == true) return
        pollingJob = viewModelScope.launch {
            container.client.collectLatest { client ->
                if (container.client.value !== client) return@collectLatest
                reconcileReadConnection(client)
                if (client != null) {
                    while (isActive && container.client.value === client) {
                        if (refreshJob?.isActive != true) {
                            refresh(silent = _state.value.tasks.isNotEmpty() || _state.value.projects.isNotEmpty())
                        }
                        delay(3_000)
                    }
                }
            }
        }
    }

    private fun reconcileReadConnection(client: PaRuXHttpClient.AuthenticatedClient?) {
        if (observedClient === client) return
        val oldClient = observedClient
        observedClient = client
        studioReads.invalidate()
        knowledgeReads.invalidate()
        refreshJob?.cancel()
        knowledgeJob?.cancel()
        workflowJob?.cancel()
        workflowJob = null
        workflowInputSession.clear()
        // Route rotation for the same pairing can retain the last known snapshot while it refreshes.
        // A disconnect or another pairing must not display old remote status/approval prompts.
        // ActiveProjectStore is a separate owner preference and is not reset here.
        _state.value = if (client != null && oldClient?.deviceToken == client.deviceToken) {
            _state.value.copy(loading = false, knowledgeLoading = false, workflowEpoch = Any(),
                workflowSubmitting = false, confirmedWorkflow = null, confirmedWorkflowObservation = PcStudioWorkflowObservation.Awaiting,
                confirmedWorkflowRows = emptyList())
        } else {
            PcStudioUiState()
        }
    }

    fun refresh(silent: Boolean = false) {
        val client = container.client.value
        reconcileReadConnection(client)
        if (client == null) return
        val selection = container.activeProjectStore.selection.value
        val read = studioReads.begin(client, selection)
        val queuedAtStart = _state.value.confirmedWorkflow
        val workflowEpochAtStart = _state.value.workflowEpoch
        refreshJob?.cancel()
        if (!silent) _state.value = _state.value.copy(loading = true, error = null)
        fun currentSelection() = container.activeProjectStore.selection.value
        fun canPublish() = studioReads.allows(read, container.client.value, currentSelection())
        var workflowAccessDenied = false
        fun observeWorkflowTasks(result: PcStudioWorkflowRefresh, tasks: List<AgentTaskDto> = emptyList()) {
            if (queuedAtStart == null) return
            studioReads.publish(read, container.client.value, currentSelection()) {
                val current = _state.value
                if (current.workflowEpoch !== workflowEpochAtStart || current.confirmedWorkflow !== queuedAtStart)
                    return@publish
                val observation = if (container.ownsCurrentClient(client)) result else PcStudioWorkflowRefresh.AccessDenied
                workflowAccessDenied = observation == PcStudioWorkflowRefresh.AccessDenied
                val readback = PcStudioWorkflowReadback(current.confirmedWorkflow, current.confirmedWorkflowObservation)
                    .afterRefresh(queuedAtStart, observation)
                _state.value = current.copy(
                    confirmedWorkflow = readback.receipt,
                    confirmedWorkflowObservation = readback.observation,
                    confirmedWorkflowRows = if (observation == PcStudioWorkflowRefresh.Observed)
                        queuedAtStart.projectTaskRows(tasks) else emptyList(),
                    error = if (observation == PcStudioWorkflowRefresh.AccessDenied)
                        container.appContext.getString(R.string.studio_workflow_status_denied) else current.error
                )
            }
        }

        refreshJob = viewModelScope.launch {
            try {
                val api = client.api
                // With a confirmed receipt, use the same task GET before unrelated
                // Studio requests, and publish its scoped result independently.
                val workflowTasks = if (queuedAtStart != null) {
                    if (!canPublish()) return@launch
                    if (!container.ownsCurrentClient(client)) {
                        observeWorkflowTasks(PcStudioWorkflowRefresh.AccessDenied)
                        return@launch
                    }
                    val tasks = try { api.listAgentTasks().tasks }
                    catch (e: CancellationException) { throw e }
                    catch (e: Exception) {
                        val denied = (e as? HttpException)?.code() in listOf(401, 403)
                        observeWorkflowTasks(if (denied) PcStudioWorkflowRefresh.AccessDenied else PcStudioWorkflowRefresh.Unavailable)
                        throw e
                    }
                    observeWorkflowTasks(PcStudioWorkflowRefresh.Observed, tasks)
                    if (!canPublish() || !container.ownsCurrentClient(client)) return@launch
                    tasks
                } else null
                val projects = api.listProjects().projects.sortedByDescending { it.updatedUtc }
                if (!canPublish()) return@launch
                val previous = _state.value
                val selectedProject = when {
                    selection.initialized && selection.projectId == null -> null
                    selection.initialized && projects.any { it.id == selection.projectId } -> selection.projectId
                    selection.initialized -> null
                    !previous.projectSelectionInitialized -> projects.firstOrNull()?.id
                    previous.selectedProjectId == null -> null
                    projects.any { it.id == previous.selectedProjectId } -> previous.selectedProjectId
                    else -> projects.firstOrNull()?.id
                }

                val tasks = (workflowTasks ?: api.listAgentTasks().tasks).sortedByDescending { it.updatedUtc }
                val pendingApprovals = tasks.filter(PcComputerUseApproval::isPending)
                val workflows = try {
                    api.listWorkflows().sortedWith(
                        compareBy<WorkflowDto> { it.name.lowercase() }.thenByDescending { it.versionNumber })
                } catch (e: HttpException) {
                    if (canPublish() && e.code() in listOf(401, 403)) {
                        workflowInputSession.clear()
                        _state.value = _state.value.copy(workflows = emptyList())
                    }
                    throw e
                }
                if (!canPublish()) return@launch
                if (!container.ownsCurrentClient(client)) {
                    workflowInputSession.clear()
                    return@launch
                }
                // A definitive withdrawal or changed saved version must not
                // depend on the other Studio panels finishing their reads.
                _state.value = _state.value.copy(workflows = workflows)
                workflowInput.value?.review?.let(::ownsWorkflowInput)
                val artifacts = api.listMobileArtifacts(selectedProject).artifacts.sortedByDescending { it.updatedUtc }
                val timeline = api.getObservabilityTimeline(100).entries
                if (!canPublish()) return@launch

                val selectedTaskId = _state.value.selectedTaskId
                val logs = if (selectedTaskId != null && tasks.any { it.id == selectedTaskId }) {
                    try { api.getAgentTaskLogs(selectedTaskId).logs } catch (e: CancellationException) { throw e }
                    catch (_: Exception) { null }
                } else emptyList()

                if (!canPublish()) return@launch
                studioReads.publish(read, container.client.value, currentSelection()) {
                    // Copy the latest UI state rather than undoing changes made during these reads.
                    val current = _state.value
                    if (queuedAtStart != null && !container.ownsCurrentClient(client)) {
                        observeWorkflowTasks(PcStudioWorkflowRefresh.AccessDenied)
                        return@publish
                    }
                    val openResultId = current.taskResult?.taskId
                    val refreshedResult = openResultId?.let { id -> tasks.firstOrNull { it.id == id }?.let(::toResultView) }
                    val openApprovalId = current.approvalTask?.id
                    val refreshedApproval = openApprovalId?.let { id -> pendingApprovals.firstOrNull { it.id == id } }
                    val openQuestionTaskId = current.userQuestionTask?.id
                    val refreshedQuestionTask = openQuestionTaskId?.let { id ->
                        tasks.firstOrNull { it.id == id && isUserInputPending(it) }
                    }
                    _state.value = current.copy(
                        projects = projects,
                        selectedProjectId = selectedProject,
                        projectSelectionInitialized = true,
                        tasks = tasks,
                        pendingApprovals = pendingApprovals,
                        approvalTask = refreshedApproval,
                        userQuestionTask = refreshedQuestionTask,
                        userQuestion = current.userQuestion.takeIf { refreshedQuestionTask != null },
                        workflows = workflows,
                        artifacts = artifacts,
                        knowledge = current.knowledge?.takeIf { it.projectId == selectedProject },
                        timeline = timeline,
                        selectedTaskLogs = logs?.takeIf { current.selectedTaskId == selectedTaskId } ?: current.selectedTaskLogs,
                        taskResult = refreshedResult,
                        loading = false
                    )
                    tasks.asSequence()
                        .filter { it.status !in setOf("completed", "failed", "cancelled", "blocked") }
                        .takeWhile { canPublish() }
                        .forEach { PcTaskSupervisor.monitor(container.appContext, it.id) }
                    if (canPublish() && !selection.initialized && selectedProject != null) {
                        container.activeProjectStore.select(selectedProject)
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (!container.ownsCurrentClient(client)) {
                    workflowInput.value?.review?.takeIf { it.client === client }?.let(workflowInputSession::retire)
                    observeWorkflowTasks(PcStudioWorkflowRefresh.AccessDenied)
                }
                studioReads.publish(read, container.client.value, currentSelection()) {
                    val current = _state.value
                    if (!workflowAccessDenied) _state.value = current.copy(error = container.appContext.getString(R.string.studio_err_refresh))
                }
            } finally {
                if (studioReads.owns(read, container.client.value)) _state.value = _state.value.copy(loading = false)
            }
        }
    }

    fun selectProject(id: String?) {
        reconcileReadConnection(container.client.value)
        if (id != null && _state.value.projects.none { it.id == id }) return
        container.activeProjectStore.select(id)
        knowledgeReads.invalidate()
        knowledgeJob?.cancel()
        _state.value = _state.value.copy(
            selectedProjectId = id,
            projectSelectionInitialized = true,
            knowledge = null,
            knowledgeLoading = false
        )
        refresh(silent = true)
    }

    fun refreshKnowledge() {
        val client = container.client.value
        reconcileReadConnection(client)
        val projectId = _state.value.selectedProjectId
        if (client == null || projectId.isNullOrBlank()) {
            knowledgeReads.invalidate()
            knowledgeJob?.cancel()
            _state.value = _state.value.copy(knowledge = null, knowledgeLoading = false)
            return
        }
        fun scope() = _state.value.selectedProjectId to container.activeProjectStore.selection.value
        val read = knowledgeReads.begin(client, scope())
        knowledgeJob?.cancel()
        _state.value = _state.value.copy(knowledgeLoading = true, error = null)
        knowledgeJob = viewModelScope.launch {
            try {
                val pack = client.api.getProjectKnowledge(projectId)
                if (pack.projectId != projectId) throw IllegalStateException("Mismatched Project knowledge")
                knowledgeReads.publish(read, container.client.value, scope()) {
                    _state.value = _state.value.copy(knowledge = pack, knowledgeLoading = false)
                }
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                knowledgeReads.publish(read, container.client.value, scope()) {
                    _state.value = _state.value.copy(
                        knowledgeLoading = false, error = container.appContext.getString(R.string.studio_err_knowledge)
                    )
                }
            } finally {
                if (knowledgeReads.owns(read, container.client.value)) {
                    _state.value = _state.value.copy(knowledgeLoading = false)
                }
            }
        }
    }

    fun createProject(goal: String) {
        if (goal.isBlank()) return
        val client = container.client.value ?: return
        viewModelScope.launch {
            beginAction(container.appContext.getString(R.string.studio_creating_project))
            try {
                val project = client.api.createProject(CreateProjectRequest(goal.trim()))
                container.activeProjectStore.select(project.id)
                _state.value = _state.value.copy(
                    selectedProjectId = project.id,
                    projectSelectionInitialized = true,
                    knowledge = null,
                    actionInFlight = false,
                    message = container.appContext.getString(R.string.studio_project_created)
                )
                refresh(silent = true)
            } catch (e: Exception) { failAction(e) }
        }
    }

    fun startPcTask(goal: String, role: String, projectId: String? = _state.value.selectedProjectId) {
        createTask(goal = goal, role = role, projectId = projectId, parentId = null)
    }

    fun requestContinuation(task: AgentTaskDto) {
        _state.value = _state.value.copy(continuationParent = task, taskResult = null)
    }

    fun dismissContinuation() {
        _state.value = _state.value.copy(continuationParent = null)
    }

    fun continueTask(parent: AgentTaskDto, instruction: String) {
        if (instruction.isBlank()) return
        val projectId = projectContainingTask(parent.id) ?: _state.value.selectedProjectId
        val role = parent.role?.takeIf { it.isNotBlank() } ?: "coding"
        _state.value = _state.value.copy(continuationParent = null)
        createTask(
            goal = "Continue from task ${parent.id.take(8)} (${parent.goal}):\n${instruction.trim()}",
            role = role,
            projectId = projectId,
            parentId = parent.id
        )
    }

    private fun createTask(goal: String, role: String, projectId: String?, parentId: String?) {
        if (goal.isBlank()) return
        val client = container.client.value ?: return
        viewModelScope.launch {
            beginAction(
                when (role) {
                    "computer-use" -> container.appContext.getString(R.string.studio_sending_cu)
                    "coding" -> container.appContext.getString(R.string.studio_sending_code)
                    else -> container.appContext.getString(R.string.studio_sending_task)
                }
            )
            try {
                val task = client.api.createAgentTask(
                    CreateAgentTaskRequest(
                        goal = goal.trim(),
                        parentId = parentId,
                        role = role,
                        maxRepairAttempts = if (role == "coding") 1 else 0
                    )
                )
                if (!projectId.isNullOrBlank()) client.api.attachProjectTask(projectId, AttachProjectTaskRequest(task.id))
                PcTaskSupervisor.monitor(container.appContext, task.id)

                _state.value = _state.value.copy(
                    selectedTaskId = task.id,
                    knowledge = _state.value.knowledge?.takeIf { it.projectId != projectId },
                    actionInFlight = false,
                    message = when (role) {
                        "coding" -> container.appContext.getString(R.string.studio_queued_code)
                        "computer-use" -> container.appContext.getString(R.string.studio_queued_cu)
                        else -> container.appContext.getString(R.string.studio_queued)
                    }
                )
                refresh(silent = true)
            } catch (e: Exception) { failAction(e) }
        }
    }

    private fun projectContainingTask(taskId: String): String? =
        _state.value.projects.firstOrNull { taskId in it.taskIds }?.id

    fun downloadArtifact(context: Context, artifact: MobileArtifactDto, destination: Uri) {
        if (!artifact.downloadable || artifact.versionNumber <= 0) return
        val client = container.client.value ?: return
        viewModelScope.launch {
            _state.value = _state.value.copy(downloadingArtifactId = artifact.id, error = null)
            try {
                withContext(Dispatchers.IO) {
                    client.api.downloadMobileArtifact(artifact.id, artifact.versionNumber).use { body ->
                        val output = context.contentResolver.openOutputStream(destination, "w")
                            ?: throw IllegalStateException(container.appContext.getString(R.string.studio_dest_failed))
                        output.use { stream -> body.byteStream().use { input -> input.copyTo(stream) } }
                    }
                }
                _state.value = _state.value.copy(
                    downloadingArtifactId = null,
                    message = container.appContext.getString(R.string.studio_saved, artifact.fileName ?: artifact.title)
                )
            } catch (e: Exception) {
                _state.value = _state.value.copy(downloadingArtifactId = null, error = e.message ?: container.appContext.getString(R.string.studio_download_failed))
            }
        }
    }

    fun requestComputerUseApproval(task: AgentTaskDto) {
        if (!PcComputerUseApproval.isPending(task)) {
            _state.value = _state.value.copy(error = container.appContext.getString(R.string.studio_not_awaiting))
            return
        }
        _state.value = _state.value.copy(
            approvalTask = task,
            userQuestionTask = null,
            userQuestion = null,
            taskResult = null,
            showTaskLogs = false
        )
    }

    fun dismissComputerUseApproval() { _state.value = _state.value.copy(approvalTask = null) }

    fun approveComputerUseOnce(task: AgentTaskDto) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            beginAction(container.appContext.getString(R.string.studio_approving))
            try {
                val current = client.api.getAgentTask(task.id)
                if (!PcComputerUseApproval.isPending(current)) {
                    _state.value = _state.value.copy(
                        actionInFlight = false,
                        approvalTask = null,
                        error = container.appContext.getString(R.string.studio_changed_approval)
                    )
                    refresh(silent = true)
                    return@launch
                }

                // Core owns and atomically validates the actual transition + audit. Android sends
                // only the task id; it cannot choose an arbitrary target status/stage or append a
                // forged audit record through a generic task-state mutation endpoint.
                client.api.approveComputerUseOnce(current.id)
                PcTaskSupervisor.monitor(container.appContext, current.id)
                _state.value = _state.value.copy(
                    approvalTask = null,
                    actionInFlight = false,
                    message = container.appContext.getString(R.string.studio_approved)
                )
                refresh(silent = true)
            } catch (e: Exception) { failAction(e) }
        }
    }

    fun denyComputerUse(task: AgentTaskDto) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            beginAction(container.appContext.getString(R.string.studio_denying))
            try {
                val current = client.api.getAgentTask(task.id)
                if (!PcComputerUseApproval.isPending(current)) {
                    _state.value = _state.value.copy(
                        actionInFlight = false,
                        approvalTask = null,
                        error = container.appContext.getString(R.string.studio_changed_denial)
                    )
                    refresh(silent = true)
                    return@launch
                }
                client.api.cancelAgentTask(current.id)
                PcTaskSupervisor.markHandled(container.appContext, current.id, "cancelled")
                _state.value = _state.value.copy(
                    approvalTask = null,
                    actionInFlight = false,
                    message = container.appContext.getString(R.string.studio_denied)
                )
                refresh(silent = true)
            } catch (e: Exception) { failAction(e) }
        }
    }

    fun requestUserQuestion(task: AgentTaskDto) {
        if (!isUserInputPending(task)) {
            _state.value = _state.value.copy(error = container.appContext.getString(R.string.studio_not_waiting_input))
            return
        }
        val client = container.client.value ?: return
        viewModelScope.launch {
            try {
                val questionState = client.api.getAgentUserQuestion(task.id)
                val question = questionState.pendingQuestion
                if (question == null) {
                    _state.value = _state.value.copy(error = container.appContext.getString(R.string.studio_question_changed))
                    refresh(silent = true)
                    return@launch
                }
                _state.value = _state.value.copy(
                    userQuestionTask = task,
                    userQuestion = question,
                    approvalTask = null,
                    taskResult = null,
                    showTaskLogs = false,
                    error = null
                )
            } catch (e: Exception) { failAction(e) }
        }
    }

    fun dismissUserQuestion() {
        _state.value = _state.value.copy(userQuestionTask = null, userQuestion = null)
    }

    fun answerUserQuestion(answer: String) {
        val task = _state.value.userQuestionTask ?: return
        val question = _state.value.userQuestion ?: return
        val trimmed = answer.trim()
        if (trimmed.isBlank()) return
        if (!question.allowOther && trimmed !in question.options) {
            _state.value = _state.value.copy(error = container.appContext.getString(R.string.studio_choose_option))
            return
        }
        val client = container.client.value ?: return
        viewModelScope.launch {
            beginAction(container.appContext.getString(R.string.studio_sending_answer))
            try {
                // Re-read the durable pending question immediately before mutation. This prevents a
                // stale mobile dialog from answering a newer question after another surface acted.
                val latest = client.api.getAgentUserQuestion(task.id).pendingQuestion
                if (latest == null || latest.id != question.id) {
                    _state.value = _state.value.copy(
                        actionInFlight = false,
                        userQuestionTask = null,
                        userQuestion = null,
                        error = container.appContext.getString(R.string.studio_question_changed2)
                    )
                    refresh(silent = true)
                    return@launch
                }
                client.api.answerAgentUserQuestion(
                    task.id,
                    AnswerAgentUserQuestionRequest(questionId = question.id, answer = trimmed)
                )
                PcTaskSupervisor.monitor(container.appContext, task.id)
                _state.value = _state.value.copy(
                    userQuestionTask = null,
                    userQuestion = null,
                    actionInFlight = false,
                    message = container.appContext.getString(R.string.studio_answer_recorded)
                )
                refresh(silent = true)
            } catch (e: Exception) { failAction(e) }
        }
    }

    fun cancelTask(id: String) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try {
                client.api.cancelAgentTask(id)
                PcTaskSupervisor.markHandled(container.appContext, id, "cancelled")
                _state.value = _state.value.copy(
                    userQuestionTask = _state.value.userQuestionTask?.takeIf { it.id != id },
                    userQuestion = _state.value.userQuestion.takeIf { _state.value.userQuestionTask?.id != id },
                    message = container.appContext.getString(R.string.studio_cancel_requested)
                )
                refresh(silent = true)
            } catch (e: Exception) { failAction(e) }
        }
    }

    fun showTaskLogs(id: String) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try {
                val logs = client.api.getAgentTaskLogs(id).logs
                _state.value = _state.value.copy(
                    selectedTaskId = id,
                    selectedTaskLogs = logs,
                    showTaskLogs = true,
                    taskResult = null,
                    approvalTask = null,
                    userQuestionTask = null,
                    userQuestion = null,
                    error = null
                )
            } catch (e: Exception) { failAction(e) }
        }
    }

    fun dismissTaskLogs() { _state.value = _state.value.copy(showTaskLogs = false) }
    fun showTaskResult(task: AgentTaskDto) {
        _state.value = _state.value.copy(
            taskResult = toResultView(task),
            showTaskLogs = false,
            approvalTask = null,
            userQuestionTask = null,
            userQuestion = null
        )
    }
    fun dismissTaskResult() { _state.value = _state.value.copy(taskResult = null) }

    internal fun reviewWorkflowPrerequisites(
        receipt: PcStudioConfirmedWorkflow,
        epoch: Any,
        step: Int,
    ): PcStudioPrerequisiteReview? {
        val client = container.client.value ?: return null
        val current = _state.value
        val review = PcStudioPrerequisiteReview(receipt, epoch, step)
        return review.takeIf { observedClient === client && container.ownsCurrentClient(client)
            && it.belongsTo(current.confirmedWorkflow, current.workflowEpoch) && receipt.hasPrerequisites(step) }
    }

    internal fun openWorkflowInput(workflow: WorkflowDto) {
        reviewWorkflow(workflow)?.let(workflowInputSession::open)
    }

    internal fun attachWorkflowInput(review: PcStudioWorkflowReview<PaRuXHttpClient.AuthenticatedClient>, visit: Any): Boolean =
        ownsWorkflowInput(review) && workflowInputSession.attach(review, visit)

    internal fun detachWorkflowInput(review: PcStudioWorkflowReview<PaRuXHttpClient.AuthenticatedClient>, visit: Any) =
        workflowInputSession.detach(review, visit)

    internal fun editWorkflowInput(review: PcStudioWorkflowReview<PaRuXHttpClient.AuthenticatedClient>, visit: Any, text: String) {
        if (ownsWorkflowInput(review)) workflowInputSession.edit(review, visit, text)
    }

    internal fun dismissWorkflowInput(review: PcStudioWorkflowReview<PaRuXHttpClient.AuthenticatedClient>, visit: Any) {
        workflowInputSession.dismiss(review, visit)
    }

    internal fun confirmWorkflowInput(review: PcStudioWorkflowReview<PaRuXHttpClient.AuthenticatedClient>, visit: Any) {
        if (!ownsWorkflowInput(review) || _state.value.workflowSubmitting || workflowJob?.isActive == true) return
        val input = workflowInputSession.consume(review, visit) ?: return
        runWorkflow(review, input)
    }

    private fun ownsWorkflowInput(review: PcStudioWorkflowReview<PaRuXHttpClient.AuthenticatedClient>): Boolean {
        val state = _state.value
        val owned = observedClient === review.client && review.belongsTo(container.client.value, state.workflowEpoch) &&
            container.ownsCurrentClient(review.client) && review.matchesSavedVersion(state.workflows)
        if (!owned) workflowInputSession.retire(review)
        return owned
    }

    internal fun reviewWorkflow(workflow: WorkflowDto): PcStudioWorkflowReview<PaRuXHttpClient.AuthenticatedClient>? {
        val client = container.client.value ?: return null
        val state = _state.value
        if (observedClient !== client || state.workflowSubmitting || workflow.steps.size !in 1..64 ||
            !container.ownsCurrentClient(client)) return null
        return PcStudioWorkflowReview(client, state.workflowEpoch, workflow).takeIf { it.matchesSavedVersion(state.workflows) }
    }

    internal fun runWorkflow(review: PcStudioWorkflowReview<PaRuXHttpClient.AuthenticatedClient>, input: String?) {
        val client = review.client
        fun belongs() = observedClient === client && review.belongsTo(container.client.value, _state.value.workflowEpoch)
            && container.ownsCurrentClient(client)
        val prior = _state.value
        if (!belongs() || prior.workflowSubmitting || workflowJob?.isActive == true) return
        if (!review.matchesSavedVersion(prior.workflows)) {
            _state.value = prior.copy(error = container.appContext.getString(R.string.studio_workflow_changed))
            return
        }
        _state.value = prior.copy(workflowSubmitting = true, error = null,
            message = container.appContext.getString(R.string.studio_starting_workflow))
        workflowJob = viewModelScope.launch {
            try {
                if (!belongs() || !review.claimSubmission(container.client.value, _state.value.workflowEpoch, _state.value.workflows))
                    return@launch
                val result = client.api.runWorkflow(review.workflow.id, RunWorkflowRequest(input?.takeIf { it.isNotBlank() }))
                currentCoroutineContext().ensureActive()
                if (!belongs()) return@launch
                val confirmed = review.confirm(result)
                if (confirmed == null) {
                    _state.value = _state.value.copy(message = null,
                        error = container.appContext.getString(R.string.studio_workflow_unconfirmed))
                    return@launch
                }
                // Use only the existing admitted PC task snapshot for statuses. No receipt
                // may register background work or cause a fresh per-task request.
                _state.value = _state.value.copy(confirmedWorkflow = confirmed, confirmedWorkflowObservation = PcStudioWorkflowObservation.Awaiting,
                    confirmedWorkflowRows = emptyList(),
                    message = container.appContext.getString(R.string.studio_workflow_queued, confirmed.orderedIds.size))
                refresh(silent = true)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (belongs()) {
                    val denied = (e as? HttpException)?.code() in listOf(401, 403)
                    _state.value = _state.value.copy(
                        confirmedWorkflow = if (denied) null else _state.value.confirmedWorkflow,
                        confirmedWorkflowObservation = if (denied) PcStudioWorkflowObservation.Awaiting
                            else _state.value.confirmedWorkflowObservation,
                        confirmedWorkflowRows = if (denied) emptyList() else _state.value.confirmedWorkflowRows,
                        message = null,
                        error = container.appContext.getString(if (denied) R.string.studio_workflow_denied else R.string.studio_workflow_unconfirmed))
                }
            } finally {
                if (review.belongsTo(container.client.value, _state.value.workflowEpoch)) {
                    _state.value = if (belongs()) _state.value.copy(workflowSubmitting = false)
                    else _state.value.copy(workflowSubmitting = false, confirmedWorkflow = null,
                        confirmedWorkflowObservation = PcStudioWorkflowObservation.Awaiting,
                        confirmedWorkflowRows = emptyList(), message = null)
                }
            }
        }
    }

    fun dismissMessage() { _state.value = _state.value.copy(message = null) }
    fun dismissError() { _state.value = _state.value.copy(error = null) }

    private fun beginAction(message: String) {
        _state.value = _state.value.copy(actionInFlight = true, message = message, error = null)
    }
    private fun failAction(e: Exception) {
        _state.value = _state.value.copy(actionInFlight = false, error = e.message ?: container.appContext.getString(R.string.studio_action_failed))
    }

    private fun toResultView(task: AgentTaskDto): PcTaskResultView {
        var summary: String? = null
        var branch: String? = null
        var worktree: String? = task.worktreePath
        var diff: String? = null
        var stepsTaken: Int? = null
        var rawFallback: String? = null
        val raw = task.resultJson
        if (!raw.isNullOrBlank()) {
            runCatching {
                val root = json.parseToJsonElement(raw)
                if (root is JsonObject) {
                    summary = stringValue(root["summary"])
                        ?: stringValue(root["response"])
                        ?: stringValue(root["result"])
                    branch = stringValue(root["branch"])
                    worktree = stringValue(root["worktree"]) ?: worktree
                    diff = stringValue(root["diff"])
                    stepsTaken = primitiveValue(root["stepsTaken"])?.intOrNull
                    if (summary == null && branch == null && diff == null && stepsTaken == null)
                        rawFallback = json.encodeToString(JsonElement.serializer(), root)
                } else rawFallback = raw
            }.onFailure { rawFallback = raw }
        }
        return PcTaskResultView(
            taskId = task.id,
            role = task.role ?: "auto",
            goal = task.goal,
            status = task.status,
            stage = task.stage,
            verificationStatus = task.verificationStatus,
            summary = summary,
            branch = branch,
            worktree = worktree,
            diff = diff,
            stepsTaken = stepsTaken,
            rawFallback = rawFallback
        )
    }

    private fun stringValue(element: JsonElement?): String? = primitiveValue(element)?.contentOrNull
    private fun primitiveValue(element: JsonElement?): JsonPrimitive? = element as? JsonPrimitive
}