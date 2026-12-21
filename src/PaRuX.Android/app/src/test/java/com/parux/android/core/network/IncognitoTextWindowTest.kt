package com.parux.android.core.network

import kotlinx.serialization.json.jsonObject
import okhttp3.OkHttpClient
import okio.Buffer
import org.junit.Assert.*
import org.junit.Test

class IncognitoTextWindowTest {
    private val client = ChatStreamClient(OkHttpClient(), "https://paired.example")
    private fun pair(index: Int) = listOf(ChatCompletionMessage("user", "question-$index"),
        ChatCompletionMessage("assistant", "answer-$index"))
    private fun verifyWire(fitted: IncognitoTextWindow): ByteArray {
        val request = client.buildRequest(fitted.request, "retained", "project", true)
        val wire = Buffer()
        request.body!!.writeTo(wire)
        val bytes = wire.readByteArray()
        assertEquals(request.body!!.contentLength(), bytes.size.toLong())
        assertEquals("/api/v1/chat/incognito/completions", request.url.encodedPath)
        assertTrue(request.body!!.isOneShot())
        val raw = bytes.toString(Charsets.UTF_8)
        val fields = PaRuXHttpClient.json.parseToJsonElement(raw).jsonObject
        assertEquals(setOf("model", "messages", "stream", "incognito", "includeConversationHistory"), fields.keys)
        assertEquals(fitted.request, PaRuXHttpClient.json.decodeFromString(ChatCompletionRequest.serializer(), raw))
        return bytes
    }

    @Test fun overMessageLimitKeepsNewestPairsAndEntireLocalTranscript() {
        val history = (0..70).flatMap(::pair).toMutableList()
        val before = history.toList()
        val fitted = IncognitoTextWindow.prepare("system exact", history, "new private prompt")!!
        assertEquals(before, history)
        assertEquals(128, fitted.request.messages.size)
        assertEquals(ChatCompletionMessage("system", "system exact"), fitted.request.messages.first())
        assertEquals(pair(8), fitted.request.messages.subList(1, 3))
        assertEquals(ChatCompletionMessage("user", "new private prompt"), fitted.request.messages.last())
        assertTrue(fitted.omittedEarlierPairs)
        assertTrue(verifyWire(fitted).size <= 256 * 1024)
    }

    @Test fun exactByteBoundaryIncludesEscapingMultibyteAndSystem() {
        val history = pair(3)
        val text = "ö🙂\n\"\\"
        val small = IncognitoTextWindow.prepare("ordine", history, text)!!
        val remaining = 256 * 1024 - verifyWire(small).size
        val atLimit = text + "x".repeat(remaining)
        val exact = IncognitoTextWindow.prepare("ordine", history, atLimit)!!
        assertFalse(exact.omittedEarlierPairs)
        assertEquals(256 * 1024, verifyWire(exact).size)
        val above = IncognitoTextWindow.prepare("ordine", history, atLimit + "x")!!
        assertTrue(above.omittedEarlierPairs)
        assertEquals(listOf(ChatCompletionMessage("system", "ordine"),
            ChatCompletionMessage("user", atLimit + "x")), above.request.messages)
        val empty = IncognitoTextWindow.prepare(null, emptyList(), text)!!
        val lone = text + "x".repeat(256 * 1024 - verifyWire(empty).size)
        assertEquals(256 * 1024, verifyWire(IncognitoTextWindow.prepare(null, emptyList(), lone)!!).size)
        assertNull(IncognitoTextWindow.prepare(null, history, lone + "x"))
    }

    @Test fun largeRecentPairDoesNotRecruitOlderContextAroundIt() {
        val history = pair(0) + listOf(ChatCompletionMessage("user", "large"),
            ChatCompletionMessage("assistant", "€".repeat(90_000))) + pair(2)
        val fitted = IncognitoTextWindow.prepare(null, history, "current")!!
        assertEquals(pair(2) + ChatCompletionMessage("user", "current"), fitted.request.messages)
        assertTrue(fitted.omittedEarlierPairs)
        verifyWire(fitted)
    }

    @Test fun malformedHistoryCannotBeSubmittedAsAcknowledgedPairs() {
        assertNull(IncognitoTextWindow.prepare(null, pair(0).dropLast(1), "current"))
        assertNull(IncognitoTextWindow.prepare(null, pair(0).reversed() + pair(1), "current"))
        val attachment = ChatImageContent("test", "image/png", "AA==")
        assertNull(IncognitoTextWindow.prepare(null, pair(0).map { it.copy(images = listOf(attachment)) }, "current"))
        val fitted = IncognitoTextWindow.prepare(null, pair(0), "current")!!
        assertFalse(fitted.omittedEarlierPairs)
        assertEquals(pair(0) + ChatCompletionMessage("user", "current"), fitted.request.messages)
        verifyWire(fitted)
    }

    @Test fun overLimitTransportNeverFallsBackButOrdinaryRemainsCompatible() {
        val huge = ChatCompletionRequest(messages = (0..70).flatMap(::pair) + ChatCompletionMessage("user", "current"))
        assertThrows(IllegalArgumentException::class.java) {
            client.buildRequest(huge, "retain", "project", true)
        }
        val ordinary = client.buildRequest(huge, "retain", "project", false)
        val body = Buffer().also { ordinary.body!!.writeTo(it) }.readUtf8()
        assertEquals("/api/v1/chat/completions", ordinary.url.encodedPath)
        assertTrue(body.contains("\"conversationId\":\"retain\""))
        assertTrue(body.contains("\"__parux_project_scope\":\"project\""))
        assertFalse(body.contains("\"incognito\""))
    }
}
