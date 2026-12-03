package com.parux.android.core.network

import java.io.BufferedReader
import java.io.IOException
import java.io.InputStreamReader
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.awaitClose
import kotlinx.coroutines.channels.trySendBlocking
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.callbackFlow
import kotlinx.coroutines.flow.flowOn
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.contentOrNull
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response

/** A content delta, or a terminal/control-plane event. */
sealed interface ChatStreamEvent {
    data class Delta(val text: String) : ChatStreamEvent
    data object Done : ChatStreamEvent
    data object Interrupted : ChatStreamEvent
    /** [failure] is set when the Core rejected the request with an HTTP error, so the UI can localize it. */
    data class Error(
        val message: String,
        val failure: com.parux.android.ui.chat.ChatServerFailure? = null
    ) : ChatStreamEvent
    data object SwitchedToUncensored : ChatStreamEvent
    data class RagSources(val files: List<String>) : ChatStreamEvent
    data class SkillSelected(val displayName: String, val mode: String) : ChatStreamEvent
    /**
     * This turn could not be served by the PC's local runtime and was answered by the cloud
     * provider the user configured as a fallback, so it left the device. The PC announces it before
     * the first token; Android has to show it, or the guarantee that using the fallback is always
     * visible would only hold on one of the two clients.
     */
    data class CloudFallback(val provider: String, val model: String, val reason: String?) : ChatStreamEvent
    /** Sanitized explanation of the exact text-model routing decision for this turn. */
    data class ModelRouted(
        val selectedModel: String?,
        val mode: String,
        val autoProfile: String?,
        val requiredIntelligence: Double?,
        val selectedIntelligence: Double?,
        val tokensPerSecond: Double?,
        val manualLock: Boolean,
        val reason: String?
    ) : ChatStreamEvent
}

/**
 * Streams /api/v1/chat/completions exactly the way the Windows Chat client does. Synthetic PaRuX
 * control-plane events are consumed before normal choices[0].delta.content frames. Conversation
 * and Project identities are added as Core control metadata: the Project id lives under a
 * reserved SkillParameters key that ChatProxy never serializes to the model provider, while
 * ConversationId is an existing server contract field. This keeps Android in the same bounded KV
 * cache scope as Windows without sending Project text or Windows state to the phone/model.
 */
class ChatStreamClient(private val okHttp: OkHttpClient, private val endpoint: String) {

    companion object {
        private const val PROJECT_SCOPE_PARAMETER = "__parux_project_scope"
        private const val MAX_ERROR_BODY_BYTES = 16L * 1024
    }

    private val json = Json { ignoreUnknownKeys = true }
    private var activeCall: Call? = null

    fun stream(
        request: ChatCompletionRequest,
        conversationId: String? = null,
        projectId: String? = null
    ): Flow<ChatStreamEvent> = callbackFlow {
        val base = PaRuXHttpClient.json
            .encodeToJsonElement(ChatCompletionRequest.serializer(), request)
            .jsonObject
        val fields = base.toMutableMap()
        conversationId?.trim()?.takeIf { it.isNotEmpty() }?.let {
            fields["conversationId"] = JsonPrimitive(it)
        }
        projectId?.trim()?.takeIf { it.isNotEmpty() }?.let {
            fields["skillParameters"] = JsonObject(mapOf(PROJECT_SCOPE_PARAMETER to JsonPrimitive(it)))
        }
        val body = JsonObject(fields).toString().toRequestBody("application/json".toMediaType())
        val httpRequest = Request.Builder()
            .url(endpoint.trimEnd('/') + "/api/v1/chat/completions")
            .post(body)
            .build()

        val call = okHttp.newCall(httpRequest)
        activeCall = call

        call.enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                if (call.isCanceled()) { close(); return }
                trySendBlocking(ChatStreamEvent.Interrupted)
                close()
            }

