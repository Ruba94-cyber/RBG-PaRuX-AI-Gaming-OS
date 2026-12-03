package com.parux.android.ui.jobs

import kotlin.coroutines.Continuation
import kotlin.coroutines.EmptyCoroutineContext
import kotlin.coroutines.cancellation.CancellationException
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import kotlin.coroutines.startCoroutine
import kotlin.coroutines.suspendCoroutine
import org.junit.Assert.*
import org.junit.Test

class JobsCreateOwnerTest {
    @Test fun acceptedA_cannotCloseBOrClearItsBusyState() {
        val h = Fixture()
        val a = h.start()
        val oldClient = h.client
        h.client = Client("same labels and endpoint metadata")
        val b = h.start()
        assertNotSame(oldClient, h.client)
        assertEquals(oldClient, h.client)
        a.resume()
        assertEquals(listOf("dispatch", "dispatch"), h.events)
        b.resume()
        assertEquals(listOf("dispatch", "dispatch", "accepted", "finished"), h.events)
    }

    @Test fun staleErrorCannotReplaceNewRefusal_andDoesNotRetry() {
        val h = Fixture()
        val a = h.start()
        h.client = Client("other")
        val b = h.start()
        b.fail(IllegalStateException("explicit refusal"))
        a.fail(IllegalStateException("older response"))
        assertEquals(listOf("dispatch", "dispatch", "unconfirmed:explicit refusal", "finished"), h.events)
    }

    @Test fun displayedOldRouteAndQueuedOldClientNeverDispatch() {
        val h = Fixture()
        val old = h.client
        val queued = h.owner.begin(old, "LAN", old, "LAN")!!
        h.route = "tunnel"
        assertNull(h.owner.begin(old, "LAN", h.client, h.route))
        h.launch(queued)
        assertTrue(h.events.isEmpty())
        h.client = Client("different pairing")
        assertNull(h.owner.begin(old, "tunnel", h.client, h.route))
        assertTrue(h.events.isEmpty())
    }

    @Test fun routeChangedDuringAttemptDoesNotPublish_andObservedDepartureRetiresIt() {
        val h = Fixture()
        val a = h.start()
        h.route = "tunnel"
        h.owner.retireUnless(h.client, h.route)
        h.route = "LAN"
        a.resume()
        assertEquals(listOf("dispatch"), h.events)
        val b = h.start()
        b.resume()
        assertEquals(listOf("dispatch", "dispatch", "accepted", "finished"), h.events)
    }

    @Test fun sameRouteCancellationKeepsDraftAndReleasesAttempt() {
        val h = Fixture()
        val a = h.start()
        assertNull(h.owner.begin(h.client, h.route, h.client, h.route))
        val cancelled = CancellationException("receipt not received")
        a.fail(cancelled)
        assertSame(cancelled, h.failure)
        assertEquals(listOf("dispatch", "unconfirmed:receipt not received", "finished"), h.events)
        h.start().resume()
        assertEquals("accepted", h.events[h.events.lastIndex - 1])
    }

    @Test fun cancellationOfOldAttemptDoesNotTouchNewOne() {
        val h = Fixture()
        val a = h.start()
        h.route = "tunnel"
        val b = h.start()
        a.fail(CancellationException("old call abandoned"))
        assertEquals(listOf("dispatch", "dispatch"), h.events)
        b.resume()
        assertEquals(listOf("dispatch", "dispatch", "accepted", "finished"), h.events)
    }

    private data class Client(val label: String)

    private class Deferred {
        private lateinit var pending: Continuation<Unit>
        suspend fun waitForReply() = suspendCoroutine<Unit> { pending = it }
        fun resume() = pending.resume(Unit)
        fun fail(error: Exception) = pending.resumeWithException(error)
    }

    private class Fixture {
        var client = Client("same labels and endpoint metadata")
        var route = "LAN"
        val owner = JobsCreateOwner<Client, String>()
        val events = mutableListOf<String>()
        var failure: Throwable? = null

        fun start(): Deferred = launch(owner.begin(client, route, client, route)!!)

        fun launch(attempt: JobsCreateOwner.Attempt<Client, String>): Deferred {
            val result = Deferred()
            val runnable: suspend () -> Unit = {
                owner.execute(attempt, { client to route },
                    submit = {
                        assertSame(attempt.client, it)
                        events += "dispatch"
                        result.waitForReply()
                    },
                    onAccepted = { events += "accepted" },
                    onUnconfirmed = { events += "unconfirmed:${it.message}" },
                    onFinished = { events += "finished" })
            }
            runnable.startCoroutine(object : Continuation<Unit> {
                override val context = EmptyCoroutineContext
                override fun resumeWith(result: Result<Unit>) {
                    failure = result.exceptionOrNull()
                }
            })
            return result
        }
    }
}
