package com.parux.android.ui.chat

import com.parux.android.core.network.SpeechCallLifetime
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread
import org.junit.Assert.*
import org.junit.Test

class LiveAudioVisitGateTest {
    @Test
    fun retireDuringConstructionDoesNotStartUnpublishedHandle() {
        val gate = LiveAudioVisitGate()
        val constructing = CountDownLatch(1)
        val ready = CountDownLatch(1)
        val started = AtomicInteger()
        val released = AtomicInteger()
        val worker = thread {
            val ticket = requireNotNull(gate.begin { true })
            try {
                constructing.countDown()
                if (ready.await(2, TimeUnit.SECONDS)) gate.start(ticket, { true }) {
                    started.incrementAndGet()
                    true
                }
            } finally { gate.settle { released.incrementAndGet() } }
        }
        try {
            assertTrue(constructing.await(2, TimeUnit.SECONDS))
            gate.retire { assertEquals(0, started.get()) }
        } finally {
            ready.countDown()
            worker.join(2000)
        }
        assertFalse(worker.isAlive)
        assertEquals(0, started.get())
        assertEquals(1, released.get())
        assertNull(gate.begin { true })
    }

    @Test
    fun playbackInterruptDoesNotReviveTheOldCaptureOrPreventAFutureOne() {
        val gate = LiveAudioVisitGate()
        val first = requireNotNull(gate.begin { true })
        var starts = 0
        assertTrue(gate.start(first, { true }) { starts++; true })
        gate.interrupt {}
        assertFalse(gate.allows(first) { true })
        assertFalse(gate.start(first, { true }) { error("retired") })
        val next = requireNotNull(gate.begin { true })
        assertFalse(gate.start(next, { false }) { error("cancelled") })
        assertTrue(gate.start(next, { true }) { starts++; true })
        assertEquals(2, starts)
    }

    @Test
    fun stoppedColdSpeechCannotEnqueueAndStartedCallCancelsOnlyOnce() {
        val stopped = SpeechCallLifetime<Any>()
        stopped.cancel { error("no call was started") }
        assertFalse(stopped.enqueue(Any()) { error("stale flow enqueued") })
        val running = SpeechCallLifetime<Any>()
        val own = Any()
        var cancellations = 0
        assertTrue(running.enqueue(own) { assertSame(own, it) })
        assertFalse(running.enqueue(Any()) { error("duplicate enqueue") })
        running.cancel { assertSame(own, it); cancellations++ }
        running.cancel { error("duplicate cancellation") }
        assertEquals(1, cancellations)
    }

    @Test
    fun permissionCallbackCannotBecomeASecondChatsIntentOrRecoverAfterDisposal() {
        val holder = ChatVoicePermissionRequest()
        val paired = Any()
        val composerA = Any()
        val composerB = Any()
        val one = ChatVoicePermissionIntent(holder, "A", composerA, paired)
        val two = ChatVoicePermissionIntent(holder, "B", composerB, paired)
        assertTrue(holder.start(one))
        assertFalse(holder.start(two))
        assertNull(holder.consume { it.matches("B", composerB, paired) })
        assertTrue(holder.start(two))
        assertNull(holder.consume { it.matches("B", composerB, Any()) }) // stale grant or denial
        assertTrue(holder.start(two))
        assertSame(two, holder.consume { it.matches("B", composerB, paired) })
        assertNull(holder.consume { true })
        assertTrue(holder.start(two))
        holder.retire()
        assertNull(holder.consume { true })
        assertFalse(two.matches("B", composerB, paired))
        assertFalse(holder.start(two))
    }
}
