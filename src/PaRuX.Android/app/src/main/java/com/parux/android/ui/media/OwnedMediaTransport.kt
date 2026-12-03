package com.parux.android.ui.media

import java.io.IOException
import okhttp3.OkHttpClient

/**
 * Route and authenticate only through the client that owned the visible queue.
 * The current-identity callback can revoke it, but can never replace its transport.
 */
internal class OwnedMediaTransport(
    endpoint: String,
    client: OkHttpClient,
    private val isCurrent: () -> Boolean
) {
    private val base = endpoint.trimEnd('/')

    val http: OkHttpClient = client.newBuilder().apply {
        interceptors().add(0, okhttp3.Interceptor { chain ->
            requireCurrent()
            chain.proceed(chain.request())
        })
    }.build()

    fun url(jobId: String): String = "$base/api/v1/media/$jobId"

    fun stillCurrent(): Boolean = isCurrent()

    fun requireCurrent() {
        if (!stillCurrent()) throw StaleMediaOwner()
    }
}

internal class StaleMediaOwner : IOException()
