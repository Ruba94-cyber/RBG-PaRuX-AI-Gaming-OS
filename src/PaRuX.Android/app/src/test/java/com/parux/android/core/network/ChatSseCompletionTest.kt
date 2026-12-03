package com.parux.android.core.network

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Test
import java.io.StringReader

class ChatSseCompletionTest {
    @Test fun only_explicit_terminal_completes_with_ordered_frames() {
        val payloads = mutableListOf<String>()
        val input = ": keepalive\r\ndata: first\r\ndata: \r\ndata:second\r\ndata: [DONE]\r\ndata: ignored"
        val completion = StringReader(input).buffered().use { reader ->
            readChatSse(reader, { false }) { payloads.add(it) }
        }
        assertEquals(ChatSseCompletion.Done, completion)
        assertEquals(listOf("first", "second"), payloads)
    }

    @Test fun clean_eof_or_partial_answer_is_interrupted_not_completed() {
        for (input in listOf("", "data: partial answer\n", "data: [DON")) {
            val completion = StringReader(input).buffered().use { reader ->
                readChatSse(reader, { false }) { true }
            }
            assertEquals(ChatSseCompletion.Interrupted, completion)
        }
    }

    @Test fun canceled_or_closed_consumer_cannot_receive_a_late_terminal() {
        var delivered = false
        val canceled = StringReader("data: [DONE]\n").buffered().use { reader ->
            readChatSse(reader, { true }) { delivered = true; true }
        }
        assertEquals(ChatSseCompletion.ConsumerClosed, canceled)
        assertFalse(delivered)

        var attempted = 0
        val closed = StringReader("data: first\ndata: second\ndata: [DONE]\n").buffered().use { reader ->
            readChatSse(reader, { false }) { ++attempted; false }
        }
        assertEquals(ChatSseCompletion.ConsumerClosed, closed)
        assertEquals(1, attempted)
    }
}
