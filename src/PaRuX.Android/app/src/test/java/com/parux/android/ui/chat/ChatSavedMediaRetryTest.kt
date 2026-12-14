package com.parux.android.ui.chat

import org.junit.Assert.*
import org.junit.Test

class ChatSavedMediaRetryTest {
    private val first = "a".repeat(32)
    private val second = "b".repeat(32)
    private val client = Any()

    private fun saved(): ChatUiState {
        val chat = UiConversation(id = "saved")
        return ChatUiState(current = chat, mediaHistoryConversation = chat.id, mediaHistoryReferences = listOf(first, second))
    }

    @Test
    fun onlyTheReviewedSavedJobCanBeRetried() {
        val state = saved()
        assertNull(ChatSavedMediaRetry.capture(state, state.current.id, second, client))
        assertNull(ChatSavedMediaRetry.capture(state, "different", first, client))
        assertNull(ChatSavedMediaRetry.capture(state, state.current.id, "invalid", client))
        val retry = ChatSavedMediaRetry.capture(state, state.current.id, first, client)!!
        assertEquals(first, retry.jobIfCurrent(state, client))
        assertNull(retry.jobIfCurrent(state.copy(mediaHistoryIndex = 1), client))
        assertNull(retry.jobIfCurrent(state.copy(mediaHistoryReferences = state.mediaHistoryReferences.toList()), client))
    }

    @Test
    fun equalChatDataReopenedVisitOrReplacementPairDoNotReauthorizeRetry() {
        val state = saved()
        val retry = ChatSavedMediaRetry.capture(state, state.current.id, first, client)!!
        assertNull(retry.jobIfCurrent(state.copy(current = state.current.copy()), client))
        assertNull(retry.jobIfCurrent(state.copy(sharedRoutingVisit = Any()), client))
        assertNull(retry.jobIfCurrent(state.copy(incognito = true), client))
        assertNull(retry.jobIfCurrent(state.copy(mediaSubmitting = true), client))
        assertNull(retry.jobIfCurrent(state, Any()))
        assertNull(retry.jobIfCurrent(state, null))
    }

    @Test
    fun singleItemHistoryCanRetryWithoutABrowseSibling() {
        val state = saved().copy(mediaHistoryReferences = listOf(first))
        val retry = ChatSavedMediaRetry.capture(state, state.current.id, first, client)
        assertEquals(first, retry?.jobIfCurrent(state, client))
    }
}
