package com.parux.android.ui.studio

import com.parux.android.core.network.AgentTaskDto
import com.parux.android.core.network.WorkflowDto
import com.parux.android.core.network.WorkflowRunResult
import java.util.Collections

internal class PcStudioWorkflowReview<Client : Any>(
    val client: Client,
    val epoch: Any,
    workflow: WorkflowDto,
) {
    private var submitted = false
    val workflow = workflow.copy(steps = Collections.unmodifiableList(workflow.steps.map { step ->
        step.copy(dependsOnStepIndexes = Collections.unmodifiableList(step.dependsOnStepIndexes.toList()))
    }))

    fun belongsTo(current: Client?, currentEpoch: Any): Boolean = client === current && epoch === currentEpoch

    fun matchesSavedVersion(current: List<WorkflowDto>): Boolean =
        isTaskId(workflow.id) && workflow.versionNumber > 0 && workflow.steps.size in 1..64 &&
            current.singleOrNull { it.id == workflow.id } == workflow

    // One UI review offers one legacy invocation. Failure does not permit silent replay.
    fun claimSubmission(current: Client?, currentEpoch: Any, saved: List<WorkflowDto>): Boolean {
        if (submitted || !belongsTo(current, currentEpoch) || !matchesSavedVersion(saved)) return false
        submitted = true
        return true
    }

    fun confirm(result: WorkflowRunResult): PcStudioConfirmedWorkflow? {
        if (result.workflowId != workflow.id || result.createdTaskIds.size != workflow.steps.size ||
            result.createdTaskIds.size !in 1..64 || !result.createdTaskIds.all(::isTaskId) ||
            result.createdTaskIds.distinct().size != result.createdTaskIds.size)
            return null
        return PcStudioConfirmedWorkflow(workflow.name, workflow.versionNumber,
            Collections.unmodifiableList(result.createdTaskIds.toList()),
            Collections.unmodifiableList(workflow.steps.map { reviewedStepLabel(it.name) }),
            canonicalPrerequisites())
    }

    private fun canonicalPrerequisites(): List<List<Int>>? {
        val frozen = workflow.steps.mapIndexed { index, step ->
            val inputs = step.dependsOnStepIndexes
            if (inputs.size > index || inputs.any { it !in 0 until index } || inputs.distinct().size != inputs.size)
                return null
            Collections.unmodifiableList(inputs.toList())
        }
        return Collections.unmodifiableList(frozen)
    }

    // A display label only. Never copy a step goal, substituted input or a later task payload.
    private fun reviewedStepLabel(name: String): String? {
        val label = name.trim().takeIf { it.isNotEmpty() } ?: return null
        if (label.any { it.isISOControl() || Character.getType(it) == Character.FORMAT.toInt() ||
                it == '\u2028' || it == '\u2029' }) return null
        val prefix = label.take(80).let { if (it.last().isHighSurrogate()) it.dropLast(1) else it }
        return if (prefix.length < label.length) prefix.trimEnd() + "…" else prefix
    }

    private fun isTaskId(value: String): Boolean =
        value.length == 32 && value.all { it in '0'..'9' || it in 'a'..'f' } && value.any { it != '0' }
}

