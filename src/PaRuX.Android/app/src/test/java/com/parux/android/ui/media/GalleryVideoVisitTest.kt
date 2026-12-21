package com.parux.android.ui.media

import com.parux.android.core.network.EndpointRouter
import com.parux.android.core.network.MediaAsset
import com.parux.android.core.network.MediaJobStatus
import org.junit.Assert.*
import org.junit.Test

class GalleryVideoVisitTest {
    @Test fun explicitVisibleOpenStartsOnceAndBackgroundStopsTheLeaseBeforeAnyResume() {
        val visit = GalleryVideoVisit { true }
        visit.open(true)
        val first = visit.snapshot().attempt!!
        assertTrue(first.mayTransfer())
        visit.open(true)
        assertSame(first,visit.snapshot().attempt)
        visit.foregroundChanged(false, GalleryVideoVisit.Position.capture(950L,3500L))
        assertFalse(first.mayTransfer())
        assertNull(visit.snapshot().attempt)
        assertEquals(GalleryVideoVisit.Phase.PAUSED,visit.snapshot().phase)
        assertFalse(visit.resumeOrRetry())
        visit.foregroundChanged(true)
        assertNull(visit.snapshot().attempt)
        assertTrue(visit.resumeOrRetry())
        val second=visit.snapshot().attempt!!
        assertNotSame(first,second)
        assertEquals(950L,second.verifiedResumeOffset(3500L))
        assertNull(second.verifiedResumeOffset(3501L))
        assertNull(second.verifiedResumeOffset(Long.MIN_VALUE))
        assertFalse(visit.failed(first))
        assertTrue(second.mayTransfer())
    }

    @Test fun backgroundOpenOrDuplicateLifecycleSignalsNeverPrepareANewPlayer() {
        val visit=GalleryVideoVisit { true }
        visit.open(false)
        assertNull(visit.snapshot().attempt)
        visit.foregroundChanged(false)
        visit.foregroundChanged(true)
        visit.foregroundChanged(true)
        assertNull(visit.snapshot().attempt)
        assertTrue(visit.resumeOrRetry())
        assertNull(visit.snapshot().attempt!!.resume)
        assertFalse(visit.resumeOrRetry())
    }

    @Test fun retryAfterFailedDecoderUsesZeroOnlyByExplicitActionAndOldCallbacksStayRetired() {
        val visit=GalleryVideoVisit { true }
        visit.open(true)
        val first=visit.snapshot().attempt!!
        visit.foregroundChanged(false,GalleryVideoVisit.Position.capture(600,1500))
        visit.foregroundChanged(true)
        assertTrue(visit.resumeOrRetry())
        val second=visit.snapshot().attempt!!
        assertNull(second.verifiedResumeOffset(1200))
        assertTrue(visit.failed(second))
        assertFalse(first.mayTransfer())
        assertFalse(second.mayTransfer())
        assertEquals(GalleryVideoVisit.Phase.FAILED,visit.snapshot().phase)
        assertNull(visit.snapshot().attempt)
        visit.foregroundChanged(false)
        visit.foregroundChanged(true)
        assertNull(visit.snapshot().attempt)
        assertTrue(visit.resumeOrRetry())
        assertNull(visit.snapshot().attempt!!.resume)
        assertFalse(visit.failed(second))
    }

    @Test fun replacedOwnerAndRetirementNeverGrantRetryOrLatePlayback() {
        var current=true
        val visit=GalleryVideoVisit { current }
        visit.open(true)
        val first=visit.snapshot().attempt!!
        current=false
        assertFalse(first.mayTransfer())
        assertFalse(visit.failed(first))
        assertFalse(visit.resumeOrRetry())
        assertEquals(GalleryVideoVisit.Phase.RETIRED,visit.snapshot().phase)
        current=true
        visit.foregroundChanged(true)
        assertFalse(visit.resumeOrRetry())
        assertFalse(first.mayTransfer())
        assertNull(visit.snapshot().attempt)
    }

