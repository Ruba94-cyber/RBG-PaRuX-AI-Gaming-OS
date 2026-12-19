package com.parux.android.core.network

import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.SocketTimeoutException
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import org.junit.Assert.*
import org.junit.Test

class PaRuXHttpClientOneShotRoutingTest {
    @Test
    fun privatePromptIsNotRetriedAcrossRoutesAfterLanConnectionRefusal() {
        checkRouting(incognito = true)
    }

    @Test
    fun ordinaryPromptKeepsConfiguredTunnelFallbackAfterLanConnectionRefusal() {
        checkRouting(incognito = false)
    }

    private fun checkRouting(incognito: Boolean) {
        val loopback = InetAddress.getByName("127.0.0.1")
        ServerSocket(0, 1, loopback).use { fallback ->
            val closedLan = ServerSocket(0, 1, loopback).use { it.localPort }
            val lanUrl = "http://127.0.0.1:$closedLan"
            val tunnelUrl = "http://127.0.0.1:${fallback.localPort}"
            val router = EndpointRouter(lanUrl, tunnelUrl, probe = { false })
            val client = PaRuXHttpClient.createRoutedOkHttpClient(
                "test-device", RoutingTrustManager(null, null, null), router
            )
            val executor = Executors.newSingleThreadExecutor()
            fallback.soTimeout = 2_000
            try {
                val received = executor.submit<String?> {
                    try {
                        fallback.accept().use { socket ->
                            socket.soTimeout = 2_000
                            val reader = socket.getInputStream().bufferedReader(Charsets.US_ASCII)
                            val requestLine = reader.readLine()
                            val headers = generateSequence { reader.readLine() }.takeWhile { it.isNotEmpty() }.toList()
                            val length = headers.first { it.startsWith("Content-Length:", true) }.substringAfter(':').trim().toInt()
                            repeat(length) { check(reader.read() != -1) }
                            socket.getOutputStream().write(
                                "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n".toByteArray(Charsets.US_ASCII)
                            )
                            requestLine
                        }
                    } catch (_: SocketTimeoutException) {
                        null
                    }
                }
                val request = ChatStreamClient(client, lanUrl)
                    .buildRequest(
                        ChatCompletionRequest(messages = listOf(ChatCompletionMessage("user", "Synthetic turn"))),
                        null, null, incognito
                    )
                val outcome = runCatching { client.newCall(request).execute().use { it.code } }
                val fallbackRequest = received.get(5, TimeUnit.SECONDS)
                assertEquals(EndpointRouter.Route.TUNNEL, router.route.value)
                if (incognito) {
                    assertTrue("The original connection failure must reach the private caller", outcome.exceptionOrNull() is IOException)
                    assertNull("The alternate endpoint must receive no private request", fallbackRequest)
                } else {
                    assertEquals(204, outcome.getOrThrow().toInt())
                    assertEquals("POST /api/v1/chat/completions HTTP/1.1", fallbackRequest)
                }
            } finally {
                executor.shutdownNow()
            }
        }
    }
}
