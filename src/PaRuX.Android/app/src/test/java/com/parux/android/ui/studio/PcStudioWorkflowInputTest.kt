package com.parux.android.ui.studio

import com.parux.android.core.network.WorkflowDto
import com.parux.android.core.network.WorkflowStepTemplate
import org.junit.Assert.*
import org.junit.Test

class PcStudioWorkflowInputTest {
    private val pc = Any()
    private val epoch = Any()
    private val graph = WorkflowDto(id = "a".repeat(32), name = "Fixture", versionNumber = 2,
        steps = listOf(WorkflowStepTemplate(goal = "Draft a neutral local summary")))
    private val review = PcStudioWorkflowReview(pc, epoch, graph)

    @Test
    fun draft_survives_composition_replacement_in_the_same_session_and_neither_old_dispose_nor_confirm_can_take_it() {
        val session = PcStudioWorkflowInputSession<Any>()
        val first = Any()
        val second = Any()
        session.open(review)
        assertTrue(session.attach(review, first))
        session.edit(review, first, "  unsent local input  ")
        session.detach(review, first)
        assertNull(session.consume(review, first))
        assertTrue(session.attach(review, second))
        session.detach(review, first)
        session.edit(review, first, "old callback")
        session.dismiss(review, first)
        assertSame(review, session.input.value?.review)
        assertEquals("  unsent local input  ", session.input.value?.text)
        assertEquals("unsent local input", session.consume(review, second))
        assertNull(session.consume(review, second))
        assertNull(session.input.value)
    }

    @Test
    fun new_session_or_review_never_inherits_input_even_for_the_same_saved_workflow() {
        val held = PcStudioWorkflowInputSession<Any>()
        val old = Any()
        held.open(review)
        assertTrue(held.attach(review, old))
        held.edit(review, old, "unsent")
        assertNull(PcStudioWorkflowInputSession<Any>().input.value)

        val replacement = PcStudioWorkflowReview(pc, epoch, graph)
        val new = Any()
        held.open(replacement)
        assertFalse(held.attach(review, old))
        assertTrue(held.attach(replacement, new))
        held.retire(review)
        assertEquals("", held.input.value?.text)
        held.dismiss(replacement, new)
        assertNull(held.input.value)
    }

    @Test
    fun input_uses_the_existing_server_limit_and_never_truncates_an_over_budget_paste() {
        val session = PcStudioWorkflowInputSession<Any>()
        val visit = Any()
        session.open(review)
        assertTrue(session.attach(review, visit))
        val exact = "a".repeat(64_000)
        session.edit(review, visit, exact)
        session.edit(review, visit, exact + "X")
        assertEquals(exact, session.input.value?.text)
        session.clear()
        assertNull(session.input.value)
        assertNull(session.consume(review, visit))
    }
}
