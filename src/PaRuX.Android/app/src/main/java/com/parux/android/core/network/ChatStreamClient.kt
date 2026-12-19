package com.parux.android.core.network

import java.io.IOException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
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
import okhttp3.CacheControl
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.MediaType.Companion.toMediaTypeOrNull
import okhttp3.Request
import okhttp3.RequestBody
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okio.BufferedSink

/** The reviewed request was refused before any call could be enqueued. */
internal class ChatStreamNotEnqueuedException : Exception()

internal typealias ReviewedChatEnqueue = (onHandoff: () -> Unit) -> Unit

/** A content delta, or a terminal/control-plane event. */
sealed interface ChatStreamEvent {
    data class Delta(val text: String) : ChatStreamEvent
    data object Done : ChatStreamEvent
    data object Interrupted : ChatStreamEvent
    data object StreamFailed : ChatStreamEvent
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
 * cache scope as Windows without changing the saved-chat wire contract. Incognito never
 * uses that route or sends a saved conversation, Project, or skill identity.
 */
class ChatStreamClient(private val okHttp: Call.Factory, private val endpoint: String) {

    companion object {
        private const val PROJECT_SCOPE_PARAMETER = "__parux_project_scope"
        private const val MAX_ERROR_BODY_BYTES = 16L * 1024
    }

    private var activeCall: Call? = null

    internal fun buildRequest(
        request: ChatCompletionRequest,
        conversationId: String?,
        projectId: String?,
        incognito: Boolean,
    ): Request {
        // Never translate a private media turn to a saved/public operation.
        require(!incognito || request.model == "local-default" && request.messages.all { it.images.isEmpty() })
        val base = PaRuXHttpClient.json
            .encodeToJsonElement(ChatCompletionRequest.serializer(), request)
            .jsonObject
        val fields = base.toMutableMap()
        if (incognito) {
            fields.remove("skillId")
            fields["incognito"] = JsonPrimitive(true)
            fields["includeConversationHistory"] = JsonPrimitive(false)
        }
        conversationId?.takeUnless { incognito }?.trim()?.takeIf { it.isNotEmpty() }?.let {
            fields["conversationId"] = JsonPrimitive(it)
        }
        projectId?.takeUnless { incognito }?.trim()?.takeIf { it.isNotEmpty() }?.let {
            fields["skillParameters"] = JsonObject(mapOf(PROJECT_SCOPE_PARAMETER to JsonPrimitive(it)))
        }
        val jsonBody = JsonObject(fields).toString().toRequestBody("application/json".toMediaType())
        // A private turn may already have reached local inference. Do not let
        // OkHttp replay its text after an ambiguous failure or HTTP follow-up.
        val body = if (incognito) object : RequestBody() {
            override fun contentType() = jsonBody.contentType()
            override fun contentLength() = jsonBody.contentLength()
            override fun isOneShot() = true
            override fun writeTo(sink: BufferedSink) = jsonBody.writeTo(sink)
        } else jsonBody
        val path = if (incognito) "/api/v1/chat/incognito/completions" else "/api/v1/chat/completions"
        return Request.Builder()
            .url(endpoint.trimEnd('/') + path)
            .apply { if (incognito) cacheControl(CacheControl.Builder().noCache().noStore().build()) }
            .post(body)
            .build()
    }

    fun stream(
        request: ChatCompletionRequest,
        conversationId: String? = null,
        projectId: String? = null,
        incognito: Boolean = false,
    ): Flow<ChatStreamEvent> = streamCall(request, conversationId, projectId, incognito, null)

    internal fun streamReviewed(
        request: ChatCompletionRequest,
        conversationId: String?,
        projectId: String?,
        incognito: Boolean,
        enqueueIfCurrent: (ReviewedChatEnqueue) -> Boolean,
    ): Flow<ChatStreamEvent> = streamCall(request, conversationId, projectId, incognito, enqueueIfCurrent)

