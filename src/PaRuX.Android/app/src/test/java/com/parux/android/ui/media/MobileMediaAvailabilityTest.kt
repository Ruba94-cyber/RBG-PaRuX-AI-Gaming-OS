package com.parux.android.ui.media

import com.parux.android.core.network.PaRuXApi
import com.parux.android.ui.chat.ChatMediaResultPolicy
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Response
import okhttp3.ResponseBody.Companion.toResponseBody
import org.junit.Assert.*
import org.junit.Test
import retrofit2.Retrofit
import retrofit2.converter.kotlinx.serialization.asConverterFactory

class MobileMediaAvailabilityTest {
    private val id = "0123456789abcdef0123456789abcdef"

    @Test fun knownDesktopOnlyOrUnavailableBlocksPreviewButOlderCoresStillWork() {
        for (hint in listOf(null, "inline", "future-version")) {
            assertEquals(MobileMediaAvailability.TRY_ON_DEMAND, MobileMediaAvailability.forStatus("completed", hint))
            assertEquals("video", ChatMediaResultPolicy.previewKind(id, "completed", "video/webm", hint))
        }
        assertEquals(MobileMediaAvailability.DESKTOP_ONLY, MobileMediaAvailability.forStatus("completed", "desktop-only"))
        assertEquals(MobileMediaAvailability.UNAVAILABLE, MobileMediaAvailability.forStatus("completed", "unavailable"))
        assertNull(ChatMediaResultPolicy.previewKind(id, "completed", "video/webm", "desktop-only"))
        assertNull(ChatMediaResultPolicy.previewKind(id, "completed", "image/png", "unavailable"))
        assertNull(ChatMediaResultPolicy.previewKind(id, "failed", "image/png", "inline"))
        assertEquals(MobileMediaAvailability.TRY_ON_DEMAND, MobileMediaAvailability.forStatus("queued", "desktop-only"))
    }

    @Test fun actualRetrofitRequestsSanitizedQueueAndReadsNewOrOmittedHint() = runBlocking {
        val mediaType = "application/json".toMediaType()
        val requests = mutableListOf<String>()
        val http = OkHttpClient.Builder().addInterceptor { chain ->
            val req = chain.request()
            requests.add(req.url.encodedPath + (req.url.encodedQuery?.let { "?$it" } ?: ""))
            val base = """
                "id":"$id","type":"video","status":"completed","stage":"Completed",
                "progressPercent":100,"createdUtc":"now","updatedUtc":"now",
                "asset":{"fileName":"output.webm","mediaType":"video/webm"}
            """.trimIndent()
            val wire = if (req.url.encodedPath == "/api/v1/jobs")
                "[{$base,\"mobileContentAvailability\":\"desktop-only\"},{$base}]"
            else "{$base,\"mobileContentAvailability\":\"unavailable\"}"
            Response.Builder().request(req).protocol(Protocol.HTTP_1_1).code(200).message("OK")
                .body(wire.toResponseBody(mediaType)).build()
        }.build()
        val api = Retrofit.Builder().baseUrl("https://fixture.invalid/").client(http)
            .addConverterFactory(Json.asConverterFactory(mediaType)).build().create(PaRuXApi::class.java)
        val jobs = api.listJobs()
        assertEquals(listOf("desktop-only", null), jobs.map { it.mobileContentAvailability })
        assertTrue(jobs.all { it.asset?.base64Data == "" })
        assertEquals("unavailable", api.getJobMetadata(id).mobileContentAvailability)
        assertEquals(listOf("/api/v1/jobs?metadataOnly=true", "/api/v2/mobile/media-jobs/$id"), requests)
    }
}
