package com.parux.android.ui.tools

import java.io.IOException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class DocumentUploadOwnerTest {
    @Test fun delayedReceiptCannotLeakToAReplacementPc() = runBlocking {
        val owner = DocumentUploadOwner<Any, String>()
        val first = Any()
        val replacement = Any()
        var active = first
        var requests = 0
        var observedReceipts = 0
        val delivered = CompletableDeferred<Unit>()
        val choice = owner.begin(first, "LAN")!!
        assertNull(owner.begin(first, "LAN")) // repeat launch cannot start another document selection
        assertFalse(owner.owns(choice, first, "TUNNEL"))
        val send = launch(start = CoroutineStart.UNDISPATCHED) {
            requests++
            delivered.await()
            if (owner.accept(choice, active, "LAN", "first-inbox") != null) observedReceipts++
        }

        active = replacement
        assertTrue(owner.retireUnless(active, "LAN"))
        assertNotNull(owner.begin(active, "LAN"))
        delivered.complete(Unit)
        send.join()
        assertEquals(1, requests)
        assertEquals(0, observedReceipts)
    }

    @Test fun exhaustedReadsLeaveReceiptUnconfirmedAndOnlyRepeatTheRead() = runBlocking {
        val owner = DocumentUploadOwner<Any, String>()
        val client = Any()
        var uploads = 0
        val choice = owner.begin(client, "LAN")!!
        uploads++
        val receipt = owner.accept(choice, client, "LAN", "bounded-inbox")!!
        assertEquals("bounded-inbox", receipt.sourceId)
        fun current() = owner.owns(receipt, client, "LAN")
        var readCount = 0
        assertFalse(pollOwnedDocument<String>(::current,
            read = { readCount++; throw IOException("fixture unavailable") }, status = { it },
            publish = { error("network failure is not progress") }, attempts = 9, maxMisses = 2, intervalMs = 0))
        assertEquals(2, readCount)

        val statuses = ArrayDeque(listOf("running", "done"))
        val seen = mutableListOf<String>()
        assertTrue(pollOwnedDocument(::current,
            read = { assertEquals("bounded-inbox", receipt.sourceId); statuses.removeFirst() },
            status = { it }, publish = { seen += it }, intervalMs = 0))
        assertEquals(listOf("running", "done"), seen)
        assertEquals(1, uploads)
    }

    @Test fun hangingReadAndIdleNeverClaimIndexingOrCompletion() = runBlocking {
        assertFalse(withTimeout(2_000) {
            pollOwnedDocument<String>({ true }, read = { awaitCancellation() }, status = { it },
                publish = { error("deadline did not prove progress") }, budgetMs = 25)
        })
        assertFalse(pollOwnedDocument({ true }, read = { "idle" }, status = { it },
            publish = { error("idle did not prove progress") }, maxMisses = 1, intervalMs = 0))
    }

    @Test fun delayedTerminalReadIsDiscardedAfterRouteChange() = runBlocking {
        val owner = DocumentUploadOwner<Any, String>()
        val client = Any()
        var route = "LAN"
        val receipt = owner.accept(owner.begin(client, route)!!, client, route, "source")!!
        val release = CompletableDeferred<Unit>()
        val polled = launch(start = CoroutineStart.UNDISPATCHED) {
            assertFalse(pollOwnedDocument({ owner.owns(receipt, client, route) },
                read = { release.await(); "done" }, status = { it },
                publish = { error("old route published a terminal status") }, intervalMs = 0))
        }
        route = "TUNNEL"
        assertTrue(owner.retireUnless(client, route))
        release.complete(Unit)
        polled.join()
        assertFalse(owner.owns(receipt, client, route))
    }
}
