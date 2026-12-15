package com.parux.android.ui.chat

import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ChatLiveVoiceVisitTest {
    private data class Client(val endpoint: String)
    private val first = Client("https://synthetic.invalid/")
    private val replacement = first.copy()
    private val chat = "fixture-chat"

    @Test
    fun onlySharedNonGamingAConversationCanCaptureVoice() {
        assertNull(ChatLiveVoiceVisit.capture<Client>(null, chat, false, false))
        assertNull(ChatLiveVoiceVisit.capture(first, "", false, false))
        assertNull(ChatLiveVoiceVisit.capture(first, chat, true, false))
        assertNull(ChatLiveVoiceVisit.capture(first, chat, false, true))
        assertNotNull(ChatLiveVoiceVisit.capture(first, chat, false, false))
    }

    @Test
    fun returningAudioOrTranscriptCannotUseReplacementOrRetiredPairing() {
        val visit = requireNotNull(ChatLiveVoiceVisit.capture(first, chat, false, false))
        assertTrue(visit.isCurrent(visit, first, chat, false, true, false))
        assertFalse(visit.isCurrent(visit, replacement, chat, false, true, false))
        assertFalse(visit.isCurrent(visit, null, chat, false, true, false))
        assertFalse(visit.isCurrent(visit, first, "different-chat", false, true, false))
        assertFalse(visit.isCurrent(visit, first, chat, true, true, false))
        assertFalse(visit.isCurrent(visit, first, chat, false, false, false))
        assertFalse(visit.isCurrent(visit, first, chat, false, true, true))
    }

    @Test
    fun aReopenedVoiceSessionCannotInheritOldErrorsOrCleanup() {
        val retired = requireNotNull(ChatLiveVoiceVisit.capture(first, chat, false, false))
        val active = requireNotNull(ChatLiveVoiceVisit.capture(first, chat, false, false))
        assertFalse(retired.isCurrent(null, first, chat, false, true, false))
        assertFalse(retired.isCurrent(active, first, chat, false, true, false))
        assertTrue(active.isCurrent(active, first, chat, false, true, false))
    }
}
