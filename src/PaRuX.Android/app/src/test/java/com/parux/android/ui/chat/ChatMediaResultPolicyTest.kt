package com.parux.android.ui.chat

import org.junit.Assert.*
import org.junit.Test

class ChatMediaResultPolicyTest {
    private val id = "0123456789abcdef0123456789abcdef"

    @Test
    fun previewsRequireCompletedJobAndKnownMediaType() {
        for (status in listOf("queued", "running", "cancelling", "failed", "cancelled", "unknown"))
            assertNull(ChatMediaResultPolicy.previewKind(id, status, "image/png"))
        for (mime in listOf("image/png", "image/jpeg", "image/webp", "IMAGE/PNG"))
            assertEquals("image", ChatMediaResultPolicy.previewKind(id, "completed", mime))
        for (mime in listOf("video/mp4", "video/webm"))
            assertEquals("video", ChatMediaResultPolicy.previewKind(id, "completed", mime))
        for (mime in listOf(null, "text/html", "image/svg+xml", "application/octet-stream"))
            assertNull(ChatMediaResultPolicy.previewKind(id, "completed", mime))
    }

    @Test
    fun rejectsNonJobPathsBeforeConstructingMediaUrl() {
        for (invalid in listOf("", "../secret", "a/b", "http://host", "a".repeat(33), "z".repeat(32), "$id?token=secret")) {
            assertNull(ChatMediaResultPolicy.mediaUrl("https://pc", invalid))
            assertNull(ChatMediaResultPolicy.previewKind(invalid, "completed", "image/png"))
        }
        assertEquals("https://pc/api/v1/media/$id", ChatMediaResultPolicy.mediaUrl("https://pc/", id))
    }

    @Test
    fun restoresTheNewestValidatedReferenceOnly() {
        val older = "1023456789abcdef0123456789abcdef"
        assertEquals(id, ChatMediaResultPolicy.mostRecentReference(listOf(id, older)))
        assertNull(ChatMediaResultPolicy.mostRecentReference(emptyList()))
        assertNull(ChatMediaResultPolicy.mostRecentReference(listOf("0".repeat(32), id)))
        assertNull(ChatMediaResultPolicy.mostRecentReference(listOf("invalid-id", id)))
    }

    @Test
    fun browsableHistoryKeepsServerOrderRejectsMalformedIdsAndCapsTheList() {
        val history = (1..80).map { it.toString(16).padStart(32, '0') }
        assertEquals(history.take(64), ChatMediaResultPolicy.validatedReferences(history))
        assertEquals(listOf(history[0], history[1]),
            ChatMediaResultPolicy.validatedReferences(listOf(history[0], history[0], history[1])))
        assertEquals(emptyList<String>(), ChatMediaResultPolicy.validatedReferences(listOf(id, "invalid")))
    }

    @Test
    fun stopsPollingOnlyForKnownTerminalStatuses() {
        for (status in listOf("completed", "failed", "cancelled"))
            assertTrue(ChatMediaResultPolicy.isTerminal(status))
        for (status in listOf("queued", "running", "cancelling", "unknown"))
            assertFalse(ChatMediaResultPolicy.isTerminal(status))
    }
}
