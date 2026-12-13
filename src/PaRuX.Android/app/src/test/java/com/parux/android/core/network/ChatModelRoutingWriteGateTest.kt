package com.parux.android.core.network

import kotlinx.coroutines.runBlocking
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Response
import okhttp3.ResponseBody.Companion.toResponseBody
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.util.concurrent.atomic.AtomicInteger

class ChatModelRoutingWriteGateTest {
    @Test
    fun retiresAQueuedWriteBeforeAnyHttpCall() = runBlocking {
        val requests = AtomicInteger()
        val checks = AtomicInteger()
        val client = routingClient(requests)

        assertNull(client.setPreference(SetChatRoutingPreferenceRequest(mode = "manual", manualModelFileName = "local.gguf")) {
            checks.incrementAndGet()
            false
        })
        assertEquals(1, checks.get())
        assertEquals(0, requests.get())
    }

    @Test
    fun currentGateCanWriteAnOrdinaryPreference() = runBlocking {
        val requests = AtomicInteger()
        val client = routingClient(requests)
        val result = client.setPreference(SetChatRoutingPreferenceRequest(mode = "manual", manualModelFileName = "local.gguf")) { true }
        assertEquals(1, requests.get())
        assertEquals("manual", result?.mode)
        assertEquals("local.gguf", result?.manualModelFileName)
    }

    private fun routingClient(requests: AtomicInteger) = ChatModelRoutingClient(
        OkHttpClient.Builder().addInterceptor { chain ->
            val request = chain.request()
            assertEquals("POST", request.method)
            assertEquals("/api/v1/chat/model-routing", request.url.encodedPath)
            requests.incrementAndGet()
            Response.Builder().request(request).protocol(Protocol.HTTP_1_1).code(200).message("OK")
                .body("""{"mode":"manual","manualModelFileName":"local.gguf"}""".toResponseBody("application/json".toMediaType()))
                .build()
        }.build(),
        "http://127.0.0.1",
    )
}
