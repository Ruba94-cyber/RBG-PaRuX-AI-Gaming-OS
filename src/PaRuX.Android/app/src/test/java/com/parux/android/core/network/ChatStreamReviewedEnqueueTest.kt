package com.parux.android.core.network

import com.parux.android.core.pairing.PairedClientOwner
import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.Call
import okhttp3.Callback
import okhttp3.Request
import okhttp3.Response
import okio.Buffer
import okio.Timeout
import org.junit.Assert.*
import org.junit.Test

class ChatStreamReviewedEnqueueTest {
    private val request = ChatCompletionRequest(
        messages = listOf(ChatCompletionMessage("user", "Neutral synthetic message")), skillId = "saved-skill")

    @Test
    fun refusalAfterColdConstructionNeverEnqueues() = runBlocking {
        withTimeout(5_000) {
            val factory = RecordingFactory(hold = true)
            val client = ChatStreamClient(factory, "https://example.invalid")
            val collectingThread = Thread.currentThread()
            var admitted = true
            val finished = CompletableDeferred<Throwable?>()
            val collector = launch {
                try {
                    client.streamReviewed(request, "saved-chat", "saved-project", true) { enqueue ->
                        assertSame(collectingThread, Thread.currentThread())
                        if (admitted) enqueue {}
                        admitted
                    }.toList()
                    finished.complete(null)
                } catch (e: ChatStreamNotEnqueuedException) { finished.complete(e) }
            }
            try {
                factory.constructed.await()
                admitted = false
                factory.release.countDown()
                assertTrue(finished.await() is ChatStreamNotEnqueuedException)
                assertFalse(factory.call.isExecuted())
            } finally {
                factory.release.countDown()
                collector.cancelAndJoin()
            }
        }
    }

    @Test
    fun cancellationDuringColdConstructionNeverEnqueues() = runBlocking {
        withTimeout(5_000) {
            val factory = RecordingFactory(hold = true)
            val client = ChatStreamClient(factory, "https://example.invalid")
            var checks = 0
            val collector = launch {
                client.streamReviewed(request, null, null, true) { enqueue -> checks++; enqueue {}; true }.toList()
            }
            try {
                factory.constructed.await()
                collector.cancel()
                factory.release.countDown()
                collector.join()
                assertEquals(0, checks)
                assertFalse(factory.call.isExecuted())
            } finally {
                factory.release.countDown()
                collector.cancelAndJoin()
            }
        }
    }

    @Test
    fun acceptedReviewedPrivateAndLegacyOrdinaryKeepDistinctWireContracts() = runBlocking {
        withTimeout(5_000) {
            for (privateLane in listOf(true, false)) {
                val factory = RecordingFactory(hold = false)
                val client = ChatStreamClient(factory, "https://example.invalid")
                var checks = 0
                val flow = if (privateLane) client.streamReviewed(request, "saved-chat", "saved-project", true) { enqueue ->
                    checks++
                    enqueue {}
                    true
                } else client.stream(request, "saved-chat", "saved-project")
                assertEquals(listOf(ChatStreamEvent.Interrupted), flow.toList())
                assertEquals(if (privateLane) 1 else 0, checks)
                assertTrue(factory.call.isExecuted())
                val recorded = factory.call.request()
                val body = Buffer().also { recorded.body!!.writeTo(it) }.readUtf8()
                assertTrue(body.contains("Neutral synthetic message"))
                assertEquals(!privateLane, body.contains("saved-chat"))
                assertEquals(!privateLane, body.contains("saved-project"))
                assertEquals(!privateLane, body.contains("saved-skill"))
                assertEquals(if (privateLane) "/api/v1/chat/incognito/completions" else "/api/v1/chat/completions",
                    recorded.url.encodedPath)
            }
        }
    }

    @Test
    fun privateBodyNeverEnqueuesAfterFreshHealthIfPairingWasReplacedOrForgottenDuringConstruction() = runBlocking {
        withTimeout(10_000) {
            for ((drop, replacement) in listOf(false to null, true to "paired-b", true to null)) {
                val monitor = Any()
                var stored: String? = "paired-a"
                var published: Any? = null
                val owner = PairedClientOwner(monitor, { stored }, { stored = it }, { Any() }, { published = it })
                val admittedClient = checkNotNull(owner.rebuild())
                // Model the completed health check on the then-current credential.
                assertTrue(owner.isCurrent(admittedClient))
                val factory = RecordingFactory(hold = true)
                val transport = ChatStreamClient(factory, "https://example.invalid")
                val finished = CompletableDeferred<Throwable?>()
                val collector = launch {
                    try {
                        transport.streamReviewed(request, "saved-chat", "saved-project", true) { enqueue ->
                            synchronized(monitor) {
                                if (!owner.isCurrent(admittedClient)) false
                                else { enqueue {}; true }
                            }
                        }.toList()
                        finished.complete(null)
                    } catch (e: ChatStreamNotEnqueuedException) { finished.complete(e) }
                }
                try {
                    factory.constructed.await()
                    if (drop) synchronized(monitor) { stored = replacement }
                    // Pairing storage can change before the observable client does.
                    assertSame(admittedClient, published)
                    factory.release.countDown()
                    val refusal = finished.await()
                    assertEquals(drop, refusal is ChatStreamNotEnqueuedException)
                    assertEquals(!drop, factory.call.isExecuted())
                    val captured = factory.call.request()
                    val body = Buffer().also { captured.body!!.writeTo(it) }.readUtf8()
                    assertTrue(body.contains("Neutral synthetic message"))
                    assertFalse(body.contains("saved-chat"))
                    assertFalse(body.contains("saved-project"))
                    assertFalse(body.contains("saved-skill"))
                    assertEquals("/api/v1/chat/incognito/completions", captured.url.encodedPath)
                } finally {
                    factory.release.countDown()
                    collector.cancelAndJoin()
                }
            }
        }
    }

    private class RecordingFactory(hold: Boolean) : Call.Factory {
        val constructed = CompletableDeferred<Unit>()
        val release = CountDownLatch(if (hold) 1 else 0)
        lateinit var call: RecordingCall
        override fun newCall(request: Request): Call {
            call = RecordingCall(request)
            constructed.complete(Unit)
            check(release.await(5, TimeUnit.SECONDS))
            return call
        }
    }

    private class RecordingCall(private val request: Request) : Call {
        @Volatile private var enqueued = false
        @Volatile private var cancelled = false
        override fun request() = request
        override fun execute(): Response = error("No real transport")
        override fun enqueue(responseCallback: Callback) {
            check(!enqueued)
            enqueued = true
            responseCallback.onFailure(this, IOException("Synthetic interruption"))
        }
        override fun cancel() { cancelled = true }
        override fun isExecuted() = enqueued
        override fun isCanceled() = cancelled
        override fun timeout() = Timeout.NONE
        override fun clone(): Call = RecordingCall(request)
    }
}
