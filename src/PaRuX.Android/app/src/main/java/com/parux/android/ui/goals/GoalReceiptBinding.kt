package com.parux.android.ui.goals

import com.parux.android.core.network.GoalModeTaskResponseDto
import com.parux.android.core.network.GoalSpecificationVersionDto
import com.parux.android.core.network.GoalTaskBindingDto
import com.parux.android.core.network.GoalTaskDetailDto
import com.parux.android.core.network.GoalVerificationRecordDto

/** Consistency checks on the already admitted paired response; not independent byte or peer proof. */
internal object GoalReceiptBinding {
    // The attempted POST may have committed; only a definite current access denial retires it as denied.
    fun isTaskAdmissionUnconfirmed(taskPostAttempted: Boolean, httpStatus: Int?): Boolean =
        taskPostAttempted && httpStatus != 401 && httpStatus != 403

    fun confirmsNewGoal(spec: GoalSpecificationVersionDto, goal: String, criteria: List<String>): Boolean =
        validId(spec.goalId) && spec.version == 1 && validDigest(spec.contentSha256) &&
            spec.previousContentSha256 == null && spec.goal == goal && criteria.isNotEmpty() &&
            spec.acceptanceCriteria.map { it.text } == criteria &&
            spec.acceptanceCriteria.withIndex().all { (index, item) -> item.order == index + 1 && item.required }

    fun confirmsQueuedTask(spec: GoalSpecificationVersionDto, receipt: GoalModeTaskResponseDto): Boolean =
        receipt.specification == spec && receipt.task.goal == spec.goal &&
            receipt.binding.matches(receipt.task.id, spec) && receipt.task.status == "queued"

    fun confirmsDetail(receipt: GoalModeTaskResponseDto, detail: GoalTaskDetailDto): Boolean =
        detail.specification == receipt.specification &&
            detail.binding.matches(receipt.task.id, receipt.specification)

    fun confirmsVerification(receipt: GoalModeTaskResponseDto, records: List<GoalVerificationRecordDto>): Boolean =
        records.all {
            validId(it.id) && it.taskId == receipt.task.id && it.goalId == receipt.binding.goalId &&
                it.goalVersion == receipt.binding.goalVersion && it.contentSha256 == receipt.binding.contentSha256
        }

    private fun GoalTaskBindingDto.matches(expectedTaskId: String, spec: GoalSpecificationVersionDto): Boolean =
        validId(expectedTaskId) && taskId == expectedTaskId && goalId == spec.goalId &&
            goalVersion == spec.version && contentSha256 == spec.contentSha256

    private fun validId(value: String) = value.length in 1..128 && value.none { it.isWhitespace() || it.isISOControl() }
    private fun validDigest(value: String) = value.length == 64 && value.all { it in '0'..'9' || it in 'a'..'f' }
}
