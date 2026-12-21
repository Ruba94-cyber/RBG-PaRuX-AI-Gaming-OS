package com.parux.android.ui.media

import kotlin.math.min

/** View-only coordinates. These never change the downloaded asset or its request. */
internal data class GalleryImageViewport(
    val scale: Float = 1f,
    val x: Float = 0f,
    val y: Float = 0f,
) {
    fun reflow(
        oldWidth: Int,
        oldHeight: Int,
        newWidth: Int,
        newHeight: Int,
        imageWidth: Float,
        imageHeight: Float,
    ): GalleryImageViewport {
        if (scale !in 1f..4f || !x.isFinite() || !y.isFinite() ||
            oldWidth <= 0 || oldHeight <= 0 || newWidth <= 0 || newHeight <= 0 ||
            !imageWidth.isFinite() || !imageHeight.isFinite() || imageWidth <= 0f || imageHeight <= 0f)
            return GalleryImageViewport()
        val oldFit = min(oldWidth / imageWidth.toDouble(), oldHeight / imageHeight.toDouble())
        val newFit = min(newWidth / imageWidth.toDouble(), newHeight / imageHeight.toDouble())
        // Translation is in output pixels. Keep the point in the original image
        // under the view center, unless the new viewport necessarily clamps it.
        val nextX = (x * newFit / oldFit).toFloat()
        val nextY = (y * newFit / oldFit).toFloat()
        if (!nextX.isFinite() || !nextY.isFinite()) return GalleryImageViewport()
        return GalleryImageViewport(scale).transform(newWidth, newHeight, imageWidth, imageHeight, 1f, nextX, nextY)
    }

    fun transform(
        viewWidth: Int,
        viewHeight: Int,
        imageWidth: Float,
        imageHeight: Float,
        zoom: Float,
        deltaX: Float,
        deltaY: Float,
    ): GalleryImageViewport {
        if (viewWidth <= 0 || viewHeight <= 0 || !imageWidth.isFinite() || !imageHeight.isFinite() ||
            imageWidth <= 0f || imageHeight <= 0f || !zoom.isFinite() || zoom <= 0f ||
            !deltaX.isFinite() || !deltaY.isFinite()) return this
        val next = (scale * zoom).coerceIn(1f, 4f)
        if (next == 1f) return GalleryImageViewport()
        val fit = min(viewWidth / imageWidth.toDouble(), viewHeight / imageHeight.toDouble())
        val limitX = ((imageWidth * fit * next - viewWidth) / 2.0).coerceAtLeast(0.0).toFloat()
        val limitY = ((imageHeight * fit * next - viewHeight) / 2.0).coerceAtLeast(0.0).toFloat()
        val ratio = next / scale
        return GalleryImageViewport(
            next,
            if (limitX == 0f) 0f else (x * ratio + deltaX).coerceIn(-limitX, limitX),
            if (limitY == 0f) 0f else (y * ratio + deltaY).coerceIn(-limitY, limitY),
        )
    }
}
