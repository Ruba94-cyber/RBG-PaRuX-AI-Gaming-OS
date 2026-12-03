package com.parux.android.ui.media

import java.util.Locale

/** Core result format, independent of the workflow that produced it. */
internal enum class GalleryMediaFormat(val mime: String, val extension: String, val isVideo: Boolean) {
    PNG("image/png", "png", false),
    JPEG("image/jpeg", "jpg", false),
    WEBP("image/webp", "webp", false),
    MP4("video/mp4", "mp4", true),
    WEBM("video/webm", "webm", true);

    fun matchingName(safeName: String): String {
        val supplied = safeName.substringAfterLast('.', "").lowercase(Locale.ROOT)
        if (supplied == extension || (this == JPEG && supplied == "jpeg")) return safeName
        val stem = safeName.substringBeforeLast('.').ifBlank { "parux-media" }
        return "$stem.$extension"
    }

    companion object {
        fun fromType(type: String?): GalleryMediaFormat? {
            val mediaType = type?.substringBefore(';')?.trim()?.lowercase(Locale.ROOT) ?: return null
            return entries.firstOrNull { it.mime == mediaType }
        }

        /** No Android destination/grant should exist until the declared types agree. */
        fun forDownload(storedType: String?, responseTypes: List<String>): GalleryMediaFormat? {
            val stored = fromType(storedType) ?: return null
            if (responseTypes.isEmpty()) return stored
            return stored.takeIf { responseTypes.size == 1 && fromType(responseTypes.single()) == stored }
        }
    }
}