    private fun streamCall(
        request: ChatCompletionRequest,
        conversationId: String?,
        projectId: String?,
        incognito: Boolean,
        enqueueIfCurrent: ((ReviewedChatEnqueue) -> Boolean)?,
    ): Flow<ChatStreamEvent> = callbackFlow {
        fun createCall() = okHttp.newCall(buildRequest(request, conversationId, projectId, incognito))
        val call = if (enqueueIfCurrent == null) createCall() else withContext(Dispatchers.IO) { createCall() }

        val callback = object : Callback {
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
                    // A private success must be a fresh, non-cacheable SSE response matching
                    // the dedicated Core contract. Never expose an ambiguous body as a private turn.
                    if (incognito && !isPrivateStreamResponse(resp)) {
                        trySendBlocking(ChatStreamEvent.StreamFailed)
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
                        val completion = readChatSse(source, call::isCanceled, incognito = incognito) { frame ->
                            val modelRouted = extractModelRouted(frame)
                            val ragSources = extractRagSources(frame)
                            val skillSelected = extractSkillSelected(frame)
                            val cloudFallback = parseCloudFallbackObject(frame)
                            val event: ChatStreamEvent? = when {
                                modelRouted != null -> modelRouted
                                cloudFallback != null -> cloudFallback
                                isSwitchedToUncensoredEvent(frame) -> ChatStreamEvent.SwitchedToUncensored
                                ragSources != null -> ChatStreamEvent.RagSources(ragSources)
                                skillSelected != null -> skillSelected
                                else -> extractContent(frame)?.let { fragment -> ChatStreamEvent.Delta(fragment) }
                            }
                            // This callback runs on OkHttp's worker thread, not the UI. A full
                            // channel applies backpressure rather than dropping text or terminal events.
                            event == null || trySendBlocking(event).isSuccess
                        }
                        if (!call.isCanceled()) when (completion) {
                            ChatSseCompletion.Done -> trySendBlocking(ChatStreamEvent.Done)
                            ChatSseCompletion.Interrupted -> trySendBlocking(ChatStreamEvent.Interrupted)
                            ChatSseCompletion.Failed -> trySendBlocking(ChatStreamEvent.StreamFailed)
                            ChatSseCompletion.ConsumerClosed -> Unit
                        }
                        close()
                    } catch (e: Exception) {
                        if (!call.isCanceled()) trySendBlocking(ChatStreamEvent.Interrupted)
                        close()
                    }
                }
            }
        }

        // Reviewed work returns to the collecting UI dispatcher after request construction.
        // The synchronous handoff keeps the paired credential and exact current UI admission together.
        fun enqueue(onHandoff: () -> Unit) {
            if (enqueueIfCurrent != null) coroutineContext.ensureActive()
            onHandoff()
            activeCall = call
            call.enqueue(callback)
        }
        if (enqueueIfCurrent == null) enqueue {}
        else if (!enqueueIfCurrent(::enqueue)) {
            close(ChatStreamNotEnqueuedException())
            return@callbackFlow
        }
        awaitClose { call.cancel() }
    }.let { flow -> if (enqueueIfCurrent == null) flow.flowOn(Dispatchers.IO) else flow }

    fun cancel() {
        activeCall?.cancel()
        activeCall = null
    }

    private fun isPrivateStreamResponse(response: Response): Boolean {
        if (response.code != 200 || response.cacheResponse != null || response.priorResponse != null
            || !response.cacheControl.noStore) return false
        val media = response.headers.values("Content-Type").singleOrNull()?.toMediaTypeOrNull()
        return media?.type == "text" && media.subtype == "event-stream"
    }

    private fun isSwitchedToUncensoredEvent(root: JsonObject): Boolean {
        val marker = root["parux_event"]?.jsonPrimitive ?: return false
        return marker.isString && marker.content == "switched_uncensored"
    }

    private fun extractModelRouted(root: JsonObject): ChatStreamEvent.ModelRouted? {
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

    private fun extractRagSources(root: JsonObject): List<String>? {
        val marker = root["parux_event"]?.jsonPrimitive ?: return null
        if (!marker.isString || marker.content != "rag_sources") return null
        val files = root["files"] as? JsonArray ?: return null
        return files.mapNotNull { it.jsonPrimitive.contentOrNull }
    }

    private fun extractSkillSelected(root: JsonObject): ChatStreamEvent.SkillSelected? {
        val marker = root["parux_event"]?.jsonPrimitive ?: return null
        if (!marker.isString || marker.content != "skill_selected") return null
        val name = root["displayName"]?.jsonPrimitive?.contentOrNull ?: "General"
        val mode = root["mode"]?.jsonPrimitive?.contentOrNull ?: "auto"
        return ChatStreamEvent.SkillSelected(name, mode)
    }

    private fun extractContent(root: JsonObject): String? {
        val choices = root["choices"] as? JsonArray ?: return null
        val first = choices.firstOrNull()?.jsonObject ?: return null
        val delta = first["delta"]?.jsonObject ?: return null
        val content = delta["content"] ?: return null
        return if (content.jsonPrimitive.isString) content.jsonPrimitive.content else null
    }

}

/**
 * Top-level and internal rather than a private method, so the one parser that decides whether a
 * user is told their turn left the device is directly testable. A missing provider or model name
 * degrades to a still-honest notice; it never degrades to no notice at all.
 */
internal fun parseCloudFallbackEvent(data: String): ChatStreamEvent.CloudFallback? {
    val root = try { Json.parseToJsonElement(data) as? JsonObject } catch (_: Exception) { null } ?: return null
    return parseCloudFallbackObject(root)
}

private fun parseCloudFallbackObject(root: JsonObject): ChatStreamEvent.CloudFallback? {
    val marker = root["parux_event"] as? JsonPrimitive ?: return null
    if (!marker.isString || marker.content != "cloud_fallback") return null
    return ChatStreamEvent.CloudFallback(
        provider = (root["provider"] as? JsonPrimitive)?.contentOrNull?.takeIf { it.isNotBlank() } ?: "a cloud provider",
        model = (root["model"] as? JsonPrimitive)?.contentOrNull.orEmpty(),
        reason = (root["reason"] as? JsonPrimitive)?.contentOrNull
    )
}
