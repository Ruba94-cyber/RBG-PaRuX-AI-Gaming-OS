package com.parux.android.ui.jobs

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class JobsCancellationTest {
    @Test fun repeatedTapIsFencedAndAcknowledgmentDoesNotMeanTerminal() = runBlocking {
        val h = Fixture(2)
        val request = start(h, "one")
        val other = start(h, "two")
        assertEquals(listOf("one", "two"), h.sent)
        assertNull(h.begin("one"))
        assertNull(h.begin("three"))
        request.reply.complete(Unit)
        request.task.join()
        h.poll("one" to "running", "two" to "cancelling")
        assertEquals(JobsCancelPhase.AcceptedAwaitingTerminal, h.phase("one"))
        assertEquals(JobsCancelPhase.Requesting, h.phase("two"))
        assertNull(h.begin("one"))
        h.poll("one" to "cancelled")
        assertNull(h.phase("one"))
        assertTrue(h.ledger.hasCapacity())
        other.reply.complete(Unit)
        other.task.join()
        assertEquals(listOf("one", "two"), h.sent)
    }

    @Test fun lostReceiptSurvivesHealthyMissingAndConflictingPollsWithoutReplay() = runBlocking {
        val h = Fixture()
        val request = start(h, "job")
        request.reply.completeExceptionally(IllegalStateException("ordinary connection closed"))
        request.task.join()
        h.poll("job" to "running")
        h.poll("unrelated" to "completed")
        h.poll("job" to "cancelled", "job" to "running")
        assertEquals(JobsCancelPhase.Unconfirmed, h.phase("job"))
        assertNull(h.begin("job"))
        assertEquals(listOf("job"), h.sent)
        h.poll("job" to "failed")
        assertNull(h.phase("job"))
    }

    @Test fun replacementAndLateOutcomesCannotTouchNewOwnerWithSameDisplayedLabels() = runBlocking {
        val h = Fixture()
        val oldClient = h.client
        val old = start(h, "same")
        h.client = Client("host")
        assertNotSame(oldClient, h.client)
        assertEquals(oldClient, h.client)
        assertNull(h.ledger.begin("same", oldClient, h.route, h.client, h.route, "running"))
        val fresh = start(h, "same")
        h.ledger.observeFreshRows(oldClient, h.route, h.client, h.route, listOf("same" to "cancelled"))
        old.reply.complete(Unit)
        old.task.join()
        assertEquals(JobsCancelPhase.Requesting, h.phase("same"))
        fresh.reply.complete(Unit)
        fresh.task.join()
        assertEquals(JobsCancelPhase.AcceptedAwaitingTerminal, h.phase("same"))
    }

    @Test fun routeDeparturePreservesUncertaintyButRetiresExactInFlightReceipt() = runBlocking {
        val h = Fixture()
        val old = start(h, "job")
        h.route = "tunnel"
        h.ledger.retireUnless(h.client, h.route)
        assertNull(h.ledger.begin("job", h.client, "LAN", h.client, "tunnel", "running"))
        h.ledger.observeFreshRows(h.client, "LAN", h.client, h.route, listOf("job" to "cancelled"))
        h.route = "LAN"
        old.reply.complete(Unit)
        old.task.join()
        assertEquals(JobsCancelPhase.Unconfirmed, h.phase("job"))
        assertNull(h.begin("job"))
        assertEquals(listOf("job"), h.sent)
        h.poll("job" to "completed")
        assertNull(h.phase("job"))
    }

    @Test fun terminalPollWinsOverInFlightAckAndNoneligibleRowsNeverStart() = runBlocking {
        val h = Fixture()
        assertNull(h.begin("terminal", "completed"))
        assertNull(h.begin("busy", "cancelling"))
        assertNull(h.begin(" "))
        val old = start(h, "running")
        h.poll("running" to "cancelled")
        old.reply.complete(Unit)
        old.task.join()
        assertNull(h.phase("running"))
        assertEquals(listOf("running"), h.sent)
    }

    @Test fun queuedOldRouteNeverDispatchesAndLocalCancellationKeepsUncertainty() = runBlocking {
        val h = Fixture()
        val queued = checkNotNull(h.begin("queued"))
        h.route = "tunnel"
        h.ledger.retireUnless(h.client, h.route)
        h.ledger.execute(queued, { h.client to h.route }, { _, id -> h.sent += id }, {})
        assertTrue(h.sent.isEmpty())
        assertEquals(JobsCancelPhase.Unconfirmed, h.phase("queued"))
        val running = start(h, "active")
        running.task.cancelAndJoin()
        assertEquals(JobsCancelPhase.Unconfirmed, h.phase("active"))
        assertNull(h.begin("active"))
    }

    private data class Client(val label: String)

    private class Fixture(limit: Int = 128) {
        var client = Client("host")
        var route = "LAN"
        val ledger = JobsCancellation<Client, String>(limit)
        val sent = mutableListOf<String>()
        fun begin(id: String, status: String = "running") = ledger.begin(id, client, route, client, route, status)
        fun phase(id: String) = ledger.snapshot()[id]
        fun poll(vararg rows: Pair<String, String>) = ledger.observeFreshRows(client, route, client, route, rows.toList())

        fun start(scope: kotlinx.coroutines.CoroutineScope, id: String): Request {
            val attempt = checkNotNull(begin(id))
            val response = CompletableDeferred<Unit>()
            val task = scope.launch(start = CoroutineStart.UNDISPATCHED) {
                ledger.execute(attempt, { client to route }, { _, jobId ->
                    sent += jobId
                    response.await()
                }, {})
            }
            return Request(response, task)
        }
    }

    private fun kotlinx.coroutines.CoroutineScope.start(h: Fixture, id: String) = h.start(this, id)
    private data class Request(val reply: CompletableDeferred<Unit>, val task: kotlinx.coroutines.Job)
}
