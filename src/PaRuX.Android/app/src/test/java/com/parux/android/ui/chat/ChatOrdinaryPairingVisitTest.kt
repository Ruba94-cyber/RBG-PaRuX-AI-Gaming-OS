package com.parux.android.ui.chat

import com.parux.android.core.pairing.PairingEpoch
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class ChatOrdinaryPairingVisitTest {
    private data class Client(val reusedLabel: Int = 1)
    private fun route(epoch: PairingEpoch?) = ChatOrdinaryPairingVisit.Route(Client(), epoch)

    @Test
    fun confirmedSamePairingRefreshKeepsTranscriptAndItsNextExplicitTurn() {
        val epoch = PairingEpoch.fresh()
        val old = route(epoch)
        val refreshed = route(epoch)
        val visit = ChatOrdinaryPairingVisit<Client>()
        visit.observe(old)
        val transcript = checkNotNull(visit.capture(old))

        assertFalse(visit.observe(refreshed))
        assertNotSame(old.client, refreshed.client)
        assertSame(transcript, visit.capture(refreshed))
        assertTrue(visit.admits(transcript, refreshed))
    }

    @Test
    fun replacementThatReusesTheSameClientLabelDoesNotAdoptTheOldTranscriptEvenBeforeObservation() {
        val first = route(PairingEpoch.fresh())
        val replacement = route(PairingEpoch.fresh())
        val visit = ChatOrdinaryPairingVisit<Client>()
        visit.observe(first)
        val transcript = checkNotNull(visit.capture(first))

        assertEquals(first.client, replacement.client)
        assertNull(visit.capture(replacement))
        assertFalse(visit.admits(transcript, replacement))
        assertTrue(visit.observe(replacement))
        assertNotSame(transcript, visit.capture(replacement))
    }

    @Test
    fun observingAnotherPairingRetiresTheOldVisitEvenIfTheOriginalEpochReturns() {
        val first = route(PairingEpoch.fresh())
        val other = route(PairingEpoch.fresh())
        val returning = route(first.epoch)
        val visit = ChatOrdinaryPairingVisit<Client>()
        visit.observe(first)
        val earlier = checkNotNull(visit.capture(first))

        assertTrue(visit.observe(other))
        assertTrue(visit.observe(returning))
        assertFalse(visit.admits(earlier, returning))
        assertNotSame(earlier, visit.capture(returning))
    }

    @Test
    fun unconfirmedLegacyPairingProvesOnlyItsExactClientAndCannotResumeAfterForget() {
        val first = route(null)
        val replacement = route(null)
        val visit = ChatOrdinaryPairingVisit<Client>()
        visit.observe(first)
        val transcript = checkNotNull(visit.capture(first))
        assertTrue(visit.admits(transcript, first))

        assertFalse(visit.admits(transcript, replacement))
        assertTrue(visit.observe(null))
        assertFalse(visit.observe(first))
        assertFalse(visit.admits(transcript, first))
    }

    @Test
    fun queuedOrdinarySaveCannotRunOrReportForAnotherPairingButTheNewVisitCanSave() = runBlocking {
        val first = route(PairingEpoch.fresh())
        val second = route(PairingEpoch.fresh())
        val visit = ChatOrdinaryPairingVisit<Client>()
        visit.observe(first)
        var current = first
        val oldTranscript = checkNotNull(visit.capture(first))
        val writes = mutableListOf<String>()
        var notice = false
        val lock = ChatHistoryPersistence()
        val blocker = CompletableDeferred<Unit>()
        val occupied = async(start = CoroutineStart.UNDISPATCHED) {
            lock.afterPendingWrites { blocker.await() }
        }

        val save = async(start = CoroutineStart.UNDISPATCHED) {
            lock.persist(
                isOriginalClient = { current.client === first.client && visit.admits(oldTranscript, current) },
                canRefresh = { true },
                save = { writes += "old" },
                refresh = { writes += "old refresh" },
                unconfirmed = { notice = visit.admits(oldTranscript, current) },
            )
        }
        current = second
        visit.observe(second)
        blocker.complete(Unit)
        occupied.await()
        save.await()
        assertFalse(notice)
        assertTrue(writes.isEmpty())

        val newTranscript = checkNotNull(visit.capture(second))
        lock.persist(
            isOriginalClient = { current.client === second.client && visit.admits(newTranscript, current) },
            canRefresh = { true },
            save = { writes += "new" },
            refresh = { writes += "new refresh" },
            unconfirmed = { fail("Current ordinary save refused") },
        )
        assertEquals(listOf("new", "new refresh"), writes)
    }

    @Test
    fun queuedOrdinaryTurnAndLateOpenCannotBeAdoptedOnReturnToTheSamePairing() = runBlocking {
        val first = route(PairingEpoch.fresh())
        val second = route(PairingEpoch.fresh())
        val returning = route(first.epoch)
        val visit = ChatOrdinaryPairingVisit<Client>()
        visit.observe(first)
        val earlier = checkNotNull(visit.capture(first))
        val oldOpen = ChatSharedRoutingScope(first.client, earlier)
        var current = first
        val pause = CompletableDeferred<Unit>()
        var sends = 0
        val pending = async(start = CoroutineStart.UNDISPATCHED) {
            pause.await()
            if (current.client === first.client && visit.admits(earlier, current)) sends++
        }
        val reading = async(start = CoroutineStart.UNDISPATCHED) {
            oldOpen.runIfCurrent({ current.client }, { visit.capture(current) }) {
                pause.await()
                "old transcript"
            }
        }
        current = second
        visit.observe(second)
        current = returning
        visit.observe(returning)
        pause.complete(Unit)
        pending.await()

        assertEquals(0, sends)
        assertNull(reading.await())
        val liveOpen = ChatSharedRoutingScope(returning.client, checkNotNull(visit.capture(returning)))
        assertEquals("current transcript", liveOpen.runIfCurrent({ current.client }, { visit.capture(current) }) {
            "current transcript"
        })
    }
}
