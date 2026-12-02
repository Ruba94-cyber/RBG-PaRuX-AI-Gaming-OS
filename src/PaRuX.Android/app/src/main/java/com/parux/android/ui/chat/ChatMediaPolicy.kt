package com.parux.android.ui.chat

/** Pure admission rules shared by the composer and its ViewModel. */
internal object ChatMediaPolicy {
    fun canSubmit(connected: Boolean, incognito: Boolean, gaming: Boolean,
                  streaming: Boolean, voice: Boolean, submitting: Boolean): Boolean =
        connected && !incognito && !gaming && !streaming && !voice && !submitting

    fun validDraft(type: String, prompt: String, sourceImage: String?): Boolean =
        type in setOf("image", "video", "edit") && prompt.isNotBlank() &&
            (type != "edit" || !sourceImage.isNullOrBlank()) &&
            (type != "video" || prompt.trim().length <= 32000)
}