            override fun onResponse(call: Call, response: Response) {
                response.use { resp ->
                    if (!resp.isSuccessful) {
                        // Keep the Core's own reason (e.g. the runtime executable is missing): a bare
                        // "HTTP 503" gives the user nothing to act on. Bounded read; sanitized in ChatErrors.
                        val errorBody = try { resp.peekBody(MAX_ERROR_BODY_BYTES).string() } catch (_: Exception) { null }
                        val failure = com.parux.android.ui.chat.ChatErrors.serverFailure(resp.code, errorBody)
                        val fallback = com.parux.android.ui.chat.ChatErrors.forHttpStatus(
                            resp.code,
                            "PaRuX Server rejected the request (HTTP ${resp.code})" + (failure.detail?.let { ": $it" } ?: "."))
                        trySendBlocking(ChatStreamEvent.Error(fallback, failure))
                        close()
                        return
                    }
                    val source = resp.body?.byteStream()
                    if (source == null) {
                        trySendBlocking(ChatStreamEvent.Interrupted)
                        close()
                        return
                    }
                    try {
                        BufferedReader(InputStreamReader(source, Charsets.UTF_8)).use { reader ->
                            val completion = readChatSse(reader, call::isCanceled) { data ->
                                val modelRouted = extractModelRouted(data)
                                val ragSources = extractRagSources(data)
                                val skillSelected = extractSkillSelected(data)
                                val cloudFallback = parseCloudFallbackEvent(data)
                                val event: ChatStreamEvent? = when {
                                    modelRouted != null -> modelRouted
                                    cloudFallback != null -> cloudFallback
                                    isSwitchedToUncensoredEvent(data) -> ChatStreamEvent.SwitchedToUncensored
                                    ragSources != null -> ChatStreamEvent.RagSources(ragSources)
                                    skillSelected != null -> skillSelected
                                    else -> extractContent(data)?.let { fragment -> ChatStreamEvent.Delta(fragment) }
                                }
                                // This callback runs on OkHttp's worker thread, not the UI. A full
                                // channel applies backpressure rather than dropping text or terminal events.
                                event == null || trySendBlocking(event).isSuccess
                            }
                            if (!call.isCanceled()) when (completion) {
                                ChatSseCompletion.Done -> trySendBlocking(ChatStreamEvent.Done)
                                ChatSseCompletion.Interrupted -> trySendBlocking(ChatStreamEvent.Interrupted)
                                ChatSseCompletion.ConsumerClosed -> Unit
                            }
                        }
                        close()
                    } catch (e: Exception) {
                        if (!call.isCanceled()) trySendBlocking(ChatStreamEvent.Interrupted)
                        close()
                    }
                }
            }
        })

        awaitClose { call.cancel() }
    }.flowOn(Dispatchers.IO)

    fun cancel() {
        activeCall?.cancel()
        activeCall = null
    }

    private fun isSwitchedToUncensoredEvent(data: String): Boolean {
        val root = parseObject(data) ?: return false
        val marker = root["parux_event"]?.jsonPrimitive ?: return false
        return marker.isString && marker.content == "switched_uncensored"
    }

    private fun extractModelRouted(data: String): ChatStreamEvent.ModelRouted? {
        val root = parseObject(data) ?: return null
        if (root["parux_event"]?.jsonPrimitive?.contentOrNull != "model_routed") return null
        fun text(name: String): String? = root[name]?.jsonPrimitive?.contentOrNull
        fun number(name: String): Double? = text(name)?.toDoubleOrNull()
        val manualLock = text("manualLock")?.equals("true", ignoreCase = true) == true
        return ChatStreamEvent.ModelRouted(
            selectedModel = text("selectedModel"),
            mode = text("mode") ?: "auto",
            autoProfile = text("autoProfile"),
            requiredIntelligence = number("requiredIntelligence"),
            selectedIntelligence = number("selectedIntelligence"),
            tokensPerSecond = number("tokensPerSecond"),
            manualLock = manualLock,
            reason = text("reason")
        )
    }

    private fun extractRagSources(data: String): List<String>? {
        val root = parseObject(data) ?: return null
        val marker = root["parux_event"]?.jsonPrimitive ?: return null
        if (!marker.isString || marker.content != "rag_sources") return null
        val files = root["files"] as? JsonArray ?: return null
        return files.mapNotNull { it.jsonPrimitive.contentOrNull }
    }

    private fun extractSkillSelected(data: String): ChatStreamEvent.SkillSelected? {
        val root = parseObject(data) ?: return null
        val marker = root["parux_event"]?.jsonPrimitive ?: return null
        if (!marker.isString || marker.content != "skill_selected") return null
        val name = root["displayName"]?.jsonPrimitive?.contentOrNull ?: "General"
        val mode = root["mode"]?.jsonPrimitive?.contentOrNull ?: "auto"
        return ChatStreamEvent.SkillSelected(name, mode)
    }

    private fun extractContent(data: String): String? {
        val root = parseObject(data) ?: return null
        val choices = root["choices"] as? JsonArray ?: return null
        val first = choices.firstOrNull()?.jsonObject ?: return null
        val delta = first["delta"]?.jsonObject ?: return null
        val content = delta["content"] ?: return null
        return if (content.jsonPrimitive.isString) content.jsonPrimitive.content else null
    }

    private fun parseObject(data: String): JsonObject? =
        try { json.parseToJsonElement(data) as? JsonObject } catch (_: Exception) { null }
}

/**
 * Top-level and internal rather than a private method, so the one parser that decides whether a
 * user is told their turn left the device is directly testable. A missing provider or model name
 * degrades to a still-honest notice; it never degrades to no notice at all.
 */
internal fun parseCloudFallbackEvent(data: String): ChatStreamEvent.CloudFallback? {
    val root = try { Json.parseToJsonElement(data) as? JsonObject } catch (_: Exception) { null } ?: return null
    val marker = root["parux_event"] as? JsonPrimitive ?: return null
    if (!marker.isString || marker.content != "cloud_fallback") return null
    return ChatStreamEvent.CloudFallback(
        provider = (root["provider"] as? JsonPrimitive)?.contentOrNull?.takeIf { it.isNotBlank() } ?: "a cloud provider",
        model = (root["model"] as? JsonPrimitive)?.contentOrNull.orEmpty(),
        reason = (root["reason"] as? JsonPrimitive)?.contentOrNull
    )
}
