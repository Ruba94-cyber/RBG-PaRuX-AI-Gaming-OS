package com.parux.android.ui.goals

import org.junit.Assert.*
import org.junit.Test

class GoalClientEpochTest {
    private data class Client(val label: String)

    @Test
    fun aChangedClientCannotUseThePriorLeaseEvenBeforeTheCollectorRuns() {
        val epoch = GoalClientEpoch<Client>()
        val first = Client("PC")
        val second = first.copy()
        assertTrue(epoch.adopt(first))
        val lease = requireNotNull(epoch.borrow(first))
        assertTrue(epoch.owns(lease, first))
        assertFalse(epoch.owns(lease, second))
        assertNull(epoch.borrow(second))
        assertTrue(epoch.adopt(second))
        assertFalse(epoch.owns(lease, second))
        assertTrue(epoch.owns(requireNotNull(epoch.borrow(second)), second))
    }

    @Test
    fun rePairingCannotRestoreACompletedOldRequest() {
        val epoch = GoalClientEpoch<Client>()
        val client = Client("PC")
        assertFalse(epoch.adopt(null))
        assertTrue(epoch.adopt(client))
        val lease = requireNotNull(epoch.borrow(client))
        assertFalse(epoch.adopt(client))
        assertSame(lease, epoch.borrow(client))
        assertTrue(epoch.adopt(null))
        assertFalse(epoch.owns(lease, client))
        assertNull(epoch.borrow(null))
        assertTrue(epoch.adopt(client))
        assertFalse(epoch.owns(lease, client))
    }
}
