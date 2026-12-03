package com.parux.android.ui.chat

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class InterruptedChatTurnTest {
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
