package com.parux.android.ui.chat

import java.lang.ref.WeakReference

/** Local composer selection only. An absent paired route is valid only while still absent. */
internal class ChatAttachmentPickerScope private constructor(
    private val picker: ChatAttachmentPickerVisit,
    private val ordinaryVisit: Any,
    private val composerVisit: Any,
    private val chatId: String,
    client: Any?,
) {
    private val paired = client?.let(::WeakReference)

    fun belongsTo(owner: ChatAttachmentPickerVisit): Boolean = picker === owner

    fun matches(state: ChatUiState, client: Any?, ownsPairedClient: Boolean): Boolean =
        picker.active && !state.incognito && state.sharedRoutingVisit === ordinaryVisit &&
            state.attachmentComposerVisit === composerVisit && state.current.id == chatId &&
            (if (paired == null) client == null else client != null && ownsPairedClient && paired.get() === client)

    companion object {
        fun capture(picker: ChatAttachmentPickerVisit, state: ChatUiState, client: Any?, ownsPairedClient: Boolean):
            ChatAttachmentPickerScope? {
            val ordinaryVisit = state.sharedRoutingVisit ?: return null
            return ChatAttachmentPickerScope(picker, ordinaryVisit, state.attachmentComposerVisit, state.current.id, client)
                .takeIf { it.matches(state, client, ownsPairedClient) }
        }
    }
}

/** Keep one outstanding result until the launcher responds; do not assign an older response to a newer pick. */
internal class ChatAttachmentPickerVisit {
    var active = true
        private set
    private var outstanding: ChatAttachmentPickerScope? = null
    private var requestGeneration = 0L

    fun start(scope: ChatAttachmentPickerScope): Boolean {
        if (!active || outstanding != null || !scope.belongsTo(this)) return false
        requestGeneration++
        outstanding = scope
        return true
    }

    fun discard(scope: ChatAttachmentPickerScope) {
        if (outstanding === scope) outstanding = null
    }

    fun retire() {
        active = false
        outstanding = null
    }

    fun <T> consume(isCurrent: (ChatAttachmentPickerScope) -> Boolean, read: (() -> T?)?): ReadResult<T>? {
        val scope = outstanding
        val acceptedGeneration = requestGeneration
        outstanding = null
        if (!active || scope == null || read == null || !isCurrent(scope)) return null
        val value = read()
        if (!active || acceptedGeneration != requestGeneration || !isCurrent(scope)) return null
        return ReadResult(scope, value)
    }

    data class ReadResult<T>(val scope: ChatAttachmentPickerScope, val value: T?)
}

internal data class ScopedPendingChatImage(val value: PendingImage, val scope: ChatAttachmentPickerScope)
