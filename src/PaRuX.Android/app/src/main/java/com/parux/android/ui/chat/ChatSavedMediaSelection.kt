package com.parux.android.ui.chat

/** Exact rendered cursor of a bounded ordinary saved-media list. A selection
 * epoch changes even when navigating away and back to the same job. */
internal class ChatSavedMediaSelection private constructor(
    private val visit: Any,
    private val composer: Any,
    private val cursor: Any,
    val conversationId: String,
    private val references: List<String>,
    private val index: Int,
    val jobId: String,
    client: Any,
) {
    private val client = java.lang.ref.WeakReference(client)

    fun isCurrent(state: ChatUiState, currentClient: Any?): Boolean =
        currentClient != null && client.get() === currentClient &&
            !state.incognito && !state.mediaSubmitting &&
            state.sharedRoutingVisit === visit && state.attachmentComposerVisit === composer &&
            state.current.id == conversationId && state.mediaHistoryConversation == conversationId &&
            state.mediaHistoryVisit === cursor && state.mediaHistoryReferences === references &&
            state.mediaHistoryIndex == index && references.getOrNull(index) == jobId

    fun nextIndex(state: ChatUiState, currentClient: Any?, delta: Int): Int? {
        if ((delta != -1 && delta != 1) || !isCurrent(state, currentClient)) return null
        return (index + delta).takeIf { i ->
            references.getOrNull(i)?.let(ChatMediaResultPolicy::validJobId) == true
        }
    }

    companion object {
        fun capture(state: ChatUiState, client: Any): ChatSavedMediaSelection? {
            val visit = state.sharedRoutingVisit ?: return null
            val cursor = state.mediaHistoryVisit ?: return null
            val refs = state.mediaHistoryReferences
            if (refs.size !in 1..64) return null
            val job = refs.getOrNull(state.mediaHistoryIndex)?.takeIf(ChatMediaResultPolicy::validJobId) ?: return null
            return ChatSavedMediaSelection(visit, state.attachmentComposerVisit, cursor, state.current.id,
                refs, state.mediaHistoryIndex, job, client).takeIf { it.isCurrent(state, client) }
        }
    }
}
