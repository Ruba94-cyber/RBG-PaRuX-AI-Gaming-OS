package com.parux.android.core.network

import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import okhttp3.OkHttpClient
import okhttp3.Request
import okio.Buffer
import org.junit.Assert.*
import org.junit.Test

class ChatIncognitoRequestTest {
    private val endpoint = "https://paired.example"
    private val client = ChatStreamClient(OkHttpClient(), endpoint)
    private val messages = listOf(
        ChatCompletionMessage("user", "First private turn"),
        ChatCompletionMessage("assistant", "Private answer"),
        ChatCompletionMessage("user", "Follow-up in the same private session"),
    )

    @Test
    fun privateTurnUsesDedicatedEndpointAndNeverSendsAnyHistoryScope() {
        val request = ChatCompletionRequest(messages = messages, skillId = "shared-skill")
        val wire = client.buildRequest(request, "stored-id", "shared-project", incognito = true)
        val fields = json(wire)
        assertEquals("/api/v1/chat/incognito/completions", wire.url.encodedPath)
        assertEquals("true", fields["incognito"]?.jsonPrimitive?.content)
        assertEquals("false", fields["includeConversationHistory"]?.jsonPrimitive?.content)
        assertFalse(fields.containsKey("conversationId"))
        assertFalse(fields.containsKey("skillId"))
        assertFalse(fields.containsKey("skillParameters"))
        val decoded = PaRuXHttpClient.json.decodeFromString(ChatCompletionRequest.serializer(), fields.toString())
        assertEquals(messages, decoded.messages)
    }

    @Test
    fun savedTurnKeepsExistingHistoryProjectAndSkillWireShape() {
        val request = ChatCompletionRequest(messages = messages, skillId = "shared-skill")
        val wire = client.buildRequest(request, "stored-id", "shared-project", incognito = false)
        val fields = json(wire)
        assertEquals("/api/v1/chat/completions", wire.url.encodedPath)
        assertEquals("stored-id", fields["conversationId"]?.jsonPrimitive?.content)
        assertEquals("shared-project", fields["skillParameters"]?.jsonObject
            ?.get("__parux_project_scope")?.jsonPrimitive?.content)
        assertEquals("shared-skill", fields["skillId"]?.jsonPrimitive?.content)
        assertFalse(fields.containsKey("incognito"))
        assertFalse(fields.containsKey("includeConversationHistory"))
    }

    @Test
    fun onlyPrivatePromptBodiesAreMarkedNonReplayable() {
        val request = ChatCompletionRequest(messages = messages)
        val privateTurn = client.buildRequest(request, null, null, incognito = true)
        val savedTurn = client.buildRequest(request, "saved", null, incognito = false)
        val privateBody = requireNotNull(privateTurn.body)
        val ordinaryBody = requireNotNull(savedTurn.body)
        assertTrue(privateBody.isOneShot())
        assertFalse(ordinaryBody.isOneShot())
        assertEquals(ordinaryBody.contentType(), privateBody.contentType())
        assertEquals(privateBody.contentLength(), Buffer().also(privateBody::writeTo).size)
    }

    @Test
    fun privateRequestRejectsAttachmentsAndExplicitProvidersWithoutFallback() {
        val withImage = ChatCompletionRequest(messages = listOf(ChatCompletionMessage("user", "Image",
            listOf(ChatImageContent("example.png", "image/png", "AA==")))))
        assertThrows(IllegalArgumentException::class.java) {
            client.buildRequest(withImage, null, null, incognito = true)
        }
        assertThrows(IllegalArgumentException::class.java) {
            client.buildRequest(ChatCompletionRequest(model = "other", messages = messages), null, null, incognito = true)
        }
    }

    @Test
    fun olderCoreCannotAdvertisePrivateChatByOmittingCapability() {
        val legacy = PaRuXHttpClient.json.decodeFromString(ServerHealth.serializer(), """{"status":"ok"}""")
        val updated = PaRuXHttpClient.json.decodeFromString(ServerHealth.serializer(), """{"incognitoChat":true}""")
        assertFalse(legacy.incognitoChat)
        assertTrue(updated.incognitoChat)
    }

    private fun json(request: Request) = Buffer().let { sink ->
        requireNotNull(request.body).writeTo(sink)
        PaRuXHttpClient.json.parseToJsonElement(sink.readUtf8()).jsonObject
    }
}
