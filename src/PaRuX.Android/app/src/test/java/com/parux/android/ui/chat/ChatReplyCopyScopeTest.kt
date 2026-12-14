package com.parux.android.ui.chat

import org.junit.Assert.*
import org.junit.Test

class ChatReplyCopyScopeTest {
    private val reply = UiMessage(id = "receipt", role = "assistant", content = "  Exact reply\n")
    private val chat = UiConversation(id = "conversation", messages = listOf(reply))
    private val ordinary = ChatUiState(current = chat)
    private val route = Any()

    @Test
    fun ordinaryCopyWritesExactCurrentReplyAndRemainsAvailableOffline() {
        val writes = mutableListOf<String>()
        val online = checkNotNull(ChatReplyCopyScope.capture(ordinary, route, reply))
        val offline = checkNotNull(ChatReplyCopyScope.capture(ordinary, null, reply))
        assertTrue(online.copyIfCurrent(ordinary, route) { writes += it })
        assertTrue(offline.copyIfCurrent(ordinary, null) { writes += it })
        assertEquals(listOf(reply.content, reply.content), writes)
    }

    @Test
    fun privateReplyNeverOffersExplicitCopyIncludingContradictoryVisitMarker() {
        val privateChat = ChatUiState(current = chat, incognito = true)
        assertNull(ChatReplyCopyScope.capture(privateChat, route, reply))
        assertNull(ChatReplyCopyScope.capture(privateChat.copy(sharedRoutingVisit = Any()), route, reply))
    }

    @Test
    fun enteringPrivateAndReturningToOrdinaryDoesNotReviveAnOldClick() {
        val scope = checkNotNull(ChatReplyCopyScope.capture(ordinary, route, reply))
        val privateChat = ordinary.copy(incognito = true, sharedRoutingVisit = null)
        val ordinaryAgain = privateChat.copy(incognito = false, sharedRoutingVisit = Any())
        assertFalse(scope.copyIfCurrent(privateChat, route) { fail("Unexpected export during private mode") })
        assertFalse(scope.copyIfCurrent(ordinaryAgain, route) { fail("Unexpected export after return") })
        val current = checkNotNull(ChatReplyCopyScope.capture(ordinaryAgain, route, reply))
        assertTrue(current.copyIfCurrent(ordinaryAgain, route) { assertEquals(reply.content, it) })
    }

    @Test
    fun changedRouteChatAndSameIdReplacementDoNotCopyRetiredReply() {
        val scope = checkNotNull(ChatReplyCopyScope.capture(ordinary, route, reply))
        assertFalse(scope.copyIfCurrent(ordinary, Any()) { fail("Unexpected export to replaced route") })
        assertFalse(scope.copyIfCurrent(ordinary.copy(current = chat.copy(id = "different")), route) { fail("Wrong chat") })
        val replacement = reply.copy(content = "Another reply")
        val edited = ordinary.copy(current = chat.copy(messages = listOf(replacement)))
        assertFalse(scope.copyIfCurrent(edited, route) { fail("Retired reply copied") })
    }

    @Test
    fun userStreamingAndBlankMessagesKeepExistingCopyAvailability() {
        assertNull(ChatReplyCopyScope.capture(ordinary, route, reply.copy(role = "user")))
        assertNull(ChatReplyCopyScope.capture(ordinary, route, reply.copy(isStreaming = true)))
        assertNull(ChatReplyCopyScope.capture(ordinary, route, reply.copy(content = " ")))
    }
}
