package com.parux.android.ui.chat

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ChatMediaPolicyTest {
    @Test
    fun onlyConnectedIdleNonPrivateChatMaySubmit() {
        for (mask in 0 until 64) {
            val connected = mask and 1 != 0
            val incognito = mask and 2 != 0
            val gaming = mask and 4 != 0
            val streaming = mask and 8 != 0
            val voice = mask and 16 != 0
            val submitting = mask and 32 != 0
            if (mask == 1) assertTrue(ChatMediaPolicy.canSubmit(connected, incognito, gaming, streaming, voice, submitting))
            else assertFalse(ChatMediaPolicy.canSubmit(connected, incognito, gaming, streaming, voice, submitting))
        }
    }

    @Test
    fun draftRequiresExplicitSupportedTypeAndPrompt() {
        assertTrue(ChatMediaPolicy.validDraft("image", "mountain", null))
        assertTrue(ChatMediaPolicy.validDraft("video", "mountain", null))
        assertTrue(ChatMediaPolicy.validDraft("edit", "adjust colors", "base64"))
        assertFalse(ChatMediaPolicy.validDraft("custom", "mountain", null))
        assertFalse(ChatMediaPolicy.validDraft("image", "  ", null))
        assertFalse(ChatMediaPolicy.validDraft("edit", "adjust colors", null))
        assertFalse(ChatMediaPolicy.validDraft("edit", "adjust colors", " "))
        assertTrue(ChatMediaPolicy.validDraft("video", "x".repeat(32000), null))
        assertFalse(ChatMediaPolicy.validDraft("video", "x".repeat(32001), null))
    }
}
