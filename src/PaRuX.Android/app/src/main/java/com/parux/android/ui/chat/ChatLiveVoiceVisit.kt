package com.parux.android.ui.chat

/** Identity-only ticket, never persisted. A replacement client at the same endpoint is a different visit. */
internal class ChatLiveVoiceVisit<Client : Any> private constructor(
    private val client: Client,
    private val chatId: String,
) {
    fun isCurrent(active: ChatLiveVoiceVisit<Client>?, currentClient: Client?, currentChat: String,
        incognito: Boolean, voiceEnabled: Boolean, gaming: Boolean): Boolean =
        active === this && currentClient === client && currentChat == chatId &&
            !incognito && voiceEnabled && !gaming

    companion object {
        fun <Client : Any> capture(client: Client?, chatId: String, incognito: Boolean,
            gaming: Boolean): ChatLiveVoiceVisit<Client>? =
            if (client == null || chatId.isBlank() || incognito || gaming) null
            else ChatLiveVoiceVisit(client, chatId)
    }
}
