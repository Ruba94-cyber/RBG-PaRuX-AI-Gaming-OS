package com.parux.android.ui.goals

import com.parux.android.core.network.GoalModeTaskResponseDto
import com.parux.android.core.network.GoalSpecificationVersionDto
import com.parux.android.core.network.GoalTaskBindingDto
import com.parux.android.core.network.GoalTaskDetailDto
import com.parux.android.core.network.GoalVerificationRecordDto
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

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

    fun isCanonicalTaskId(id: String): Boolean =
        id.length == 32 && id.all { it in '0'..'9' || it in 'a'..'f' } && id.any { it != '0' }

    /** Check the exact existing binding and version, without constructing a submission receipt. */
    fun confirmsReopenedDetail(taskId: String, detail: GoalTaskDetailDto): Boolean {
        val spec = detail.specification
        return isCanonicalTaskId(taskId) && isCanonicalTaskId(spec.goalId) && spec.version >= 1 &&
            validDigest(spec.contentSha256) && (if (spec.version == 1) spec.previousContentSha256 == null
                else spec.previousContentSha256?.let(::validDigest) == true) &&
            spec.goal.isNotBlank() && spec.goal.length <= 16_000 && spec.acceptanceCriteria.size in 1..64 &&
            spec.acceptanceCriteria.map { it.id }.toSet().size == spec.acceptanceCriteria.size &&
            spec.acceptanceCriteria.withIndex().all { (index, item) ->
                validId(item.id) && item.text.isNotBlank() && item.text.length <= 2_000 && item.order == index + 1
            } && detail.binding.matches(taskId, spec)
    }

    data class ReopenedReview(val detail: GoalTaskDetailDto, val records: List<GoalVerificationRecordDto>)

    suspend fun reviewExistingTask(
        taskId: String,
        stillCurrent: () -> Boolean,
        getDetail: suspend (String) -> GoalTaskDetailDto,
        getRecords: suspend (String) -> List<GoalVerificationRecordDto>,
    ): ReopenedReview? {
        if (!isCanonicalTaskId(taskId) || !stillCurrent()) return null
        currentCoroutineContext().ensureActive()
        val detail = getDetail(taskId)
        currentCoroutineContext().ensureActive()
        if (!stillCurrent()) return null
        check(confirmsReopenedDetail(taskId, detail))
        if (!stillCurrent()) return null
        val records = getRecords(taskId)
        currentCoroutineContext().ensureActive()
        if (!stillCurrent()) return null
        check(confirmsVerification(taskId, detail.binding, records))
        return if (stillCurrent()) ReopenedReview(detail, records) else null
    }

    fun confirmsDetail(taskId: String, binding: GoalTaskBindingDto, spec: GoalSpecificationVersionDto,
                       detail: GoalTaskDetailDto): Boolean =
        detail.specification == spec && detail.binding.matches(taskId, spec) && binding.matches(taskId, spec)

    fun confirmsVerification(receipt: GoalModeTaskResponseDto, records: List<GoalVerificationRecordDto>): Boolean =
        confirmsVerification(receipt.task.id, receipt.binding, records)

    fun confirmsVerification(taskId: String, binding: GoalTaskBindingDto, records: List<GoalVerificationRecordDto>): Boolean =
        records.map { it.id }.distinct().size == records.size && records.all {
            validId(it.id) && it.taskId == taskId && it.goalId == binding.goalId &&
                it.goalVersion == binding.goalVersion && it.contentSha256 == binding.contentSha256
        }

    private fun GoalTaskBindingDto.matches(expectedTaskId: String, spec: GoalSpecificationVersionDto): Boolean =
        validId(expectedTaskId) && taskId == expectedTaskId && goalId == spec.goalId &&
            goalVersion == spec.version && contentSha256 == spec.contentSha256

    private fun validId(value: String) = value.length in 1..128 && value.none { it.isWhitespace() || it.isISOControl() }
    private fun validDigest(value: String) = value.length == 64 && value.all { it in '0'..'9' || it in 'a'..'f' }
}
