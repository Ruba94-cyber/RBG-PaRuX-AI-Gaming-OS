package com.parux.android.core.network

import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonObject

/** Bound only the outgoing private text request. The caller retains the full in-memory transcript. */
internal data class IncognitoTextWindow(
    val request: ChatCompletionRequest,
    val omittedEarlierPairs: Boolean,
) {
    companion object {
        // Match IncognitoChatEndpoint's existing request admission, not a model context/token claim.
        const val MaximumMessages = 128
        const val MaximumBodyBytes = 256 * 1024

        fun prepare(
            instruction: String?,
            history: List<ChatCompletionMessage>,
            prompt: String,
        ): IncognitoTextWindow? {
            val system = instruction?.takeIf { it.isNotBlank() }?.let { ChatCompletionMessage("system", it) }
            val current = ChatCompletionMessage("user", prompt)
            if (prompt.length > MaximumBodyBytes || (instruction?.length ?: 0) > MaximumBodyBytes)
                return null
            val minimum = listOfNotNull(system, current)
            val bare = ChatCompletionRequest(messages = minimum)
            val bareBytes = encodeChatRequest(bare, null, null, true).toByteArray(Charsets.UTF_8).size
            if (bareBytes > MaximumBodyBytes) return null
            val recent = ArrayDeque<ChatCompletionMessage>()
            var bytes = bareBytes
            var start = history.size
            fun messageBytes(message: ChatCompletionMessage): Int? =
                message.takeIf { it.images.isEmpty() && it.content.length <= MaximumBodyBytes }?.let {
                    PaRuXHttpClient.json.encodeToJsonElement(ChatCompletionMessage.serializer(), it)
                        .toString().toByteArray(Charsets.UTF_8).size
                }
            // The complete transcript comes from confirmed text pairs only. Do not repair
            // malformed history by pretending a partial pair was already acknowledged.
            if (start % 2 != 0) return null
            while (start >= 2 && minimum.size + recent.size + 2 <= MaximumMessages) {
                val user = history[start - 2]
                val assistant = history[start - 1]
                if (user.role != "user" || assistant.role != "assistant" ||
                    user.images.isNotEmpty() || assistant.images.isNotEmpty()) return null
                val userBytes = messageBytes(user) ?: break
                val assistantBytes = messageBytes(assistant) ?: break
                val nextBytes = bytes + userBytes + assistantBytes + 2 // JSON array separators.
                if (nextBytes > MaximumBodyBytes) break
                recent.addFirst(assistant)
                recent.addFirst(user)
                start -= 2
                bytes = nextBytes
            }
            // Only a prefix of actual complete pairs may be omitted.
            for (index in 0 until start step 2)
                if (history[index].role != "user" || history[index + 1].role != "assistant" ||
                    history[index].images.isNotEmpty() || history[index + 1].images.isNotEmpty()) return null
            val fitted = bare.copy(messages = buildList {
                system?.let { add(it) }
                addAll(recent)
                add(current)
            })
            if (encodeChatRequest(fitted, null, null, true).toByteArray(Charsets.UTF_8).size != bytes)
                return null
            return IncognitoTextWindow(fitted, start != 0)
        }
    }
}

internal fun encodeChatRequest(
    request: ChatCompletionRequest,
    conversationId: String?,
    projectId: String?,
    incognito: Boolean,
): String {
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
        fields["skillParameters"] = JsonObject(mapOf(ChatStreamClient.PROJECT_SCOPE_PARAMETER to JsonPrimitive(it)))
    }
    return JsonObject(fields).toString()
}
