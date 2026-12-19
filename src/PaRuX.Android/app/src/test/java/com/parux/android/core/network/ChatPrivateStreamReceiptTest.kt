package com.parux.android.core.network

import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import okhttp3.Call
import okhttp3.Callback
import okhttp3.Protocol
import okhttp3.Request
import okhttp3.Response
import okhttp3.ResponseBody
import okio.Buffer
import okio.BufferedSource
import okio.Timeout
import org.junit.Assert.*
import org.junit.Test

class ChatPrivateStreamReceiptTest {
    @Test
    fun privateBodyIsOpenedOnlyForTheExactFreshNoncacheableStream() = runBlocking {
        withTimeout(5_000) {
            for (defect in listOf(null, "status", "missing-type", "duplicate-type", "wrong-type", "missing-no-store", "cached", "redirected")) {
                var bodyOpens = 0
                val result = stream(incognito = true, defect) { bodyOpens++ }
                if (defect == null) {
                    assertEquals(listOf(ChatStreamEvent.Delta("synthetic answer"), ChatStreamEvent.Done), result)
                    // Response.close() also asks for the source; only now may bytes have been read.
                    assertTrue(bodyOpens >= 2)
                } else {
                    assertEquals(defect, listOf(ChatStreamEvent.StreamFailed), result)
                    assertEquals(defect, 1, bodyOpens)
                }
            }
        }
    }

    @Test
    fun legacyOrdinaryStreamKeepsItsResponseContract() = runBlocking {
        withTimeout(5_000) {
            assertEquals(listOf(ChatStreamEvent.Delta("synthetic answer"), ChatStreamEvent.Done),
                stream(incognito = false, "missing-no-store") {})
        }
    }

    @Test
    fun onlyPrivateRequestsRefuseTransportCacheReuse() {
        val noTransport = Call.Factory { error("No transport") }
        val client = ChatStreamClient(noTransport, "https://example.invalid")
        val request = ChatCompletionRequest(messages = listOf(ChatCompletionMessage("user", "Synthetic")))
        val privateTurn = client.buildRequest(request, null, null, incognito = true)
        val ordinary = client.buildRequest(request, null, null, incognito = false)
        assertTrue(privateTurn.cacheControl.noStore)
        assertTrue(privateTurn.cacheControl.noCache)
        assertFalse(ordinary.cacheControl.noStore)
        assertFalse(ordinary.cacheControl.noCache)
    }

    private suspend fun stream(incognito: Boolean, defect: String?, onOpen: () -> Unit): List<ChatStreamEvent> {
        val factory = Call.Factory { request ->
            val fixture = Buffer().writeUtf8("data: {\"choices\":[{\"delta\":{\"content\":\"synthetic answer\"}}]}\n\ndata: [DONE]\n\n")
            object : Call {
                private var enqueued = false
                private var canceled = false
                override fun request() = request
                override fun execute(): Response = error("No real transport")
                override fun enqueue(responseCallback: Callback) {
                    enqueued = true
                    val builder = Response.Builder().request(request).protocol(Protocol.HTTP_1_1)
                        .code(if (defect == "status") 206 else 200).message("fixture")
                    if (defect != "missing-type") builder.header("Content-Type",
                        if (defect == "wrong-type") "application/json" else "text/event-stream; charset=utf-8")
                    if (defect == "duplicate-type") builder.addHeader("Content-Type", "text/event-stream")
                    if (defect != "missing-no-store") builder.header("Cache-Control", "no-store")
                    if (defect == "cached" || defect == "redirected") {
                        val earlier = Response.Builder().request(request).protocol(Protocol.HTTP_1_1)
                            .code(if (defect == "cached") 200 else 302).message("fixture").build()
                        if (defect == "cached") builder.cacheResponse(earlier) else builder.priorResponse(earlier)
                    }
                    val response = builder.body(object : ResponseBody() {
                        override fun contentType(): okhttp3.MediaType? = null
                        override fun contentLength(): Long = -1
                        override fun source(): BufferedSource = fixture.also { onOpen() }
                    }).build()
                    responseCallback.onResponse(this, response)
                }
                override fun cancel() { canceled = true }
                override fun isExecuted() = enqueued
                override fun isCanceled() = canceled
                override fun timeout() = Timeout.NONE
                override fun clone(): Call = error("No retries")
            }
        }
        val transport = ChatStreamClient(factory, "https://example.invalid")
        val request = ChatCompletionRequest(messages = listOf(ChatCompletionMessage("user", "Synthetic")))
        if (incognito) {
            return transport.streamReviewed(request, null, null, true) { enqueue -> enqueue {}; true }.toList()
        }
        return transport.stream(request).toList()
    }
}