    @Test fun exactRouteEpochRejectsAnOldAttemptEvenAfterLaneReturnsToItsOriginalValue() {
        var probeCalls = 0
        val router = EndpointRouter("https://127.0.0.1:9111", "https://example.invalid", probe = { probeCalls++; true })
        val selected = router.stopRoute()!!
        val visit = GalleryVideoVisit { router.ownsStopRoute(selected) }
        visit.open(true)
        val attempt = visit.snapshot().attempt!!
        assertTrue(attempt.mayTransfer())
        assertTrue(router.reportLanUnreachable())
        assertFalse(attempt.mayTransfer())
        assertEquals(EndpointRouter.Route.LAN, router.refresh())
        assertEquals(1, probeCalls)
        assertFalse(attempt.mayTransfer())
        assertFalse(visit.resumeOrRetry())
        assertEquals(GalleryVideoVisit.Phase.RETIRED, visit.snapshot().phase)
    }

    @Test fun intentionallyClosedVisitNeverReusesAnOldPositionOrLease() {
        val visit=GalleryVideoVisit { true }
        visit.open(true)
        val first=visit.snapshot().attempt!!
        visit.foregroundChanged(false,GalleryVideoVisit.Position.capture(600,1500))
        assertTrue(visit.snapshot().hasPosition)
        visit.retire()
        assertFalse(visit.snapshot().hasPosition)
        assertNull(visit.snapshot().attempt)
        assertFalse(first.mayTransfer())
        assertNull(first.verifiedResumeOffset(1500))
    }

    @Test fun positionsAreBoundedAndNativeUnknownOrEndOffsetsAreNotCarried() {
        assertNull(GalleryVideoVisit.Position.capture(0,1000))
        assertNull(GalleryVideoVisit.Position.capture(1000,1000))
        assertNull(GalleryVideoVisit.Position.capture(1001,1000))
        assertNull(GalleryVideoVisit.Position.capture(100,Long.MAX_VALUE))
        assertNull(GalleryVideoVisit.Position.capture(100,-9223372036854775807L))
        assertNull(GalleryVideoVisit.Position.capture(1,7_200_001))
        assertNotNull(GalleryVideoVisit.Position.capture(7_199_999,7_200_000))
    }

    @Test fun receiptMatchesOnlyTheExactVisibleCompletedVideoMetadataAndNeverUsesBody() {
        val complete = MediaJobStatus("11111111111111111111111111111111","video","completed","ok",100,
            createdUtc="start",updatedUtc="end",asset=MediaAsset("clip.mp4","video/mp4",width=640,height=352,durationSeconds=1.0,fps=16))
        val expected = GalleryVideoReceipt.from(complete)
        assertNotNull(expected)
        assertEquals(expected, GalleryVideoReceipt.from(complete.copy(asset=complete.asset!!.copy(base64Data="not-used"))))
        assertNotEquals(expected, GalleryVideoReceipt.from(complete.copy(updatedUtc="new")))
        assertNotEquals(expected, GalleryVideoReceipt.from(complete.copy(asset=complete.asset!!.copy(durationSeconds=2.0))))
        assertNotEquals(expected, GalleryVideoReceipt.from(complete.copy(asset=complete.asset!!.copy(fileName="new.mp4"))))
        assertNull(GalleryVideoReceipt.from(complete.copy(asset=complete.asset!!.copy(mediaType="image/png"))))
        assertNull(GalleryVideoReceipt.from(complete.copy(status="running")))
        assertNull(GalleryVideoReceipt.from(complete.copy(mobileContentAvailability="desktop-only")))
        assertNull(GalleryVideoReceipt.from(complete.copy(mobileContentAvailability="unavailable")))
        assertNull(GalleryVideoReceipt.from(complete.copy(id="non-canonical/path")))
        assertNull(GalleryVideoReceipt.from(complete.copy(asset=null)))
    }
}
