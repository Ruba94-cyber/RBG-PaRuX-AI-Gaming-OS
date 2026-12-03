package com.parux.android.ui.media

import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Request
import okhttp3.Response
import okhttp3.ResponseBody.Companion.toResponseBody
import org.junit.Assert.*
import org.junit.Test

class GalleryMediaFormatTest {
    @Test fun supportedOutputChoosesDecoderAndAndroidCollectionByMime() {
        val formats = listOf(
            "image/png" to (GalleryMediaFormat.PNG to false),
            "IMAGE/JPEG; charset=binary" to (GalleryMediaFormat.JPEG to false),
            " image/webp " to (GalleryMediaFormat.WEBP to false),
            "video/mp4" to (GalleryMediaFormat.MP4 to true),
            "video/webm" to (GalleryMediaFormat.WEBM to true)
        )
        for ((type, expectation) in formats) {
            val format = GalleryMediaFormat.fromType(type)
            assertEquals(expectation.first, format)
            assertEquals(expectation.second, format?.isVideo)
        }
        assertNull(GalleryMediaFormat.fromType("application/octet-stream"))
        assertNull(GalleryMediaFormat.fromType("video/quicktime"))
        assertNull(GalleryMediaFormat.fromType(null))
    }

    @Test fun coreHttpTypeMustAgreeBeforeChoosingAFormatForExport() {
        val candidate = "image/png"
        assertEquals(GalleryMediaFormat.PNG, GalleryMediaFormat.forDownload(candidate, emptyList()))
        assertEquals(GalleryMediaFormat.PNG, GalleryMediaFormat.forDownload(candidate, listOf(" Image/PNG; x=y ")))
        assertNull(GalleryMediaFormat.forDownload(candidate, listOf("image/jpeg")))
        assertNull(GalleryMediaFormat.forDownload(candidate, listOf("video/mp4")))
        assertNull(GalleryMediaFormat.forDownload(candidate, listOf("image/png,image/jpeg")))
        assertNull(GalleryMediaFormat.forDownload(candidate, listOf("image/png", "image/png")))
        assertNull(GalleryMediaFormat.forDownload(candidate, listOf("")))
        assertNull(GalleryMediaFormat.forDownload("unsupported/asset", listOf("image/png")))
    }

    @Test fun duplicateHeadersRemainAmbiguousThroughTheActualHttpClient() {
        val http = OkHttpClient.Builder().addInterceptor { chain ->
            Response.Builder().request(chain.request()).protocol(Protocol.HTTP_1_1)
                .code(200).message("OK").body("inert fixture".toResponseBody())
                .addHeader("Content-Type", "video/webm")
                .addHeader("content-type", "image/png").build()
        }.build()
        http.newCall(Request.Builder().url("https://fixture.invalid/").build()).execute().use { response ->
            assertTrue(response.isSuccessful)
            assertEquals(2, response.headers.values("Content-Type").size)
            assertNull(GalleryMediaFormat.forDownload("video/webm", response.headers.values("Content-Type")))
        }
    }

    @Test fun exportUsesCanonicalSuffixWithoutChangingMatchingNames() {
        assertEquals("Imported.WEBM", GalleryMediaFormat.WEBM.matchingName("Imported.WEBM"))
        assertEquals("Upscale.jpeg", GalleryMediaFormat.JPEG.matchingName("Upscale.jpeg"))
        assertEquals("custom.result.mp4", GalleryMediaFormat.MP4.matchingName("custom.result.dat"))
        assertEquals("parux-media.png", GalleryMediaFormat.PNG.matchingName(".tmp"))
        assertEquals("render.png", GalleryMediaFormat.PNG.matchingName("render"))
    }
}
