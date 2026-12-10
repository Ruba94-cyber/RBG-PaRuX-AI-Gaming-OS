package com.parux.android.ui.goals

import com.parux.android.core.network.GoalAcceptanceCriterionDto
import com.parux.android.core.network.GoalSpecificationVersionDto
import com.parux.android.core.network.GoalTaskBindingDto
import com.parux.android.core.network.GoalTaskDetailDto
import com.parux.android.core.network.GoalVerificationRecordDto
import kotlinx.coroutines.cancel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test

class GoalReopenReviewTest {
    private val id = "a1".repeat(16)
    private val goal = "b2".repeat(16)
    private val digest = "f".repeat(64)
    private val spec = GoalSpecificationVersionDto(goalId = goal, version = 1, goal = "Review agenda",
        acceptanceCriteria = listOf(GoalAcceptanceCriterionDto("AC-001", "Retain sources", order = 1)),
        contentSha256 = digest)
    private val binding = GoalTaskBindingDto(taskId = id, goalId = goal, goalVersion = 1, contentSha256 = digest)
    private val detail = GoalTaskDetailDto(binding, spec, taskStatus = "completed")
    private val record = GoalVerificationRecordDto(id = "record", taskId = id, goalId = goal,
        goalVersion = 1, contentSha256 = digest)

    @Test
    fun onlyAnExactCanonicalTaskIdReachesThePairedReader() = runBlocking {
        for (invalid in listOf("", id.take(10), "0".repeat(32), id.uppercase(), " " + id, "../$id", "%2F$id")) {
            assertFalse(GoalReceiptBinding.isCanonicalTaskId(invalid))
            assertNull(GoalReceiptBinding.reviewExistingTask(invalid, { true }, { error("GET dispatched") },
                { error("record GET dispatched") }))
        }
        assertTrue(GoalReceiptBinding.isCanonicalTaskId(id))
    }

    @Test
    fun matchingDetailAndRecordsComeFromTheOneExplicitId() = runBlocking {
        val reads = mutableListOf<String>()
        val reopened = GoalReceiptBinding.reviewExistingTask(id, { true },
            { reads.add(it); detail }, { reads.add(it); listOf(record) })
        assertEquals(listOf(id, id), reads)
        assertEquals(detail, reopened?.detail)
        assertEquals(listOf(record), reopened?.records)
    }

    @Test
    fun malformedDetailCannotAuthorizeTheFollowUpRecordRead() = runBlocking {
        for (mismatch in listOf(detail.copy(binding = binding.copy(taskId = "c".repeat(32))),
            detail.copy(binding = binding.copy(contentSha256 = "a".repeat(64))),
            detail.copy(specification = spec.copy(acceptanceCriteria = emptyList())),
            detail.copy(specification = spec.copy(previousContentSha256 = digest)),
            detail.copy(binding = binding.copy(goalVersion = 2)))) {
            try {
                GoalReceiptBinding.reviewExistingTask(id, { true }, { mismatch }, { error("record GET dispatched") })
                fail("unverified detail accepted")
            } catch (error: IllegalStateException) {
                assertFalse(error.message == "record GET dispatched")
            }
        }
    }

    @Test
    fun changedPairingBeforeOrDuringDetailNeverReadsVerification() = runBlocking {
        assertNull(GoalReceiptBinding.reviewExistingTask(id, { false }, { error("GET dispatched") },
            { error("record GET dispatched") }))
        var current = true
        assertNull(GoalReceiptBinding.reviewExistingTask(id, { current }, { current = false; detail },
            { error("record GET dispatched") }))
    }

    @Test
    fun changedPairingDuringSecondReadDiscardsTheEntireSelection() = runBlocking {
        var current = true
        assertNull(GoalReceiptBinding.reviewExistingTask(id, { current }, { detail },
            { current = false; listOf(record) }))
    }

    @Test
    fun cancellationDuringDetailDoesNotStartAnotherRead() = runBlocking {
        var recordReads = 0
        val read = launch {
            GoalReceiptBinding.reviewExistingTask(id, { true },
                { currentCoroutineContext().cancel(); detail }, { recordReads += 1; listOf(record) })
        }
        read.join()
        assertTrue(read.isCancelled)
        assertEquals(0, recordReads)
    }

    @Test
    fun wrongOrDuplicateRecordsNeverReplaceAnExistingSelection() = runBlocking {
        for (records in listOf(listOf(record.copy(taskId = "c".repeat(32))),
            listOf(record.copy(goalVersion = 2)), listOf(record, record))) {
            try {
                GoalReceiptBinding.reviewExistingTask(id, { true }, { detail }, { records })
                fail("unverified records accepted")
            } catch (_: IllegalStateException) { /* Expected consistency failure; no selection is returned. */ }
        }
    }
}