/** In-memory confirmed queue order. Task IDs never become labels or persistent workflow state. */
class PcStudioConfirmedWorkflow internal constructor(
    val name: String,
    val versionNumber: Int,
    internal val orderedIds: List<String>,
    private val reviewedStepLabels: List<String?> = emptyList(),
    private val reviewedPrerequisites: List<List<Int>>? = null,
) {
    internal fun stepLabel(index: Int): String? = reviewedStepLabels.getOrNull(index)

    /** Receipt-only view: no remote goal, payload, result, path or log is retained here. */
    internal fun projectTaskRows(byPc: List<AgentTaskDto>): List<AgentTaskDto> {
        val expected = orderedIds.toSet()
        val rows = mutableMapOf<String, AgentTaskDto?>()
        for (task in byPc) {
            if (task.id !in expected) continue
            rows[task.id] = if (rows.containsKey(task.id) || task.status !in acceptedStatuses) null
                else AgentTaskDto(id = task.id, status = task.status,
                    dependsOnTaskIds = task.dependsOnTaskIds.takeIf { it.size <= 64 && it.all(expected::contains) }
                        ?.let { Collections.unmodifiableList(it.toList()) }.orEmpty())
        }
        return Collections.unmodifiableList(orderedIds.mapNotNull { rows[it] })
    }

    internal fun observations(byPc: List<AgentTaskDto>): List<String?> {
        val expected = orderedIds.toSet()
        val observed = mutableMapOf<String, String?>()
        for (task in byPc)
            if (task.id in expected) {
                observed[task.id] = if (observed.containsKey(task.id)) null
                else task.status.takeIf { it in acceptedStatuses }
            }
        return orderedIds.map { observed[it] }
    }

    internal fun hasPrerequisites(index: Int): Boolean = reviewedPrerequisites?.getOrNull(index)?.isNotEmpty() == true

    internal fun observedPrerequisites(index: Int, byPc: List<AgentTaskDto>): List<PcStudioPrerequisite>? {
        val targetId = orderedIds.getOrNull(index) ?: return null
        val expected = reviewedPrerequisites?.getOrNull(index)?.takeIf { it.isNotEmpty() } ?: return null
        val expectedIds = expected.map { orderedIds.getOrNull(it) ?: return null }
        val needed = expectedIds.toSet() + targetId
        val exact = mutableMapOf<String, AgentTaskDto>()
        for (row in byPc) {
            if (row.id !in needed) continue
            if (exact.put(row.id, row) != null) return null
        }
        val target = exact[targetId] ?: return null
        if (target.status !in acceptedStatuses || target.dependsOnTaskIds != expectedIds) return null
        return expected.mapIndexed { ordinal, predecessor ->
            val status = exact[expectedIds[ordinal]]?.status?.takeIf { it in acceptedStatuses } ?: return null
            PcStudioPrerequisite(predecessor + 1, status)
        }
    }

    private companion object {
        val acceptedStatuses = setOf("queued", "waiting", "running", "verifying", "blocked", "failed", "completed", "cancelled")
    }
}

/** Renderable local readback: ordinal and enumerated status only. */
internal data class PcStudioPrerequisite(val ordinal: Int, val status: String)
internal data class PcStudioPrerequisiteReview(val receipt: PcStudioConfirmedWorkflow, val epoch: Any, val step: Int) {
    fun belongsTo(current: PcStudioConfirmedWorkflow?, currentEpoch: Any) =
        receipt === current && epoch === currentEpoch
}

enum class PcStudioWorkflowObservation { Awaiting, Observed, Unavailable }

internal enum class PcStudioWorkflowRefresh { Observed, Unavailable, AccessDenied }

internal data class PcStudioWorkflowReadback(
    val receipt: PcStudioConfirmedWorkflow?,
    val observation: PcStudioWorkflowObservation,
) {
    fun afterRefresh(captured: PcStudioConfirmedWorkflow?, result: PcStudioWorkflowRefresh): PcStudioWorkflowReadback {
        if (captured == null || receipt !== captured) return this
        return when (result) {
            PcStudioWorkflowRefresh.Observed -> copy(observation = PcStudioWorkflowObservation.Observed)
            PcStudioWorkflowRefresh.Unavailable -> copy(observation = PcStudioWorkflowObservation.Unavailable)
            PcStudioWorkflowRefresh.AccessDenied -> PcStudioWorkflowReadback(null, PcStudioWorkflowObservation.Awaiting)
        }
    }

    fun prerequisites(review: PcStudioPrerequisiteReview, epoch: Any, tasks: List<AgentTaskDto>): List<PcStudioPrerequisite>? =
        if (observation == PcStudioWorkflowObservation.Observed && review.belongsTo(receipt, epoch))
            receipt?.observedPrerequisites(review.step, tasks)
        else null

    fun steps(tasks: List<AgentTaskDto>): List<String?> =
        receipt?.observations(if (observation == PcStudioWorkflowObservation.Observed) tasks else emptyList()).orEmpty()
}
