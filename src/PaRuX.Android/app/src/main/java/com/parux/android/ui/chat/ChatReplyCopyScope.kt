package com.parux.android.ui.chat

/** Exact ordinary reply shown when PaRuX offered its explicit Copy action. */
internal class ChatReplyCopyScope private constructor(
    private val visit: Any,
    private val route: Any?,
    private val conversationId: String,
    private val reply: UiMessage,
) {
    fun copyIfCurrent(state: ChatUiState, currentRoute: Any?, write: (String) -> Unit): Boolean {
        if (state.incognito || state.sharedRoutingVisit !== visit || currentRoute !== route ||
            state.current.id != conversationId || state.current.messages.none { it === reply }) return false
        write(reply.content)
        return true
    }

    companion object {
        fun capture(state: ChatUiState, route: Any?, reply: UiMessage): ChatReplyCopyScope? {
            val visit = state.sharedRoutingVisit ?: return null
            if (state.incognito || reply.role == "user" || reply.isStreaming || reply.content.isBlank()) return null
            return ChatReplyCopyScope(visit, route, state.current.id, reply)
        }
    }
}
