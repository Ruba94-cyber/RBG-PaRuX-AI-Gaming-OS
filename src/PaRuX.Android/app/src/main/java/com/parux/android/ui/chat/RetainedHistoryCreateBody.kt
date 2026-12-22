package com.parux.android.ui.chat

import com.parux.android.core.network.ConversationDocument
import com.parux.android.core.network.ConversationUpsertRequest
import com.parux.android.core.network.RetainedTextAppendReceipt
import com.parux.android.core.network.RetainedTextAppendRequest
import java.security.MessageDigest
import kotlinx.serialization.json.Json
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.RequestBody
import okhttp3.RequestBody.Companion.toRequestBody
import okio.BufferedSink
import retrofit2.Response

/** Never replay an ambiguously delivered legacy creation through a different route. */
internal fun retainedHistoryCreateBody(json: Json, request: ConversationUpsertRequest): RequestBody {
    return oneShotHistoryBody(json.encodeToString(ConversationUpsertRequest.serializer(), request))
}

private fun oneShotHistoryBody(payload: String): RequestBody {
    val body = payload.toRequestBody("application/json".toMediaType())
    return object : RequestBody() {
        override fun contentType() = body.contentType()
        override fun contentLength() = body.contentLength()
        override fun isOneShot() = true
        override fun writeTo(sink: BufferedSink) = body.writeTo(sink)
    }
}


internal class RetainedHistoryRevision private constructor(
    val id: String,
    private val digest: String,
    private val client: Any,
    private val visit: Any,
    private val messages: List<UiMessage>,
) {
    internal fun matches(identity: String, owner: Any, epoch: Any, prefix: List<UiMessage>): Boolean =
        id == identity && client === owner && visit === epoch && messages.size == prefix.size &&
            messages.indices.all { messages[it] === prefix[it] }

    internal fun body(json: Json, userText: String, assistantText: String): RequestBody? {
        if (!bounded(userText) || !bounded(assistantText)) return null
        val request = RetainedTextAppendRequest(Mode, id, digest, userText, assistantText)
        // No documentJson member: even a legacy server that no longer advertises
        // this mode cannot interpret this as a whole-document upsert.
        return oneShotHistoryBody(json.encodeToString(RetainedTextAppendRequest.serializer(), request))
    }

    internal fun accept(reply: RetainedTextAppendReceipt, successor: List<UiMessage>): RetainedHistoryRevision? =
        if (reply.mode == Mode && reply.id == id && reply.documentSha256 != digest &&
            reply.documentSha256.length == 64 && reply.documentSha256.all { it in "0123456789ABCDEF" })
            RetainedHistoryRevision(id, reply.documentSha256, client, visit, successor.toList())
        else null

    companion object {
        private const val Mode = "retained-text-v1"
        private const val Header = "X-PaRuX-Retained-History-Write"
        private const val MaxDocument = 8 * 1024 * 1024
        private val hex = "0123456789ABCDEF"
        private fun bounded(value: String): Boolean =
            value.isNotBlank() && value.length <= 32_768 && Charsets.UTF_8.newEncoder().canEncode(value) &&
                value.toByteArray(Charsets.UTF_8).size <= 32_768

        /** Only use after a privacy- and identity-validated ordinary document was accepted. */
        fun observed(reply: Response<ConversationDocument>, conversation: UiConversation,
            client: Any, visit: Any): RetainedHistoryRevision? {
            val header = reply.headers().values(Header)
            if (!reply.isSuccessful || header.singleOrNull() != Mode) return null
            val doc = reply.body() ?: return null
            if (doc.id != conversation.id || doc.documentJson.length > MaxDocument) return null
            val bytes = doc.documentJson.toByteArray(Charsets.UTF_8)
            if (bytes.size > MaxDocument) return null
            val digest = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") {
                val octet = it.toInt() and 0xff
                "" + hex[octet ushr 4] + hex[octet and 15]
            }
            return RetainedHistoryRevision(conversation.id, digest, client, visit,
                conversation.messages.filter { !it.sessionOnly && !it.isStreaming })
        }
    }
}
