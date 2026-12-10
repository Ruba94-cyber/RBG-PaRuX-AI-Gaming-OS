package com.parux.android.ui.goals

import com.parux.android.core.network.GoalAcceptanceCriterionDto
import com.parux.android.core.network.GoalSpecificationVersionDto
import com.parux.android.core.network.GoalVerificationRecordDto

internal enum class GoalReviewSummary { Satisfied, NotSatisfied, Unavailable }

internal data class GoalCriterionReviewRow(
    val criterion: GoalAcceptanceCriterionDto,
    val satisfied: Boolean?,
    val evidence: String?,
)

internal data class GoalCriterionReview(
    val summary: GoalReviewSummary,
    val rows: List<GoalCriterionReviewRow>,
)

internal fun reviewGoalCriteria(
    taskId: String,
    specification: GoalSpecificationVersionDto,
    record: GoalVerificationRecordDto,
): GoalCriterionReview {
    val criteria = specification.acceptanceCriteria.sortedBy { it.order }
    fun unavailable() = GoalCriterionReview(GoalReviewSummary.Unavailable,
        criteria.map { GoalCriterionReviewRow(it, null, null) })

    if (taskId.isBlank() || specification.goalId.isBlank() || specification.version < 1 ||
        specification.contentSha256.length != 64 ||
        specification.contentSha256.any { it !in '0'..'9' && it !in 'a'..'f' } || criteria.isEmpty() ||
        record.verificationPass !in 1..100 || record.allRequiredSatisfied == null ||
        criteria.map { it.id }.toSet().size != criteria.size ||
        criteria.withIndex().any { (index, item) -> item.id.isBlank() || item.order != index + 1 } ||
        record.taskId != taskId || record.goalId != specification.goalId ||
        record.goalVersion != specification.version || record.contentSha256 != specification.contentSha256 ||
        record.criteria.size != criteria.size) return unavailable()

    val byId = record.criteria.associateBy { it.criterionId }
    if (byId.size != criteria.size || record.criteria.any { it.satisfied == null || it.evidence.isBlank() || it.evidence.length > 2000 })
        return unavailable()
    val rows = criteria.map { criterion ->
        val item = byId[criterion.id] ?: return unavailable()
        GoalCriterionReviewRow(criterion, item.satisfied, item.evidence)
    }
    val allRequiredSatisfied = rows.all { !it.criterion.required || it.satisfied == true }
    if (allRequiredSatisfied != record.allRequiredSatisfied) return unavailable()
    return GoalCriterionReview(
        if (allRequiredSatisfied) GoalReviewSummary.Satisfied else GoalReviewSummary.NotSatisfied, rows)
}
