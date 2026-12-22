package com.parux.android.ui.chat

import java.time.Instant
import java.util.UUID
import com.parux.android.core.network.ChatAttachmentDoc
import com.parux.android.core.network.ChatMessageDoc
import com.parux.android.core.network.ConversationDoc

/** In-memory chat UI state. Converts to/from ConversationDoc for server sync. */
data class UiMessage(
    val id: String = UUID.randomUUID().toString(),
    val role: String,
    val content: String,
    val route: String? = null,
    val timestampUtc: String = Instant.now().toString(),
    val isStreaming: Boolean = false,
    val isError: Boolean = false,
    val imageAttachment: PendingImage? = null,
    val switchedToUncensored: Boolean = false,
    val ragSources: List<String> = emptyList(),
    val skillUsed: String? = null,
    /** Sanitized per-turn text model decision; never contains a Windows path. */
    val modelRouteLabel: String? = null,
    val modelRouteReason: String? = null,
    /** Set when local inference could not serve this turn and the configured cloud fallback did,
     *  meaning this one turn left the PC. Null for every ordinary local turn. */
    val cloudFallbackNotice: String? = null,
    /** Unconfirmed transport tail: visible in this session, never included in history or future model context. */
    val sessionOnly: Boolean = false
)

data class PendingImage(val fileName: String, val mediaType: String, val base64Data: String)

data class UiConversation(
    val id: String = UUID.randomUUID().toString(),
    val title: String = "New chat",
    val createdUtc: String = Instant.now().toString(),
    val updatedUtc: String = Instant.now().toString(),
    val messages: List<UiMessage> = emptyList(),
    val historyCreation: ChatHistoryCreation = ChatHistoryCreation(id, true)
)

/** The legacy whole-document PUT is safe only once, for a phone-created ID
 * that has not been used to request an independently created media anchor. */
class ChatHistoryCreation internal constructor(
    private val id: String,
    private var fresh: Boolean,
) {
    private var reviewed: RetainedHistoryRevision? = null

    internal fun remember(revision: RetainedHistoryRevision) {
        if (revision.id == id) { fresh = false; reviewed = revision }
    }

    /** Consume the exact predecessor before dispatch. A refusal or a lost
     * acknowledgement cannot turn into a claim on a newer shared document. */
    internal fun reserveAppend(expectedId: String, client: Any, visit: Any,
        prefix: List<UiMessage>): RetainedHistoryRevision? {
        val known = reviewed ?: return null
        if (!known.matches(expectedId, client, visit, prefix)) return null
        reviewed = null
        return known
    }
    internal fun reserve(expectedId: String): Boolean {
        if (!fresh || expectedId != id) return false
        fresh = false // A lost acknowledgement must not make an issued PUT new again.
        return true
    }

    internal fun retire() { fresh = false }
}

fun UiConversation.toDoc(): ConversationDoc = ConversationDoc(
    id = id,
    title = title,
    createdUtc = createdUtc,
    updatedUtc = updatedUtc,
    messages = messages.filter { !it.isStreaming && !it.sessionOnly }.map { m ->
        ChatMessageDoc(
            role = m.role,
            content = m.content,
            attachments = if (m.imageAttachment == null) emptyList() else listOf(
                ChatAttachmentDoc(
                    id = UUID.randomUUID().toString(),
                    fileName = m.imageAttachment.fileName,
                    mediaType = m.imageAttachment.mediaType,
                    localPath = "",
                    sizeBytes = 0
                )
            ),
            route = m.route,
            timestampUtc = m.timestampUtc,
            isError = m.isError
        )
    }
)

fun ConversationDoc.toUi(): UiConversation = UiConversation(
    id = id,
    historyCreation = ChatHistoryCreation(id, false),
    title = title,
    createdUtc = createdUtc,
    updatedUtc = updatedUtc,
    messages = messages.map { m ->
        UiMessage(
            role = m.role,
            content = m.content,
            route = m.route,
            timestampUtc = m.timestampUtc,
            isError = m.isError
        )
    }.toMutableList()
)

fun deriveTitle(conversation: UiConversation): String {
    val firstUser = conversation.messages.firstOrNull { it.role == "user" && !it.sessionOnly && it.content.isNotBlank() }
        ?: return "New chat"
    val flattened = firstUser.content.trim().replace(Regex("\\s+"), " ")
    return if (flattened.length > 48) flattened.take(48).trimEnd() + "…" else flattened
}

/** Mark both sides of the unfinished turn so the next complete save cannot publish its tail. */
internal fun UiConversation.retainInterruptedTurn(
    userId: String, assistantId: String, visibleText: String, isError: Boolean = true,
): UiConversation =
    copy(messages = messages.map { message ->
        when (message.id) {
            userId -> message.copy(sessionOnly = true)
            assistantId -> message.copy(content = visibleText, isStreaming = false, isError = isError, sessionOnly = true)
            else -> message
        }
    })

internal fun UiConversation.messagesForModel(): List<UiMessage> =
    messages.filter { !it.isStreaming && !it.isError && !it.sessionOnly }
