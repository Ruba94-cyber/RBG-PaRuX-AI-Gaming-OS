package com.parux.android.ui.chat

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

class InterruptedChatTurnTest {
    private fun running(incognito: Boolean = false): ChatUiState = ChatUiState(
        current = UiConversation(id = "chat", messages = listOf(
            UiMessage(id = "u0", role = "user", content = "confirmed"),
            UiMessage(id = "a0", role = "assistant", content = "confirmed answer"),
            UiMessage(id = "u1", role = "user", content = "stopped question"),
            UiMessage(id = "a1", role = "assistant", content = "", isStreaming = true),
        )), isStreaming = true, incognito = incognito,
    )

    @Test fun stopped_turn_remains_visible_but_only_confirmed_turns_reach_history_or_model() {
        for (partial in listOf("partial reply", "Cancelled")) {
            val state = running().retainDisplayOnlyTurn("chat", false, "u1", "a1", partial)
            assertFalse(state.isStreaming)
            assertNull(state.errorMessage)
            assertEquals(partial, state.current.messages.last().content)
            assertFalse(state.current.messages.last().isStreaming)
            assertFalse(state.current.messages.last().isError)
            assertTrue(state.current.messages.takeLast(2).all { it.sessionOnly })
            val next = state.current.copy(messages = state.current.messages + listOf(
                UiMessage(role = "user", content = "next"), UiMessage(role = "assistant", content = "next done"),
            ))
            val expected = listOf("confirmed", "confirmed answer", "next", "next done")
            assertEquals(expected, next.toDoc().messages.map { it.content })
            assertEquals(expected, next.messagesForModel().map { it.content })
        }
    }

    @Test fun stopped_turn_does_not_replace_a_successor_or_cross_privacy_mode() {
        val personal = running(incognito = true)
        assertSame(personal, personal.retainDisplayOnlyTurn("chat", false, "u1", "a1", "old"))
        assertSame(personal, personal.retainDisplayOnlyTurn("different", true, "u1", "a1", "old"))
        assertSame(personal, personal.retainDisplayOnlyTurn("chat", true, "u1", "stale", "old"))
        assertSame(personal, personal.retainDisplayOnlyTurn("chat", true, "stale", "a1", "old"))
        val stopped = personal.retainDisplayOnlyTurn("chat", true, "u1", "a1", "private draft")
        assertTrue(stopped.incognito)
        assertFalse(stopped.isStreaming)
        assertTrue(stopped.current.messages.takeLast(2).all { it.sessionOnly })
        assertSame(stopped, stopped.retainDisplayOnlyTurn("chat", true, "u1", "a1", "late"))
    }

    @Test fun interrupted_pair_stays_visible_but_later_save_and_model_input_exclude_it() {
        val turn = UiConversation(messages = listOf(
            UiMessage(id = "u1", role = "user", content = "prior"),
            UiMessage(id = "a1", role = "assistant", content = "accepted"),
            UiMessage(id = "u2", role = "user", content = "unconfirmed question"),
            UiMessage(id = "a2", role = "assistant", content = "", isStreaming = true),
        )).retainInterruptedTurn("u2", "a2", "partial answer")
        assertEquals(4, turn.messages.size)
        val shown = turn.messages.last()
        assertEquals("partial answer", shown.content)
        assertTrue(shown.isError)
        assertFalse(shown.isStreaming)
        assertTrue(turn.messages[2].sessionOnly)

        val nextUser = UiMessage(role = "user", content = "fresh question")
        val nextAnswer = UiMessage(role = "assistant", content = "fresh answer")
        val later = turn.copy(messages = turn.messages + nextUser + nextAnswer)
        val expected = listOf("prior", "accepted", "fresh question", "fresh answer")
        assertEquals(expected, later.toDoc().messages.map { it.content })
        assertEquals(expected, later.messagesForModel().map { it.content })
    }

    @Test fun unconfirmed_first_prompt_cannot_become_a_saved_title() {
        val first = UiConversation(messages = listOf(
            UiMessage(id = "u", role = "user", content = "unconfirmed prompt"),
            UiMessage(id = "a", role = "assistant", content = "", isStreaming = true),
        )).retainInterruptedTurn("u", "a", "interrupted")
        assertEquals("New chat", deriveTitle(first))
        assertTrue(first.toDoc().messages.isEmpty())
        val later = first.copy(messages = first.messages + UiMessage(role = "user", content = "confirmed prompt"))
        assertEquals("confirmed prompt", deriveTitle(later))
    }
}
