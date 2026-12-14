package com.parux.android.ui.media

import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Test

class GalleryImageViewportTest {
    @Test
    fun portraitPansOnlyWhereActualFittedImageExceedsTheViewport() {
        val pose = GalleryImageViewport().transform(300, 450, 600f, 1800f, 2f, 900f, -900f)
        assertEquals(GalleryImageViewport(2f, 0f, -225f), pose)
        val nearer = pose.transform(300, 450, 600f, 1800f, 1f, 200f, 40f)
        assertEquals(GalleryImageViewport(2f, 0f, -185f), nearer)
    }

    @Test
    fun panoramaPansAtItsOneRealOverflowAxisWithoutMovingBlankMarginsIntoView() {
        val pose = GalleryImageViewport().transform(300, 450, 2400f, 600f, 2f, -999f, 999f)
        assertEquals(GalleryImageViewport(2f, -150f, 0f), pose)
    }

    @Test
    fun returningToFullFrameDropsAllPriorOffsets() {
        val enlarged = GalleryImageViewport().transform(300, 450, 500f, 500f, 4f, -150f, 120f)
        val fitted = enlarged.transform(300, 450, 500f, 500f, 0.1f, 90f, -130f)
        assertEquals(GalleryImageViewport(), fitted)
    }

    @Test
    fun zoomIsBoundedAndTheExactCenterCanStayCentered() {
        val enlarged = GalleryImageViewport().transform(300, 450, 500f, 500f, Float.MAX_VALUE, 0f, 0f)
        assertEquals(GalleryImageViewport(4f), enlarged)
        val bounded = enlarged.transform(300, 450, 500f, 500f, 5f, Float.MAX_VALUE, -Float.MAX_VALUE)
        assertEquals(GalleryImageViewport(4f, 450f, -375f), bounded)
    }

    @Test
    fun unavailableOrInvalidDimensionsAndGesturesLeaveReviewedViewUntouched() {
        val view = GalleryImageViewport()
        assertSame(view, view.transform(0, 100, 1000f, 200f, 2f, 0f, 0f))
        assertSame(view, view.transform(100, 100, Float.NaN, 200f, 2f, 0f, 0f))
        assertSame(view, view.transform(100, 100, 500f, 200f, Float.POSITIVE_INFINITY, 0f, 0f))
        assertSame(view, view.transform(100, 100, 500f, 200f, 2f, 0f, Float.NaN))
        assertSame(view, view.transform(100, 100, 500f, 200f, 0f, 0f, 0f))
    }
}
