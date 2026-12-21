package com.parux.android.ui.media

import com.parux.android.core.network.MediaAsset
import com.parux.android.core.network.MediaJobStatus
import org.junit.Assert.*
import org.junit.Test

class GalleryStillResizeVisitTest {
    private val job = MediaJobStatus("a".repeat(32), "image", "completed", "Completed", 100, createdUtc = "start",
        updatedUtc = "end", asset = MediaAsset("saved.png", "image/png", width = 1000, height = 1000))
    private fun receipt() = requireNotNull(GalleryStillResizeReceipt.from(job))
    private val pose = GalleryImageViewport(3f, -100f, 70f)

    @Test
    fun live_resize_keeps_the_same_zoom_and_original_image_focal_point() {
        val reflow = pose.reflow(400, 350, 650, 640, 1000f, 1000f)
        assertEquals(3f, reflow.scale, .001f)
        assertEquals(-100f * 640f / 350f, reflow.x, .001f)
        assertEquals(70f * 640f / 350f, reflow.y, .001f)
        val roundtrip = reflow.reflow(650, 640, 400, 350, 1000f, 1000f)
        assertEquals(pose.scale, roundtrip.scale, .001f)
        assertEquals(pose.x, roundtrip.x, .001f)
        assertEquals(pose.y, roundtrip.y, .001f)
    }

    @Test
    fun an_axis_now_showing_the_whole_image_clamps_without_changing_zoom() {
        val fitted = GalleryImageViewport(2f,-175f,100f).reflow(400,400,900,160,900f,900f)
        assertEquals(2f, fitted.scale, 0f)
        assertEquals(0f, fitted.x, 0f)
        assertEquals(40f, fitted.y, .001f)
    }

    @Test
    fun invalid_and_intermediate_zero_dimensions_cannot_restore_an_old_view() {
        assertEquals(GalleryImageViewport(), pose.reflow(400,350,0,640,1000f,1000f))
        assertEquals(GalleryImageViewport(), pose.reflow(400,350,650,640,Float.NaN,1000f))
        assertEquals(GalleryImageViewport(), pose.reflow(400,350,650,640,1000f,0f))
        assertEquals(GalleryImageViewport(), GalleryImageViewport(Float.NaN, -100f,70f)
            .reflow(400,350,650,640,1000f,1000f))
        assertEquals(GalleryImageViewport(), GalleryImageViewport().reflow(400,350,650,640,1000f,1000f))
    }

    @Test
    fun resize_is_custodied_by_the_exact_current_view_peer_and_decoded_instance() {
        val visit = GalleryStillResizeVisit()
        val image = Any()
        val alternative = Any()
        assertTrue(visit.decoded(image))
        assertFalse(visit.decoded(image))
        var peerOwns = true
        val owner = GalleryStillResizeSelection(receipt()) { peerOwns }
        fun resize(candidate: GalleryStillResizeSelection?, decoded: Any?) =
            visit.resize(candidate, decoded, pose, 400,350,650,640,1000f,1000f)
        assertEquals(3f, resize(owner, image).scale, 0f)
        assertEquals(GalleryImageViewport(), resize(null, image))
        assertEquals(GalleryImageViewport(), resize(owner, alternative))
        assertTrue(visit.decoded(alternative))
        assertEquals(GalleryImageViewport(), resize(owner, image))
        assertEquals(3f, resize(owner, alternative).scale, 0f)
        peerOwns = false
        assertEquals(GalleryImageViewport(), resize(owner, alternative))
        peerOwns = true
        assertEquals(GalleryImageViewport(), resize(owner, alternative))
        val current = GalleryStillResizeSelection(receipt()) { true }
        assertFalse(current.isCurrent(GalleryStillResizeReceipt.from(job.copy(updatedUtc = "changed"))))
        assertFalse(current.isCurrent(receipt()))
        visit.retire()
        assertFalse(visit.decoded(image))
        assertEquals(GalleryImageViewport(), resize(GalleryStillResizeSelection(receipt()) { true }, alternative))
    }

    @Test
    fun loss_during_projection_cannot_publish_new_geometry() {
        var appearances = 0
        val visit = GalleryStillResizeVisit()
        val image = Any()
        visit.decoded(image)
        val owner = GalleryStillResizeSelection(receipt()) { ++appearances == 1 }
        assertEquals(GalleryImageViewport(), visit.resize(owner, image, pose, 400,350,650,640,1000f,1000f))
        assertFalse(owner.isCurrent())
    }

    @Test
    fun only_the_current_bounded_ordinary_still_metadata_can_be_carried() {
        assertEquals(receipt(), GalleryStillResizeReceipt.from(job.copy()))
        assertNotEquals(receipt(), GalleryStillResizeReceipt.from(job.copy(updatedUtc = "other timestamp")))
        assertNull(GalleryStillResizeReceipt.from(job.copy(status = "failed")))
        assertNull(GalleryStillResizeReceipt.from(job.copy(id = "A".repeat(32))))
        assertNull(GalleryStillResizeReceipt.from(job.copy(mobileContentAvailability = "desktop-only")))
        val asset = requireNotNull(job.asset)
        assertNull(GalleryStillResizeReceipt.from(job.copy(asset = asset.copy(base64Data = "unsolicited"))))
        assertNull(GalleryStillResizeReceipt.from(job.copy(asset = asset.copy(mediaType = "video/mp4"))))
        assertNull(GalleryStillResizeReceipt.from(job.copy(asset = asset.copy(fileName = "a".repeat(257)))))
    }
}
