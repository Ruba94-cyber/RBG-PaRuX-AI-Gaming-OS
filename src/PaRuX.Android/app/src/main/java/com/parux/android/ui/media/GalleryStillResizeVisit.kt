package com.parux.android.ui.media

import com.parux.android.core.network.MediaJobStatus

/** Bounded current row metadata, never a claim about encoded bytes or publisher. */
@ConsistentCopyVisibility
internal data class GalleryStillResizeReceipt private constructor(
    val id: String,
    private val format: GalleryMediaFormat,
    private val type: String,
    private val created: String,
    private val updated: String,
    private val fileName: String,
    private val width: Int,
    private val height: Int,
    private val availability: String?,
    private val seed: Long,
    private val steps: Int,
) {
    companion object {
        private val idPattern = Regex("[0-9a-f]{32}")

        fun from(job: MediaJobStatus): GalleryStillResizeReceipt? {
            val asset = job.asset ?: return null
            val format = GalleryMediaFormat.fromType(asset.mediaType)?.takeUnless { it.isVideo } ?: return null
            if (job.status != "completed" || !idPattern.matches(job.id) || job.id.all { it == '0' } ||
                job.type.length !in 1..48 || job.createdUtc.length !in 1..64 || job.updatedUtc.length !in 1..64 ||
                (job.mobileContentAvailability != null && job.mobileContentAvailability != "inline") || asset.fileName.length !in 1..256 ||
                asset.width < 0 || asset.height < 0 || asset.base64Data.isNotEmpty() ||
                MobileMediaAvailability.forStatus(job.status, job.mobileContentAvailability) != MobileMediaAvailability.TRY_ON_DEMAND)
                return null
            return GalleryStillResizeReceipt(job.id, format, job.type, job.createdUtc, job.updatedUtc,
                asset.fileName, asset.width, asset.height, job.mobileContentAvailability, asset.seed, asset.steps)
        }
    }
}

internal class GalleryStillResizeSelection(val receipt: GalleryStillResizeReceipt, private val owns: () -> Boolean) {
    // Successful matching observations do not make a retired source current again.
    private var live = true

    fun isCurrent(displayed: GalleryStillResizeReceipt? = receipt): Boolean {
        if (live && (displayed != receipt || !owns())) live = false
        return live
    }
}

/** One still viewer, main-thread only. There is deliberately no restore/export or retained UI position. */
internal class GalleryStillResizeVisit {
    private var live = true
    private var decoded: Any? = null

    fun retire() { live = false; decoded = null }
    fun isLive() = live

    /** A new painter, unknown decode or re-decode retires the previous region, even at identical size. */
    fun decoded(identity: Any?): Boolean {
        if (!live || decoded === identity) return false
        decoded = identity
        return true
    }

    fun resize(
        selection: GalleryStillResizeSelection?,
        currentDecode: Any?,
        pose: GalleryImageViewport,
        oldWidth: Int,
        oldHeight: Int,
        newWidth: Int,
        newHeight: Int,
        imageWidth: Float,
        imageHeight: Float,
    ): GalleryImageViewport {
        if (!live || currentDecode == null || decoded !== currentDecode || selection?.isCurrent() != true)
            return GalleryImageViewport()
        val projected = pose.reflow(oldWidth, oldHeight, newWidth, newHeight, imageWidth, imageHeight)
        return projected.takeIf { live && decoded === currentDecode && selection.isCurrent() } ?: GalleryImageViewport()
    }
}
