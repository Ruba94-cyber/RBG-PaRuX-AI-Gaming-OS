package com.parux.android.ui.chat

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ChatPrivatePairedVisitTest {
    private data class Client(val token: Int)

    @Test
    fun samePairedRouteCanContinuePrivateConversationWhileNetworkChanges() {
        val client = Client(1)
        val visit = ChatPrivatePairedVisit(client)
        assertFalse(visit.observe(client))
        assertTrue(visit.admits(client))
        assertFalse(visit.admits(null))
    }

    @Test
    fun forgettingClientRetiresItsCustodyAndRepeatUnpairedPublicationIsInert() {
        val client = Client(1)
        val visit = ChatPrivatePairedVisit(client)
        assertTrue(visit.observe(null))
        assertFalse(visit.admits(client))
        assertFalse(visit.admits(null))
        assertFalse(visit.observe(null))
    }

    @Test
    fun sameTokenReplacementCannotReuseOldVisitEvenWhenUnpairPublicationWasConflated() {
        val original = Client(1)
        val replacement = Client(1)
        val visit = ChatPrivatePairedVisit(original)
        assertFalse(visit.admits(replacement))
        assertTrue(visit.observe(replacement))
        assertFalse(visit.admits(original))
        assertTrue(visit.admits(replacement))
    }

    @Test
    fun returningToSameTokenDoesNotReAdmitEarlierClientAcrossOtherOwner() {
        val original = Client(1)
        val other = Client(2)
        val returning = Client(1)
        val visit = ChatPrivatePairedVisit(original)
        assertTrue(visit.observe(other))
        assertTrue(visit.observe(returning))
        assertFalse(visit.admits(original))
        assertFalse(visit.admits(other))
        assertTrue(visit.admits(returning))
    }

    @Test
    fun recreatedUnpairedScreenCannotAdmitPreviousSession() {
        val visit = ChatPrivatePairedVisit<Client>(null)
        val previous = Client(1)
        assertFalse(visit.admits(previous))
        assertTrue(visit.observe(Client(1)))
        assertFalse(visit.admits(previous))
    }
}
