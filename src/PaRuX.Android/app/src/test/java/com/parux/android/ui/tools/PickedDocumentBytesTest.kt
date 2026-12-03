package com.parux.android.ui.tools

import java.io.ByteArrayInputStream
import java.io.IOException
import java.io.InputStream
import java.util.concurrent.CancellationException
import org.junit.Assert.*
import org.junit.Test

class PickedDocumentBytesTest {
    @Test
    fun acceptsExactCapAndClosesProviderStream() {
        val content = byteArrayOf(1, 2, 3, 4)
        val input = TrackingInput(content)
        val result = readBoundedPickedDocument({ input }, content.size) as PickedDocumentBytes.Ready
        assertArrayEquals(content, result.bytes)
        assertTrue(input.closed)
    }

    @Test
    fun readsOnlyOneBytePastLimitWithoutReturningPartialContent() {
        val input = TrackingInput(ByteArray(32))
        assertEquals(PickedDocumentBytes.Failure.TooLarge, readBoundedPickedDocument({ input }, 5))
        assertEquals(6, input.readCount)
        assertTrue(input.closed)
    }

    @Test
    fun emptyAndUnavailableProvidersAreNotAnOverflow() {
        val input = TrackingInput(byteArrayOf())
        assertEquals(PickedDocumentBytes.Failure.Empty, readBoundedPickedDocument({ input }, 8))
        assertTrue(input.closed)
        assertEquals(PickedDocumentBytes.Failure.Unreadable, readBoundedPickedDocument({ null }, 8))
        assertEquals(PickedDocumentBytes.Failure.Unreadable,
            readBoundedPickedDocument({ throw SecurityException("synthetic read refusal") }, 8))
    }

    @Test
    fun interruptionAfterPartialReadDoesNotReturnAReadyUpload() {
        var closed = false
        var reads = 0
        val input = object : InputStream() {
            override fun read(): Int = -1
            override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                if (reads++ != 0) throw IOException("synthetic provider read failure")
                buffer[offset] = 9
                return 1
            }
            override fun close() { closed = true }
        }
        assertEquals(PickedDocumentBytes.Failure.Unreadable, readBoundedPickedDocument({ input }, 8))
        assertTrue(closed)
    }

    @Test
    fun cancelDuringReadClosesStreamAndIsNotReportedAsAProviderError() {
        val input = TrackingInput(byteArrayOf(5, 6, 7))
        val stop = CancellationException("synthetic user cancellation")
        val actual = assertThrows(CancellationException::class.java) {
            readBoundedPickedDocument({ input }, 3) { if (input.readCount > 0) throw stop }
        }
        assertSame(stop, actual)
        assertTrue(input.closed)
    }

    private class TrackingInput(data: ByteArray) : ByteArrayInputStream(data) {
        var closed = false
            private set
        var readCount = 0
            private set
        override fun read(bytes: ByteArray, offset: Int, length: Int): Int =
            super.read(bytes, offset, length).also { readCount += it.coerceAtLeast(0) }
        override fun close() { closed = true }
    }
}
