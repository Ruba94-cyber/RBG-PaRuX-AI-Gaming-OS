package com.parux.android.ui.media

import okhttp3.Dispatcher
import okhttp3.Interceptor
import okhttp3.OkHttpClient

/** Reuse the paired client's existing trust and URL route, never its entire
 * dispatcher. Revocation precedes any application routing work and any send. */
internal class GalleryVideoTransfer(transport: OwnedMediaTransport, private val attempt: GalleryVideoVisit.Attempt) {
    private val calls = Dispatcher()

    val http: OkHttpClient = transport.http.newBuilder().apply {
        dispatcher(calls)
        val guard = Interceptor { chain ->
            if (!attempt.mayTransfer()) throw StaleMediaOwner()
            chain.proceed(chain.request())
        }
        // The parent application interceptor may re-probe its route, so the
        // attempt gate must be in front of it. Exact wire follow-ups are gated again.
        interceptors().add(0, guard)
        networkInterceptors().add(0, guard)
    }.build()

    fun retire() {
        attempt.retire()
        calls.cancelAll()
    }
}
