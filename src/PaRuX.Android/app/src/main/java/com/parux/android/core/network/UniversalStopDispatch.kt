package com.parux.android.core.network

import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.Request
import java.io.IOException
import java.util.concurrent.atomic.AtomicBoolean

internal enum class UniversalStopCall(val method: String, val path: String) {
    STOP("POST", "/api/v1/system/stop-all"),
    RESUME("POST", "/api/v1/system/resume-automations"),
    STATUS("GET", "/api/v1/system/stop-all/status");

    fun matches(request: Request) = request.method == method && request.url.encodedPath == path
}

/** Wire-only lease for the three existing Universal STOP routes, never serialized as credentials or data. */
class UniversalStopDispatch internal constructor(
    private val router: EndpointRouter,
    private val route: EndpointRouter.StopRoute,
    private val call: UniversalStopCall,
    private val ownerCurrent: () -> Boolean,
) {
    private val attempted = AtomicBoolean()

    internal fun current(): Boolean = router.ownsStopRoute(route) && ownerCurrent() && router.ownsStopRoute(route)

    internal fun prepare(request: Request, attachedRouter: EndpointRouter, deviceToken: String): Request {
        if (router !== attachedRouter || !call.matches(request) || request.url.encodedQuery != null ||
            !router.owns(request.url.scheme, request.url.host, request.url.port) || !current())
            throw IOException("The paired automation control route changed.")
        val target = route.base.toHttpUrl()
        return request.newBuilder()
            .url(request.url.newBuilder().scheme(target.scheme).host(target.host).port(target.port).build())
            .header("X-PaRuX-Device-Token", deviceToken)
            .apply { if (call == UniversalStopCall.STATUS) header("Cache-Control", "no-cache, no-store") }
            .build()
    }

    internal fun canSend(request: Request): Boolean {
        val target = route.base.toHttpUrl()
        val url = request.url
        return current() && call.matches(request) && url.encodedQuery == null &&
            url.scheme == target.scheme && url.host == target.host && url.port == target.port &&
            attempted.compareAndSet(false, true)
    }

    internal companion object {
        internal fun isEndpoint(request: Request): Boolean = UniversalStopCall.entries.any { it.matches(request) }
    }
}
