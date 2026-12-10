package com.parux.android.ui.goals

import com.parux.android.core.network.GoalAcceptanceCriterionDto
import com.parux.android.core.network.GoalAcceptanceCriterionVerificationDto
import com.parux.android.core.network.GoalSpecificationVersionDto
import com.parux.android.core.network.GoalVerificationRecordDto
import kotlinx.serialization.json.Json
import org.junit.Assert.*
import org.junit.Test

class GoalCriterionReviewTest {
    private val first = GoalAcceptanceCriterionDto("exact", "Check the total", true, 1)
    private val second = GoalAcceptanceCriterionDto("optional", "Include a caption", false, 2)
    private val specification = GoalSpecificationVersionDto(goalId = "goal", version = 2,
        contentSha256 = "b".repeat(64), acceptanceCriteria = listOf(first, second))
    private val firstEvidence = GoalAcceptanceCriterionVerificationDto("exact", true, "Total is 12")
    private val secondEvidence = GoalAcceptanceCriterionVerificationDto("optional", false, "No caption")
    private val record = GoalVerificationRecordDto(taskId = "task", goalId = "goal", goalVersion = 2,
        contentSha256 = specification.contentSha256, verificationPass = 1, allRequiredSatisfied = true,
        criteria = listOf(secondEvidence, firstEvidence))

    @Test fun reordered_evidence_still_matches_original_criterion_ids_in_specification_order() {
        val result = reviewGoalCriteria("task", specification, record)
        assertEquals(GoalReviewSummary.Satisfied, result.summary)
        assertEquals(listOf(first, second), result.rows.map { it.criterion })
        assertEquals(listOf("Total is 12", "No caption"), result.rows.map { it.evidence })
        assertEquals(listOf(true, false), result.rows.map { it.satisfied })
    }

    @Test fun exact_failed_required_criterion_is_not_satisfied() {
        val failed = record.copy(allRequiredSatisfied = false, criteria = listOf(firstEvidence.copy(satisfied = false), secondEvidence))
        assertEquals(GoalReviewSummary.NotSatisfied, reviewGoalCriteria("task", specification, failed).summary)
    }

    @Test fun duplicate_missing_unknown_or_inconsistent_evidence_is_unconfirmed() {
        val cases = listOf(
            record.copy(criteria = listOf(firstEvidence, firstEvidence)),
            record.copy(criteria = listOf(firstEvidence)),
            record.copy(criteria = listOf(firstEvidence, secondEvidence.copy(criterionId = "not-requested"))),
            record.copy(criteria = listOf(firstEvidence, secondEvidence.copy(evidence = " "))),
            record.copy(allRequiredSatisfied = false),
        )
        for (invalid in cases) assertUnavailable(invalid)
    }

    @Test fun earlier_version_old_digest_and_different_task_cannot_supply_current_criterion_evidence() {
        assertUnavailable(record.copy(goalVersion = 1))
        assertUnavailable(record.copy(contentSha256 = "a".repeat(64)))
        assertUnavailable(record.copy(taskId = "other"))
    }

    @Test fun omitted_wire_booleans_remain_unknown_but_explicit_false_is_a_verdict() {
        val missing = """{"taskId":"task","goalId":"goal","goalVersion":2,
            "contentSha256":"${specification.contentSha256}","verificationPass":1,
            "criteria":[{"criterionId":"exact","evidence":"No total"},
                        {"criterionId":"optional","satisfied":false,"evidence":"No caption"}]}"""
        val noSummary = missing.replace("\"criterionId\":\"exact\"", "\"criterionId\":\"exact\",\"satisfied\":false")
        val noRow = missing.replace("\"verificationPass\":1", "\"verificationPass\":1,\"allRequiredSatisfied\":false")
        val explicit = noSummary.replace("\"verificationPass\":1", "\"verificationPass\":1,\"allRequiredSatisfied\":false")
        val decodedNoRow = Json.decodeFromString<GoalVerificationRecordDto>(noRow)
        val decodedNoSummary = Json.decodeFromString<GoalVerificationRecordDto>(noSummary)
        assertNull(decodedNoRow.criteria.first().satisfied)
        assertNull(decodedNoSummary.allRequiredSatisfied)
        assertUnavailable(decodedNoRow)
        assertUnavailable(decodedNoSummary)
        assertEquals(GoalReviewSummary.NotSatisfied,
            reviewGoalCriteria("task", specification, Json.decodeFromString<GoalVerificationRecordDto>(explicit)).summary)
    }

    @Test fun malformed_pass_or_equal_but_noncanonical_digest_is_not_evidence() {
        assertUnavailable(record.copy(verificationPass = 0))
        assertUnavailable(record.copy(verificationPass = 101))
        val badDigest = "B".repeat(64)
        val bad = reviewGoalCriteria("task", specification.copy(contentSha256 = badDigest), record.copy(contentSha256 = badDigest))
        assertEquals(GoalReviewSummary.Unavailable, bad.summary)
    }

    private fun assertUnavailable(input: GoalVerificationRecordDto) {
        val result = reviewGoalCriteria("task", specification, input)
        assertEquals(GoalReviewSummary.Unavailable, result.summary)
        assertEquals(listOf(first, second), result.rows.map { it.criterion })
        assertTrue(result.rows.all { it.satisfied == null && it.evidence == null })
    }
}
