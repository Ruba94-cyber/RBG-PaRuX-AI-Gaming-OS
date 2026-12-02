package com.parux.android.ui.chat

/** Keep preview URL construction separate from untrusted server metadata. */
internal object ChatMediaResultPolicy {
    private val jobId = Regex("^[a-fA-F0-9]{32}$")
    private val imageTypes = setOf("image/png", "image/jpeg", "image/webp")
    private val videoTypes = setOf("video/mp4", "video/webm")

    fun isTerminal(status: String): Boolean = status in setOf("completed", "failed", "cancelled")

    fun previewKind(id: String, status: String, mime: String?): String? {
        if (!jobId.matches(id) || status != "completed") return null
        return when (mime?.lowercase(java.util.Locale.ROOT)) {
            in imageTypes -> "image"
            in videoTypes -> "video"
            else -> null
        }
    }

    fun mediaUrl(endpoint: String, id: String): String? =
        if (jobId.matches(id)) "${endpoint.trimEnd('/')}/api/v1/media/$id" else null
}
