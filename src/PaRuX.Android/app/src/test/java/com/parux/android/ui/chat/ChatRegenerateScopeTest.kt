package com.parux.android.ui.chat

import org.junit.Assert.*
import org.junit.Test

class ChatRegenerateScopeTest {
    private val prompt = UiMessage(id = "user", role = "user", content = "  Original wording\n")
    private val reply = UiMessage(id = "reply", role = "assistant", content = "Original reply")
    private val chat = UiConversation(id = "origin", messages = listOf(prompt, reply))
    private val privateChat = ChatUiState(current = chat, incognito = true)
    private val pc = Any()

    @Test
    fun exactReplyCanRegenerateItsOriginalPromptInEitherLane() {
        for (isPrivate in listOf(false, true)) {
            val state = ChatUiState(current = chat, incognito = isPrivate)
            val scope = checkNotNull(ChatRegenerateScope.capture(state, pc, reply, ChatRegenerateVisit()))
            assertSame(prompt, scope.currentPrompt(state, pc))
            assertEquals("  Original wording\n", scope.currentPrompt(state, pc)?.content)
        }
    }

    @Test
    fun retiredChatTabNeverBorrowsAReopenedVisitEvenWithTheSameTranscript() {
        val old = ChatRegenerateVisit()
        val scope = checkNotNull(ChatRegenerateScope.capture(privateChat, pc, reply, old))
        old.retire()
        assertNull(scope.currentPrompt(privateChat, pc))
        assertFalse(scope.routeIsCurrent(true, pc))
        assertNotNull(ChatRegenerateScope.capture(privateChat, pc, reply, ChatRegenerateVisit()))
    }

    @Test
    fun replacementConversationPrivacyLaneAndPairedRouteRefuseTheOldExactReply() {
        val scope = checkNotNull(ChatRegenerateScope.capture(privateChat, pc, reply, ChatRegenerateVisit()))
        assertNull(scope.currentPrompt(privateChat.copy(current = chat.copy()), pc))
        assertNull(scope.currentPrompt(privateChat.copy(incognito = false), pc))
        assertNull(scope.currentPrompt(privateChat, Any()))
        assertFalse(scope.routeIsCurrent(true, Any()))
    }

    @Test
    fun onlyTheExactCompletedTailWithAdjacentUserPromptCanRegenerate() {
        val visit = ChatRegenerateVisit()
        assertNull(ChatRegenerateScope.capture(privateChat, pc, reply.copy(), visit))
        assertNull(ChatRegenerateScope.capture(privateChat.copy(current = chat.copy(messages = listOf(prompt, reply, prompt))), pc, reply, visit))
        assertNull(ChatRegenerateScope.capture(privateChat.copy(isMutatingHistory = true), pc, reply, visit))
        assertNull(ChatRegenerateScope.capture(privateChat, null, reply, visit))
    }

    @Test
    fun privateRetryNeverAdmitsAnImageButNormalExistingVisionRetryCan() {
        val withImage = privateChat.copy(current = chat.copy(messages = listOf(
            prompt.copy(imageAttachment = PendingImage("neutral.png", "image/png", "neutral")), reply)))
        assertNull(ChatRegenerateScope.capture(withImage, pc, reply, ChatRegenerateVisit()))
        val ordinary = withImage.copy(incognito = false)
        val scope = checkNotNull(ChatRegenerateScope.capture(ordinary, pc, reply, ChatRegenerateVisit()))
        assertNotNull(scope.currentPrompt(ordinary, pc)?.imageAttachment)
    }
}
