package com.parux.android.ui.chat

import org.junit.Assert.*
import org.junit.Test

class ChatSavedMediaSelectionTest {
    private val first = "a".repeat(32)
    private val second = "b".repeat(32)
    private val client = Any()

    private fun saved(): ChatUiState {
        val chat = UiConversation(id = "ordinary")
        return ChatUiState(current = chat, mediaHistoryConversation = chat.id,
            mediaHistoryReferences = listOf(first, second), mediaHistoryVisit = Any())
    }

    @Test
    fun onlyExactVisibleCursorCanMoveOnePosition() {
        val state = saved()
        val selection = ChatSavedMediaSelection.capture(state, client)!!
        assertEquals(first, selection.jobId)
        assertEquals(1, selection.nextIndex(state, client, 1))
        assertNull(selection.nextIndex(state, client, -1))
        assertNull(selection.nextIndex(state, client, 2))
        assertNull(selection.nextIndex(state.copy(mediaHistoryReferences = state.mediaHistoryReferences.toList()), client, 1))
        assertNull(selection.nextIndex(state.copy(mediaHistoryIndex = 1), client, 1))
        assertNull(selection.nextIndex(state.copy(mediaHistoryVisit = Any()), client, 1))
    }

    @Test
    fun identicalReopenedChatPrivateAndReplacementPeerDoNotRestoreMediaCursorAuthority() {
        val state = saved()
        val old = ChatSavedMediaSelection.capture(state, client)!!
        assertFalse(old.isCurrent(state.copy(attachmentComposerVisit = Any()), client))
        assertFalse(old.isCurrent(state.copy(sharedRoutingVisit = Any()), client))
        assertFalse(old.isCurrent(state.copy(incognito = true), client))
        assertFalse(old.isCurrent(state.copy(mediaSubmitting = true), client))
        assertFalse(old.isCurrent(state, Any()))
        assertFalse(old.isCurrent(state, null))
        assertTrue(old.isCurrent(state.copy(current = state.current.copy()), client))
    }

    @Test
    fun absentBindingAndInvalidDestinationAreUnavailable() {
        val state = saved()
        assertNull(ChatSavedMediaSelection.capture(state.copy(mediaHistoryVisit = null), client))
        assertNull(ChatSavedMediaSelection.capture(state.copy(mediaHistoryReferences = List(65) { first }), client))
        assertNull(ChatSavedMediaSelection.capture(state.copy(mediaHistoryReferences = listOf("invalid")), client))
        val badNeighbor = state.copy(mediaHistoryReferences = listOf(first, "invalid"))
        val selection = ChatSavedMediaSelection.capture(badNeighbor, client)!!
        assertNull(selection.nextIndex(badNeighbor, client, 1))
    }
}
