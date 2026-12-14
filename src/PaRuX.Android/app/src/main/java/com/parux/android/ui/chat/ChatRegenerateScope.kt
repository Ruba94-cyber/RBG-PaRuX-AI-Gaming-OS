package com.parux.android.ui.chat

/** Retired when Chat leaves composition; an old control cannot borrow a new visit. */
internal class ChatRegenerateVisit {
    var active = true
        private set
    fun retire() { active = false }
}

/** Exact reply and adjacent prompt shown when the companion offered Regenerate. */
internal class ChatRegenerateScope private constructor(
    private val conversation: UiConversation,
    private val incognito: Boolean,
    private val client: Any,
    private val prompt: UiMessage,
    private val visit: ChatRegenerateVisit,
) {
    fun routeIsCurrent(privateMode: Boolean, currentClient: Any?): Boolean =
        visit.active && privateMode == incognito && currentClient === client

    fun currentPrompt(state: ChatUiState, currentClient: Any?): UiMessage? =
        prompt.takeIf {
            state.current === conversation && routeIsCurrent(state.incognito, currentClient) &&
                !state.isStreaming && !state.mediaSubmitting && !state.isMutatingHistory
        }

    companion object {
        fun capture(state: ChatUiState, client: Any?, reply: UiMessage, visit: ChatRegenerateVisit): ChatRegenerateScope? {
            if (!visit.active || client == null || state.isStreaming || state.mediaSubmitting || state.isMutatingHistory ||
                reply.role != "assistant" || reply.isStreaming || reply.content.isBlank()) return null
            val messages = state.current.messages
            if (messages.lastOrNull() !== reply) return null
            val prompt = messages.getOrNull(messages.lastIndex - 1)?.takeIf { it.role == "user" } ?: return null
            if (state.incognito && prompt.imageAttachment != null) return null
            return ChatRegenerateScope(state.current, state.incognito, client, prompt, visit)
        }
    }
}
