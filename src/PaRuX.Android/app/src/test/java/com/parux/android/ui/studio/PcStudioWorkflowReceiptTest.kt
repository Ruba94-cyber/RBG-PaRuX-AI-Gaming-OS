package com.parux.android.ui.studio

import com.parux.android.core.network.AgentTaskDto
import com.parux.android.core.network.WorkflowDto
import com.parux.android.core.network.WorkflowRunResult
import com.parux.android.core.network.WorkflowStepTemplate
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class PcStudioWorkflowReceiptTest {
    private val client = Any()
    private val epoch = Any()
    private val first = "b".repeat(32)
    private val second = "c".repeat(32)
    private val graph = WorkflowDto(
        id = "a".repeat(32), name = "Fixture", versionNumber = 2,
        steps = listOf(WorkflowStepTemplate(goal = "Plan"), WorkflowStepTemplate(goal = "Write", dependsOnStepIndexes = listOf(0)))
    )
    private val review = PcStudioWorkflowReview(client, epoch, graph)

    @Test
    fun review_is_exact_to_active_client_epoch_and_saved_version() {
        assertTrue(review.belongsTo(client, epoch))
        assertFalse(review.belongsTo(Any(), epoch))
        assertFalse(review.belongsTo(client, Any()))
        assertTrue(review.matchesSavedVersion(listOf(graph.copy())))
        assertFalse(review.matchesSavedVersion(listOf(graph.copy(versionNumber = 3))))
        assertFalse(review.matchesSavedVersion(listOf(graph.copy(steps = graph.steps.reversed()))))
        assertFalse(review.matchesSavedVersion(listOf(graph, graph.copy())))
    }

    @Test
    fun a_review_can_claim_only_one_invocation_and_never_for_a_repairing_or_changed_snapshot() {
        assertFalse(review.claimSubmission(Any(), epoch, listOf(graph)))
        assertFalse(review.claimSubmission(client, Any(), listOf(graph)))
        assertFalse(review.claimSubmission(client, epoch, listOf(graph.copy(name = "Changed"))))
        assertTrue(review.claimSubmission(client, epoch, listOf(graph.copy())))
        assertFalse(review.claimSubmission(client, epoch, listOf(graph.copy())))
    }

    @Test
    fun original_mutable_step_edges_do_not_change_the_captured_review() {
        val mutable = mutableListOf(0)
        val original = graph.copy(steps = listOf(graph.steps.first(), graph.steps.last().copy(dependsOnStepIndexes = mutable)))
        val captured = PcStudioWorkflowReview(client, epoch, original)
        mutable.clear()
        assertEquals(listOf(0), captured.workflow.steps.last().dependsOnStepIndexes)
        assertFalse(captured.matchesSavedVersion(listOf(original)))
    }

    @Test
    fun receipt_requires_the_exact_version_ordered_count_and_distinct_canonical_ids() {
        val valid = WorkflowRunResult(graph.id, listOf(first, second))
        assertEquals(2, review.confirm(valid)?.versionNumber)
        for (invalid in listOf(valid.copy(workflowId = "d".repeat(32)), valid.copy(createdTaskIds = listOf(first)),
            valid.copy(createdTaskIds = listOf(first, first)), valid.copy(createdTaskIds = listOf(first, second.uppercase())),
            valid.copy(createdTaskIds = listOf("0".repeat(32), second)))) {
            assertNull(review.confirm(invalid))
        }
    }

    @Test
    fun receipt_order_does_not_follow_task_sort_or_mutated_transport_list() {
        val transport = mutableListOf(first, second)
        val confirmed = checkNotNull(review.confirm(WorkflowRunResult(graph.id, transport)))
        transport.reverse()
        val descendingTaskSnapshot = listOf(
            AgentTaskDto(id = second, status = "waiting"),
            AgentTaskDto(id = "d".repeat(32), status = "running"),
            AgentTaskDto(id = first, status = "completed")
        )
        assertEquals(listOf("completed", "waiting"), confirmed.observations(descendingTaskSnapshot))
    }

    @Test
    fun unknown_missing_or_duplicated_observations_do_not_imply_running_or_queued() {
        val confirmed = checkNotNull(review.confirm(WorkflowRunResult(graph.id, listOf(first, second))))
        assertEquals(listOf(null, null), confirmed.observations(emptyList()))
        assertEquals(listOf(null, null), confirmed.observations(listOf(
            AgentTaskDto(id = first, status = "running"), AgentTaskDto(id = first, status = "queued"),
            AgentTaskDto(id = second, status = "unknown-code")
        )))
        assertEquals(listOf(null, "blocked"), confirmed.observations(listOf(AgentTaskDto(id = second, status = "blocked"))))
    }

    @Test
    fun exactRefreshFailureHidesStaleStepsWithoutErasingConfirmedQueue() {
        val ids = listOf("a".repeat(32))
        val receipt = PcStudioConfirmedWorkflow("Review", 1, ids)
        val rows = listOf(AgentTaskDto(id = ids.single(), status = "running"))
        val awaiting = PcStudioWorkflowReadback(receipt, PcStudioWorkflowObservation.Awaiting)
        val first = awaiting.afterRefresh(receipt, PcStudioWorkflowRefresh.Observed)
        assertEquals(listOf("running"), first.steps(rows))

        val stale = first.afterRefresh(receipt, PcStudioWorkflowRefresh.Unavailable)
        assertTrue(stale.receipt === receipt)
        assertEquals(PcStudioWorkflowObservation.Unavailable, stale.observation)
        assertEquals(listOf<String?>(null), stale.steps(rows))
        assertEquals(listOf("completed"), stale.afterRefresh(receipt, PcStudioWorkflowRefresh.Observed)
            .steps(listOf(rows.single().copy(status = "completed"))))
        assertEquals(null, stale.afterRefresh(receipt, PcStudioWorkflowRefresh.AccessDenied).receipt)
    }

    @Test
    fun lateSuccessOrFailureCannotChangeAReplacementReceiptEvenWithIdenticalFields() {
        val ids = listOf("a".repeat(32))
        val retired = PcStudioConfirmedWorkflow("Review", 1, ids)
        val replacement = PcStudioConfirmedWorkflow("Review", 1, ids)
        val current = PcStudioWorkflowReadback(replacement, PcStudioWorkflowObservation.Awaiting)
        for (result in PcStudioWorkflowRefresh.entries) {
            assertTrue(current === current.afterRefresh(retired, result))
            assertTrue(current === current.afterRefresh(null, result))
        }
    }

    @Test
    fun labelsComeOnlyFromTheReviewedStepsInConfirmationOrder() {
        val steps = mutableListOf(WorkflowStepTemplate(name = "Research sources", goal = "private goal text"),
            WorkflowStepTemplate(name = "Draft findings", goal = "private goal text"))
        val reviewed = PcStudioWorkflowReview(client, epoch, graph.copy(steps = steps))
        steps.reverse()
        val finished = checkNotNull(reviewed.confirm(WorkflowRunResult(graph.id, listOf(first, second))))
        val observations = finished.observations(listOf(
            AgentTaskDto(id = second, status = "blocked", goal = "dynamic task input"),
            AgentTaskDto(id = first, status = "completed", goal = "dynamic task input")))
        assertEquals(listOf("Research sources" to "completed", "Draft findings" to "blocked"),
            observations.mapIndexed { index, status -> finished.stepLabel(index) to status })
        assertNull(finished.stepLabel(2))
    }

    @Test
    fun missingOrNonLiteralNamesDoNotFallBackToPrivateGoalAndLongNamesStayBounded() {
        val steps = listOf(WorkflowStepTemplate(name = " ", goal = "private goal text"),
            WorkflowStepTemplate(name = "Line 1\nLine 2", goal = "private goal text"),
            WorkflowStepTemplate(name = "Header\u202e"),
            WorkflowStepTemplate(name = "x".repeat(79) + "📄" + "more"))
        val reviewed = PcStudioWorkflowReview(client, epoch, graph.copy(steps = steps))
        val finished = checkNotNull(reviewed.confirm(WorkflowRunResult(graph.id, listOf(first, second, "d".repeat(32), "e".repeat(32)))))
        for (index in 0..2) assertNull(finished.stepLabel(index))
        assertEquals("x".repeat(79) + "…", finished.stepLabel(3))
    }

    @Test
    fun current_phone_run_reviews_only_exact_direct_ordinals_and_current_status() {
        val third = "d".repeat(32)
        val steps = graph.steps + WorkflowStepTemplate(goal = "never render this body", dependsOnStepIndexes = listOf(1, 0))
        val receipt = checkNotNull(PcStudioWorkflowReview(client, epoch, graph.copy(steps = steps))
            .confirm(WorkflowRunResult(graph.id, listOf(first, second, third))))
        val ticket = PcStudioPrerequisiteReview(receipt, epoch, 2)
        val snapshot = PcStudioWorkflowReadback(receipt, PcStudioWorkflowObservation.Observed)
        val tasks = listOf(
            AgentTaskDto(id = third, status = "waiting", dependsOnTaskIds = listOf(second, first)),
            AgentTaskDto(id = first, status = "completed", worktreePath = "unrelated path"),
            AgentTaskDto(id = second, status = "blocked", goal = "do not show this body"),
            AgentTaskDto(id = "e".repeat(32), status = "failed", error = "unrelated task"))
        val order = listOf(PcStudioPrerequisite(2, "blocked"), PcStudioPrerequisite(1, "completed"))
        assertTrue(receipt.hasPrerequisites(2))
        assertFalse(receipt.hasPrerequisites(0))
        assertEquals(order, snapshot.prerequisites(ticket, epoch, tasks))
        assertEquals(order, snapshot.prerequisites(ticket, epoch, tasks.reversed()))
        assertNull(snapshot.prerequisites(ticket, Any(), tasks))
        assertNull(snapshot.prerequisites(ticket.copy(step = 0), epoch, tasks))
        assertNull(snapshot.prerequisites(ticket.copy(step = 3), epoch, tasks))
        assertNull(snapshot.copy(observation = PcStudioWorkflowObservation.Unavailable).prerequisites(ticket, epoch, tasks))
        assertNull(snapshot.copy(observation = PcStudioWorkflowObservation.Awaiting).prerequisites(ticket, epoch, tasks))
        assertNull(snapshot.copy(receipt = null).prerequisites(ticket, epoch, tasks))
    }

    @Test
    fun dependency_review_requires_the_exact_observed_target_and_every_unique_prerequisite() {
        val confirmed = checkNotNull(review.confirm(WorkflowRunResult(graph.id, listOf(first, second))))
        val snapshot = PcStudioWorkflowReadback(confirmed, PcStudioWorkflowObservation.Observed)
        val ticket = PcStudioPrerequisiteReview(confirmed, epoch, 1)
        val target = AgentTaskDto(id = second, status = "waiting", dependsOnTaskIds = listOf(first))
        val prerequisite = AgentTaskDto(id = first, status = "running")
        assertEquals(listOf(PcStudioPrerequisite(1, "running")), snapshot.prerequisites(ticket, epoch, listOf(target, prerequisite)))
        for (invalid in listOf(
            listOf(target), listOf(prerequisite), listOf(target, prerequisite, target),
            listOf(target, prerequisite, prerequisite), listOf(target, prerequisite.copy(status = "unknown")),
            listOf(target.copy(dependsOnTaskIds = emptyList()), prerequisite),
            listOf(target.copy(dependsOnTaskIds = listOf(first, first)), prerequisite),
            listOf(target.copy(dependsOnTaskIds = listOf(second)), prerequisite),
            listOf(target.copy(status = "unknown"), prerequisite)))
            assertNull(snapshot.prerequisites(ticket, epoch, invalid))
        assertNull(snapshot.afterRefresh(confirmed, PcStudioWorkflowRefresh.AccessDenied)
            .prerequisites(ticket, epoch, listOf(target, prerequisite)))
        val successor = checkNotNull(review.confirm(WorkflowRunResult(graph.id, listOf(first, second))))
        assertNull(snapshot.copy(receipt = successor).prerequisites(ticket, epoch, listOf(target, prerequisite)))
    }

    @Test
    fun unclear_saved_graph_is_never_an_actionable_prerequisite_view() {
        for (inputs in listOf(listOf(0, 0), listOf(-1), listOf(1), listOf(99))) {
            val invalid = graph.copy(steps = listOf(graph.steps[0], graph.steps[1].copy(dependsOnStepIndexes = inputs)))
            val receipt = checkNotNull(PcStudioWorkflowReview(client, epoch, invalid)
                .confirm(WorkflowRunResult(graph.id, listOf(first, second))))
            assertFalse(receipt.hasPrerequisites(1))
        }
        val originalInputs = mutableListOf(0)
        val mutable = graph.copy(steps = listOf(graph.steps[0], graph.steps[1].copy(dependsOnStepIndexes = originalInputs)))
        val frozen = PcStudioWorkflowReview(client, epoch, mutable)
        originalInputs.clear()
        val receipt = checkNotNull(frozen.confirm(WorkflowRunResult(graph.id, listOf(first, second))))
        assertTrue(receipt.hasPrerequisites(1))
    }


    @Test
    fun receipt_projection_keeps_only_exact_status_and_owned_dependency_ids() {
        val receipt = review.confirm(WorkflowRunResult(workflowId = graph.id, createdTaskIds = listOf(first, second)))!!
        val source = mutableListOf(first)
        val rows = receipt.projectTaskRows(listOf(
            AgentTaskDto(id = first, goal = "do not retain", status = "completed", resultJson = "not in the receipt"),
            AgentTaskDto(id = second, status = "queued", dependsOnTaskIds = source),
            AgentTaskDto(id = "d".repeat(32), status = "running")))
        source.clear()
        assertEquals(listOf(AgentTaskDto(id = first, status = "completed"),
            AgentTaskDto(id = second, status = "queued", dependsOnTaskIds = listOf(first))), rows)
        assertEquals(listOf(PcStudioPrerequisite(1, "completed")), receipt.observedPrerequisites(1, rows))
    }

    @Test
    fun receipt_projection_withholds_duplicates_and_does_not_shorten_a_foreign_graph() {
        val receipt = review.confirm(WorkflowRunResult(workflowId = graph.id, createdTaskIds = listOf(first, second)))!!
        val exact = AgentTaskDto(id = first, status = "completed")
        val rows = receipt.projectTaskRows(listOf(exact, exact,
            AgentTaskDto(id = second, status = "queued", dependsOnTaskIds = listOf(first, "d".repeat(32)))))
        assertEquals(listOf(null, "queued"), receipt.observations(rows))
        assertNull(receipt.observedPrerequisites(1, rows))
        assertNull(receipt.observedPrerequisites(1, receipt.projectTaskRows(listOf(exact,
            AgentTaskDto(id = second, status = "queued", dependsOnTaskIds = List(65) { first })))))
    }
}
