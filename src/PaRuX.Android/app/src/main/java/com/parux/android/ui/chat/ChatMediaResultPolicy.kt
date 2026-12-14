package com.parux.android.ui.chat

import com.parux.android.ui.media.GalleryMediaFormat
import com.parux.android.ui.media.MobileMediaAvailability

/** Keep preview URL construction separate from untrusted server metadata. */
internal object ChatMediaResultPolicy {
    private val jobId = Regex("^[a-fA-F0-9]{32}$")

    fun validJobId(id: String): Boolean = jobId.matches(id) && id.any { it != '0' }

    fun validatedReferences(ids: List<String>): List<String> {
        val bounded = ids.take(64)
        return if (bounded.all(::validJobId)) bounded.distinct() else emptyList()
    }

    fun mostRecentReference(ids: List<String>): String? = validatedReferences(ids).firstOrNull()

    fun isTerminal(status: String): Boolean = status in setOf("completed", "failed", "cancelled")

    fun previewKind(id: String, status: String, mime: String?, availability: String? = null): String? {
        if (!validJobId(id) || status != "completed" ||
            MobileMediaAvailability.forStatus(status, availability) != MobileMediaAvailability.TRY_ON_DEMAND) return null
        return GalleryMediaFormat.fromType(mime)?.let { if (it.isVideo) "video" else "image" }
    }

    fun mediaUrl(endpoint: String, id: String): String? =
        if (validJobId(id)) "${endpoint.trimEnd('/')}/api/v1/media/$id" else null
}


/** A failed metadata lookup can retry only its exact saved-media selection and ordinary Chat visit. */
internal class ChatSavedMediaRetry private constructor(
    private val visit: Any,
    private val owner: UiConversation,
    private val references: List<String>,
    private val index: Int,
    private val id: String,
    client: Any,
) {
    private val client = java.lang.ref.WeakReference(client)
    val conversationId: String get() = owner.id

    fun jobIfCurrent(state: ChatUiState, currentClient: Any?): String? =
        id.takeIf {
            currentClient != null && client.get() === currentClient && state.sharedRoutingVisit === visit &&
                !state.incognito && !state.mediaSubmitting && state.current === owner &&
                state.mediaHistoryConversation == owner.id && state.mediaHistoryReferences === references &&
                state.mediaHistoryIndex == index && references.getOrNull(index) == id &&
                (state.mediaReceiptConversation != owner.id || state.mediaReceipt == null)
        }

    companion object {
        fun capture(state: ChatUiState, conversationId: String, id: String, client: Any): ChatSavedMediaRetry? {
            val visit = state.sharedRoutingVisit ?: return null
            if (state.current.id != conversationId || !ChatMediaResultPolicy.validJobId(id)) return null
            return ChatSavedMediaRetry(visit, state.current, state.mediaHistoryReferences,
                state.mediaHistoryIndex, id, client).takeIf { it.jobIfCurrent(state, client) != null }
        }
    }
}
