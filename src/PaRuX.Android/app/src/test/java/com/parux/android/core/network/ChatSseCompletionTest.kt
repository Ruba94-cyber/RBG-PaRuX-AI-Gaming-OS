package com.parux.android.core.network

import java.io.ByteArrayInputStream
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ChatSseCompletionTest {
    @Test fun only_explicit_terminal_completes_with_ordered_frames() {
        val payloads = mutableListOf<String>()
        val input = ": keepalive\r\ndata: {\"fixture\":\"first\"}\r\ndata: \r\ndata:{\"fixture\":\"second\"}\r\ndata: [DONE]\r\ndata: ignored"
        val completion = input.byteInputStream().use { source ->
            readChatSse(source, { false }) { payloads.add(it.getValue("fixture").jsonPrimitive.content) }
        }
        assertEquals(ChatSseCompletion.Done, completion)
        assertEquals(listOf("first", "second"), payloads)
    }

    @Test fun clean_eof_or_unterminated_terminal_is_interrupted_not_completed() {
        for (input in listOf("", "data: {\"fixture\":\"partial answer\"}\n", "data: [DONE]", "data: [DON")) {
            val completion = input.byteInputStream().use { source -> readChatSse(source, { false }) { true } }
            assertEquals(ChatSseCompletion.Interrupted, completion)
        }
    }

    @Test fun canceled_or_closed_consumer_cannot_receive_a_late_terminal() {
        var delivered = false
        val canceled = "data: [DONE]\n".byteInputStream().use { source ->
            readChatSse(source, { true }) { delivered = true; true }
        }
        assertEquals(ChatSseCompletion.ConsumerClosed, canceled)
        assertFalse(delivered)

        var attempted = 0
        val closed = "data: {}\ndata: {}\ndata: [DONE]\n".byteInputStream().use { source ->
            readChatSse(source, { false }) { ++attempted; false }
        }
        assertEquals(ChatSseCompletion.ConsumerClosed, closed)
        assertEquals(1, attempted)
    }

    @Test fun top_level_error_eclipses_done_and_raw_provider_detail_is_never_delivered() {
        val frames = mutableListOf<JsonObject>()
        val completion = (
            "data: {\"choices\":[{\"delta\":{\"content\":\"visible partial\"}}]}\n" +
            "data: {\"error\":{\"message\":\"private account detail\",\"type\":\"provider_error\"}}\n" +
            "data: [DONE]\n"
        ).byteInputStream().use { source -> readChatSse(source, { false }) { frames.add(it) } }
        assertEquals(ChatSseCompletion.Failed, completion)
        assertEquals(1, frames.size)
        assertFalse(frames.single().toString().contains("private account detail"))
    }

    @Test fun null_or_nested_error_values_in_an_ordinary_frame_do_not_fail_the_turn() {
        var received = 0
        val completion = (
            "data: {\"error\":null,\"choices\":[{\"delta\":{\"content\":\"error is a word\"}}]}\n" +
            "data: {\"metadata\":{\"error\":\"not a top-level provider failure\"}}\n" +
            "data: [DONE]\n"
        ).byteInputStream().use { source -> readChatSse(source, { false }) { ++received; true } }
        assertEquals(ChatSseCompletion.Done, completion)
        assertEquals(2, received)
    }

    @Test fun reader_stops_on_ordinary_oversized_line_before_consuming_remaining_wire() {
        val wire = (":" + "x".repeat(MAX_CHAT_SSE_LINE_CHARS + 32 * 1024) + "\ndata: [DONE]\n").toByteArray()
        val source = CountingInput(wire)
        val result = source.use { readChatSse(it, { false }) { error("Ordinary line must not produce an event") } }
        assertEquals(ChatSseCompletion.Failed, result)
        // InputStreamReader may prefetch its fixed-size decoding buffer, not the remaining line.
        assertTrue(source.bytesRead <= MAX_CHAT_SSE_LINE_CHARS + 8192)
        assertTrue(source.bytesRead < wire.size)
    }

    @Test fun exact_cap_allows_a_line_and_cancel_mid_line_does_not_deliver_done() {
        val exact = (":" + "x".repeat(MAX_CHAT_SSE_LINE_CHARS - 1) + "\r\ndata: [DONE]\n").toByteArray()
        assertEquals(ChatSseCompletion.Done, exact.inputStream().use { readChatSse(it, { false }) { true } })
        val source = CountingInput(exact)
        assertEquals(ChatSseCompletion.ConsumerClosed, source.use {
            readChatSse(it, { source.bytesRead >= 4096 }) { error("Canceled source emitted data") }
        })
        assertTrue(source.bytesRead < exact.size)
    }

    @Test fun invalid_utf8_or_non_object_cannot_turn_into_done() {
        val badUtf8 = "data: {\"fixture\":\"".toByteArray() + byteArrayOf(0xc3.toByte(), 0xff.toByte()) +
            "\"}\ndata: [DONE]\n".toByteArray()
        for (wire in listOf(badUtf8, "data: []\ndata: [DONE]\n".toByteArray())) {
            assertEquals(ChatSseCompletion.Failed, wire.inputStream().use {
                readChatSse(it, { false }) { error("Malformed frame must not be delivered") }
            })
        }
    }

    private class CountingInput(bytes: ByteArray) : ByteArrayInputStream(bytes) {
        var bytesRead = 0
            private set

        override fun read(destination: ByteArray, offset: Int, length: Int): Int {
            val count = super.read(destination, offset, length)
            if (count > 0) bytesRead += count
            return count
        }
    }
}
