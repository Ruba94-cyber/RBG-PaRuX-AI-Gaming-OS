package com.parux.android.ui.media

import com.parux.android.core.network.MediaAsset
import com.parux.android.core.network.MediaJobStatus
import org.junit.Assert.*
import org.junit.Test
import java.io.File

class GalleryCompletedResultsTest {
    private val first = "0123456789abcdef0123456789abcdef"
    private val second = "1123456789abcdef0123456789abcdef"

    private fun job(id: String, status: String = "completed", asset: Boolean = true, availability: String? = null) =
        MediaJobStatus(id, "image", status, "fixture", 100, createdUtc = "unused", updatedUtc = "unused",
            asset = if (asset) MediaAsset("fixture.png", "image/png") else null,
            mobileContentAvailability = availability)

    @Test fun identicalDuplicateIsOmittedRatherThanPublishingDuplicateGridKeys() {
        val duplicate = job(first)
        val unrelated = job(second)
        assertSame(unrelated, galleryCompletedResults(listOf(duplicate, unrelated, duplicate)).single())
    }

    @Test fun conflictingStatusesAndCaseAliasesCannotBecomeACompletedCard() {
        val unrelated = job(second)
        val result = galleryCompletedResults(listOf(job(first), unrelated, job(first.uppercase(), "failed", false)))
        assertSame(unrelated, result.single())
    }

    @Test fun preservesOlderNonblankIdsWithoutTreatingBlankAsAJob() {
        val legacy = job("older-job-17")
        val unrelated = job(second)
        assertEquals(listOf(legacy, unrelated), galleryCompletedResults(listOf(job(" "), legacy, unrelated)))
    }

    @Test fun preservesOrderAndExactReceiptsIncludingExistingDesktopOnlyNotices() {
        val firstResult = job(first.uppercase())
        val offlineResult = job(second, asset = false, availability = "desktop-only")
        val missing = job("2123456789abcdef0123456789abcdef", asset = false)
        val actual = galleryCompletedResults(listOf(offlineResult, missing, firstResult))
        assertEquals(listOf(offlineResult, firstResult), actual)
        assertSame(firstResult, actual.last())
    }

    @Test fun gridAndExactViewerConsumeTheSameFilteredSnapshot() {
        val source = generateSequence(File(".").absoluteFile) { it.parentFile }
            .map { File(it, "src/PaRuX.Android/app/src/main/java/com/parux/android/ui/media/MediaScreen.kt") }
            .first(File::isFile).readText()
        assertTrue(source.contains("else galleryCompletedResults(state.jobs)"))
        assertTrue(source.contains("items(completed, key = { it.id })"))
        assertTrue(source.contains("completed.singleOrNull { it.id == id }"))
    }
}
