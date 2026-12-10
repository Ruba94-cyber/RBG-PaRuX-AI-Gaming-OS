package com.parux.android.ui.goals

import com.parux.android.core.network.GoalAcceptanceCriterionDto
import com.parux.android.core.network.GoalModeTaskResponseDto
import com.parux.android.core.network.GoalSpecificationVersionDto
import com.parux.android.core.network.GoalTaskBindingDto
import com.parux.android.core.network.GoalTaskDetailDto
import com.parux.android.core.network.GoalVerificationRecordDto
import com.parux.android.core.network.MobileGoalTaskDto
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class GoalReceiptBindingTest {
    private val digest = "a".repeat(64)
    private val spec = GoalSpecificationVersionDto(goalId = "goal-1", version = 1, goal = "Review agenda",
        acceptanceCriteria = listOf(GoalAcceptanceCriterionDto("AC-001", "Retain sources", order = 1)),
        contentSha256 = digest)
    private val binding = GoalTaskBindingDto(taskId = "task-1", goalId = spec.goalId, goalVersion = 1, contentSha256 = digest)
    private val task = MobileGoalTaskDto(id = binding.taskId, goal = spec.goal, status = "queued")
    private val receipt = GoalModeTaskResponseDto(specification = spec, binding = binding, task = task)
    private val verification = GoalVerificationRecordDto(id = "record-1", taskId = binding.taskId,
        goalId = spec.goalId, goalVersion = 1, contentSha256 = digest)

    @Test
    fun onlyAnExactNewGoalReceiptMayAuthorizeTheFollowUpTaskRequest() {
        val criteria = listOf("Retain sources")
        assertTrue(GoalReceiptBinding.confirmsNewGoal(spec, spec.goal, criteria))
        for (different in listOf(GoalSpecificationVersionDto(), spec.copy(version = 2),
            spec.copy(contentSha256 = ""), spec.copy(previousContentSha256 = digest),
            spec.copy(goal = "Different agenda"), spec.copy(acceptanceCriteria = emptyList())))
            assertFalse(GoalReceiptBinding.confirmsNewGoal(different, spec.goal, criteria))
    }

    @Test
    fun queuedPresentationRequiresExactSpecTaskAndBinding() {
        assertTrue(GoalReceiptBinding.confirmsQueuedTask(spec, receipt))
        for (different in listOf(GoalModeTaskResponseDto(), receipt.copy(task = task.copy(id = "task-2")),
            receipt.copy(task = task.copy(status = "failed")), receipt.copy(task = task.copy(goal = "Other")),
            receipt.copy(binding = binding.copy(goalVersion = 2)),
            receipt.copy(specification = spec.copy(contentSha256 = "b".repeat(64)))))
            assertFalse(GoalReceiptBinding.confirmsQueuedTask(spec, different))
    }

    @Test
    fun lostOrUnusableTaskReceiptIsUnconfirmedOnlyAfterDispatchWasAttempted() {
        for (status in listOf(null, 408, 500)) {
            assertFalse(GoalReceiptBinding.isTaskAdmissionUnconfirmed(false, status))
            assertTrue(GoalReceiptBinding.isTaskAdmissionUnconfirmed(true, status))
        }
        assertFalse(GoalReceiptBinding.isTaskAdmissionUnconfirmed(true, 401))
        assertFalse(GoalReceiptBinding.isTaskAdmissionUnconfirmed(true, 403))
    }

    @Test
    fun mismatchedDetailAndMixedVerificationRecordsCannotReplaceCurrentReview() {
        val detail = GoalTaskDetailDto(binding = binding, specification = spec)
        assertTrue(GoalReceiptBinding.confirmsDetail(receipt, detail))
        assertFalse(GoalReceiptBinding.confirmsDetail(receipt, detail.copy(binding = binding.copy(taskId = "task-2"))))
        assertFalse(GoalReceiptBinding.confirmsDetail(receipt, detail.copy(specification = spec.copy(goalId = "goal-2"))))
        assertTrue(GoalReceiptBinding.confirmsVerification(receipt, emptyList()))
        assertTrue(GoalReceiptBinding.confirmsVerification(receipt, listOf(verification)))
        for (different in listOf(verification.copy(taskId = "task-2"), verification.copy(goalId = "goal-2"),
            verification.copy(goalVersion = 2), verification.copy(contentSha256 = "b".repeat(64))))
            assertFalse(GoalReceiptBinding.confirmsVerification(receipt, listOf(verification, different)))
    }
}
