package com.parux.android.ui.chat

import java.io.File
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

    @Test fun project_preflight_and_partial_failures_stay_visible_but_leave_only_confirmed_turns() {
        for (shown in listOf("Project context unavailable", "partial generated text")) {
            val failed = running().retainDisplayOnlyTurn("chat", false, "u1", "a1", shown, "localized failure")
            assertEquals(shown, failed.current.messages.last().content)
            assertTrue(failed.current.messages.last().isError)
            assertEquals("localized failure", failed.errorMessage)
            assertTrue(failed.current.messages.takeLast(2).all { it.sessionOnly })

            val next = failed.copy(
                current = failed.current.copy(messages = failed.current.messages + listOf(
                    UiMessage(id = "u2", role = "user", content = "next question"),
                    UiMessage(id = "a2", role = "assistant", content = "", isStreaming = true),
                )), isStreaming = true,
            ).confirmTextTurn("chat", false, "u2", "a2", "next good answer")
            val expected = listOf("confirmed", "confirmed answer", "next question", "next good answer")
            assertEquals(expected, next.current.toDoc().messages.map { it.content })
            assertEquals(expected, next.current.messagesForModel().map { it.content })
            assertFalse(next.isStreaming)
            assertEquals("next good answer", next.current.messages.last().content)
        }
    }

    @Test fun confirmation_cannot_change_an_already_settled_or_replaced_turn() {
        val active = running()
        assertSame(active, active.confirmTextTurn("other", false, "u1", "a1", "late"))
        assertSame(active, active.confirmTextTurn("chat", true, "u1", "a1", "late"))
        assertSame(active, active.confirmTextTurn("chat", false, "other", "a1", "late"))
        assertSame(active, active.confirmTextTurn("chat", false, "u1", "other", "late"))
        val stopped = active.retainDisplayOnlyTurn("chat", false, "u1", "a1", "partial", "local failure")
        assertSame(stopped, stopped.confirmTextTurn("chat", false, "u1", "a1", "late Done"))
        val done = active.confirmTextTurn("chat", false, "u1", "a1", "first Done")
        assertSame(done, done.confirmTextTurn("chat", false, "u1", "a1", "duplicate Done"))
    }

    @Test fun only_transport_done_can_publish_history_and_return_an_answer_to_voice() {
        val relative = "src/main/java/com/parux/android/ui/chat/ChatViewModel.kt"
        val file = listOf(File(relative), File("app", relative)).single { it.isFile }
        val source = file.readText()
        val turn = source.substringAfter("    private suspend fun runChatTurn(").substringBefore("    fun stopGeneration()")
        val done = turn.substringAfter("ChatStreamEvent.Done ->").substringBefore("ChatStreamEvent.Interrupted,")
        assertTrue(done.contains("after === before"))
        assertTrue(done.contains("currentPairedRoutingClient() !== client"))
        assertTrue(done.contains("persistConfirmedTextTurn("))
        assertTrue(done.contains("confirmedAnswer = answer"))
        assertEquals(1, Regex("persistConfirmedTextTurn\\(").findAll(turn).count())
        assertEquals(1, Regex("confirmedAnswer = answer").findAll(turn).count())
        assertTrue(turn.contains("return confirmedAnswer"))
        val preflight = turn.substringAfter("R.string.chatvm_project_ctx").substringBefore("val projectContext")
        val rejected = turn.substringAfter("is ChatStreamEvent.Error ->").substringBefore("return confirmedAnswer")
        val collectorFailure = turn.substringAfterLast("catch (e: Exception)")
        for (failure in listOf(preflight, rejected, collectorFailure)) assertTrue(failure.contains("keepUnconfirmedTurn("))
        assertTrue(turn.contains("if (!stillOwnsVisibleTurn()) return"))
        assertTrue(turn.contains("showError = false"))
        assertTrue(turn.contains("if (!settled && !retireUnsentRegeneration()) keepUnconfirmedTurn("))
        val voice = source.substringAfter("    internal fun startVoiceMode(permissionIntent: ChatVoicePermissionIntent)").substringBefore("    fun interruptVoicePlayback()")
        assertTrue(voice.contains("expectedClient = client"))
        assertTrue(voice.substringAfter("val answer = runChatTurn(").substringBefore("SpeechStreamClient(")
            .contains("if (!isCurrent()) break"))
        assertTrue(voice.contains("expectedVoiceVisit = visit"))
        assertTrue(voice.contains("container.enqueueForCurrentClient(client)"))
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
