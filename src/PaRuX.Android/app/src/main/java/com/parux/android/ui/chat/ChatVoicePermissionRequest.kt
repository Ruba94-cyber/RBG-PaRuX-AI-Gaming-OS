package com.parux.android.ui.chat

internal class ChatVoicePermissionIntent(
    val screen: ChatVoicePermissionRequest,
    private val chatId: String,
    private val composerVisit: Any,
    private val client: Any,
) {
    fun matches(currentChat: String, currentComposer: Any, currentClient: Any?): Boolean =
        !screen.isRetired && chatId == currentChat && composerVisit === currentComposer && client === currentClient
}

/** One system dialog result belongs to one launch. Do not reuse its slot merely because the chat changed. */
internal class ChatVoicePermissionRequest {
    var isRetired = false
        private set
    private var pending: ChatVoicePermissionIntent? = null

    fun start(intent: ChatVoicePermissionIntent): Boolean {
        if (isRetired || pending != null || intent.screen !== this) return false
        pending = intent
        return true
    }

    fun consume(isCurrent: (ChatVoicePermissionIntent) -> Boolean): ChatVoicePermissionIntent? {
        val intent = pending
        pending = null
        return intent?.takeIf { !isRetired && isCurrent(it) }
    }

    fun discard(intent: ChatVoicePermissionIntent) {
        if (pending === intent) pending = null
    }

    fun retire() {
        isRetired = true
        pending = null
    }
}
