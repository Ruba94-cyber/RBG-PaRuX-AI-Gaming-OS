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
