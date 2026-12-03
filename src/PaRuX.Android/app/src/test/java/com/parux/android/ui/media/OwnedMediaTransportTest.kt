package com.parux.android.ui.media

import okhttp3.OkHttpClient
import okhttp3.Protocol
import okhttp3.Request
import okhttp3.Response
import okhttp3.ResponseBody.Companion.toResponseBody
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class OwnedMediaTransportTest {
    @Test
    fun old_row_keeps_its_endpoint_and_client_but_cannot_start_after_replacement() {
        val old = Any()
        val replacement = Any()
        var current: Any? = old
        val captured = mutableListOf<String>()
        // Terminates the real OkHttp chain in memory; no DNS or network.
        val oldHttp = OkHttpClient.Builder().addInterceptor { chain ->
            val request = chain.request()
            captured.add(request.url.toString())
            Response.Builder().request(request).protocol(Protocol.HTTP_1_1)
                .code(200).message("OK").body("fixture".toResponseBody()).build()
        }.build()
        val binding = OwnedMediaTransport("https://old.invalid/", oldHttp) { current === old }
        val request = Request.Builder().url(binding.url("job-1")).build()
        binding.http.newCall(request).execute().use { assertEquals(200, it.code) }
        assertEquals(listOf("https://old.invalid/api/v1/media/job-1"), captured)

        current = replacement
        assertEquals("https://old.invalid/api/v1/media/job-1", binding.url("job-1"))
        assertThrows(StaleMediaOwner::class.java) { binding.requireCurrent() }
        assertThrows(StaleMediaOwner::class.java) { binding.http.newCall(request).execute().close() }
        current = null
        assertThrows(StaleMediaOwner::class.java) { binding.requireCurrent() }
        assertEquals(1, captured.size)
    }
}
