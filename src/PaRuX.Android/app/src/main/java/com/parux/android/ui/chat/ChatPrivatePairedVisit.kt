package com.parux.android.ui.chat

/** Private transcript custody follows the exact paired client publication, never a reused token or address. */
internal class ChatPrivatePairedVisit<Client : Any>(initial: Client?) {
    @Volatile private var observed = initial

    // Only the owning ViewModel observes publications. A different instance also
    // covers a conflated forget/re-pair; an offline route on this client is not a replacement.
    fun observe(client: Client?): Boolean {
        if (client === observed) return false
        observed = client
        return true
    }

    fun admits(client: Client?): Boolean = client != null && client === observed
}

/** Immutable UI custody captured with the private conversation, not with a render or request.
 * A truly neutral unpaired draft is distinct from a paired visit whose weak owner was retired. */
class ChatPrivateDisplayVisit internal constructor(client: Any?) {
    private val clientReference = client?.let { java.lang.ref.WeakReference(it) }

    internal fun allows(currentClient: Any?): Boolean = if (clientReference == null) {
        currentClient == null
    } else {
        currentClient != null && clientReference.get() === currentClient
    }
}

/** A private field callback may only act during the composition that displayed it. */
internal class ChatPrivateComposerVisit {
    private var active = true
    fun retire() { active = false }
    fun admits() = active
}

/** A Stop control from a retired screen or an earlier turn cannot cancel its successor. */
internal class ChatStopVisit {
    private var active = true
    fun retire() { active = false }
    fun admits() = active
}

internal class ChatStopScope private constructor(
    private val visit: ChatStopVisit,
    private val client: Any,
    private val incognito: Boolean,
    private val composer: Any,
    private val route: Any,
    private val conversationId: String,
    private val userId: String,
    private val assistantId: String,
) {
    fun isCurrent(state: ChatUiState, currentClient: Any?): Boolean {
        if (!visit.admits() || currentClient !== client || state.incognito != incognito ||
            state.attachmentComposerVisit !== composer || state.current.id != conversationId ||
            route !== ownedRoute(state, client)) return false
        val turn = streamingTurn(state) ?: return false
        return turn.first == userId && turn.second == assistantId
    }

    companion object {
        fun capture(state: ChatUiState, client: Any?, visit: ChatStopVisit): ChatStopScope? {
            if (!visit.admits() || client == null) return null
            val route = ownedRoute(state, client) ?: return null
            val (user, assistant) = streamingTurn(state) ?: return null
            return ChatStopScope(visit, client, state.incognito, state.attachmentComposerVisit, route, state.current.id, user, assistant)
        }

        private fun ownedRoute(state: ChatUiState, client: Any): Any? =
            if (state.incognito) state.privateDisplayVisit?.takeIf { it.allows(client) }
            else state.sharedRoutingVisit?.takeIf { state.ordinaryDisplayClient?.get() === client }

        private fun streamingTurn(state: ChatUiState): Pair<String, String>? {
            if (!state.isStreaming) return null
            val messages = state.current.messages
            val assistant = messages.lastOrNull()?.takeIf { it.role == "assistant" && it.isStreaming } ?: return null
            val user = messages.getOrNull(messages.lastIndex - 1)?.takeIf { it.role == "user" } ?: return null
            return user.id to assistant.id
        }
    }
}

/** One ordinary media dialog; never use its callbacks for a later composer or pairing. */
internal class ChatMediaDialogScope private constructor(
    private val client: Any,
    val conversationId: String,
    private val route: Any,
    private val composer: Any,
) {
    private var active = true
    fun retire() { active = false }
    fun matchesRoute(state: ChatUiState, currentClient: Any?): Boolean =
        !state.incognito && currentClient === client && state.ordinaryDisplayClient?.get() === client &&
            state.sharedRoutingVisit === route && state.attachmentComposerVisit === composer &&
            state.current.id == conversationId

    fun isCurrent(state: ChatUiState, currentClient: Any?): Boolean = active && matchesRoute(state, currentClient)

    companion object {
        fun capture(state: ChatUiState, client: Any?): ChatMediaDialogScope? {
            val route = state.sharedRoutingVisit ?: return null
            return ChatMediaDialogScope(client ?: return null, state.current.id, route, state.attachmentComposerVisit)
                .takeIf { it.isCurrent(state, client) }
        }
    }
}
