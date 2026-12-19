package com.parux.android.core.network

import com.parux.android.core.pairing.DeviceCredentialStore
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlinx.serialization.json.Json
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import retrofit2.Retrofit
import retrofit2.converter.kotlinx.serialization.asConverterFactory

/**
 * Builds the one authenticated, certificate-pinned HTTP client PaRuX Android uses to talk to
 * PaRuX Server. There is deliberately no other network path in this app: no direct connection
 * to a model server, media runtime, or filesystem share (PARUX_ANDROID_API.md).
 */
object PaRuXHttpClient {

    val json = Json {
        ignoreUnknownKeys = true
        encodeDefaults = true
    }

    /** Null when the app is not paired yet - callers route to the pairing screen instead.
     *
     * A credential may carry a LAN address (pinned certificate), an Internet tunnel address (public certificate), or
     * both. With both, the app prefers the LAN when it answers and falls back to the tunnel; [AuthenticatedClient.router]
     * says which one is in use. Callers keep building URLs from [AuthenticatedClient.endpoint]; the routing interceptor
     * rewrites them to the active address, so no call site changes. */
    fun buildAuthenticated(credentialStore: DeviceCredentialStore): AuthenticatedClient? {
        val credential = credentialStore.load() ?: return null
        val lanEndpoint = credential.endpoint.takeIf { it.isNotBlank() }
        val tunnelEndpoint = credential.tunnelEndpoint.takeIf { it.isNotBlank() }
        val pinned = lanEndpoint?.let { PinnedCertificateTrustManager(credential.certificateFingerprint) }
        val trustManager = RoutingTrustManager(
            lanHost = lanEndpoint?.let { java.net.URI(it).host },
            pinned = pinned,
            tunnelHost = tunnelEndpoint?.let { java.net.URI(it).host }
        )

        val probeClient = if (lanEndpoint != null && pinned != null) OkHttpClient.Builder()
            .sslSocketFactory(pinned.toSocketFactory(), pinned)
            .followRedirects(false)
            .followSslRedirects(false)
            .connectTimeout(2500, TimeUnit.MILLISECONDS)
            .readTimeout(3, TimeUnit.SECONDS)
            .build() else null
        val router = EndpointRouter(lanEndpoint, tunnelEndpoint, probe = { base ->
            try {
                probeClient!!.newCall(
                    Request.Builder().url(base.trimEnd('/') + "/api/v1/health")
                        .header("X-PaRuX-Device-Token", credential.deviceToken).build()
                ).execute().use { it.code in 200..499 }
            } catch (_: Exception) { false }
        })

        val okHttp = createRoutedOkHttpClient(credential.deviceToken, trustManager, router)

        val contentType = "application/json".toMediaType()
        val retrofit = Retrofit.Builder()
            .baseUrl(router.primaryBase() + "/")
            .client(okHttp)
            .addConverterFactory(json.asConverterFactory(contentType))
            .build()

        return AuthenticatedClient(
            okHttp = okHttp,
            api = retrofit.create(PaRuXApi::class.java),
            endpoint = router.primaryBase(),
            deviceToken = credential.deviceToken,
            router = router,
            pairedGgufApi = createPinnedPairedGgufApi(router, pinned, credential.deviceToken)
        )
    }

    // These consent-bearing requests must never inherit LAN-to-tunnel fallback or a retry.
    // The only authority is the pinned LAN of this exact paired client.
    private fun createPinnedPairedGgufApi(router: EndpointRouter, pinned: PinnedCertificateTrustManager?,
        deviceToken: String): PairedGgufApi? {
        val base = router.lan?.toHttpUrl() ?: return null
        if (pinned == null || !base.isHttps) return null
        val oneShot = OkHttpClient.Builder()
            .sslSocketFactory(pinned.toSocketFactory(), pinned)
            .followRedirects(false)
            .followSslRedirects(false)
            .retryOnConnectionFailure(false)
            .proxy(java.net.Proxy.NO_PROXY)
            .callTimeout(50, TimeUnit.SECONDS)
            .addInterceptor { chain ->
                val request = chain.request()
                val target = request.url
                if (request.tag(PairedGgufDispatch::class.java)?.isCurrent?.invoke() != true ||
                    router.route.value != EndpointRouter.Route.LAN || !target.isHttps || target.host != base.host
                    || target.port != base.port || target.encodedQuery != null
                    || !isPairedGgufRoute(request.method, target.encodedPath))
                    throw IOException("Paired model review requires the pinned LAN route.")
                chain.proceed(request.newBuilder().header("X-PaRuX-Device-Token", deviceToken)
                    .tag(PairedGgufWireAttempt::class.java, PairedGgufWireAttempt()).build())
            }
            .addNetworkInterceptor { chain ->
                // Refuse even a library follow-up (e.g. 503 with Retry-After: 0) before sending any bytes.
                val oneAttempt = chain.request().tag(PairedGgufWireAttempt::class.java)
                if (chain.request().tag(PairedGgufDispatch::class.java)?.isCurrent?.invoke() != true ||
                    router.route.value != EndpointRouter.Route.LAN || oneAttempt?.used?.compareAndSet(false, true) != true)
                    throw IOException("Paired model operation was not resent.")
                chain.proceed(chain.request())
            }.build()
        return Retrofit.Builder().baseUrl(base.toString().trimEnd('/') + "/").client(oneShot)
            .addConverterFactory(json.asConverterFactory("application/json".toMediaType()))
            .build().create(PairedGgufApi::class.java)
    }

    private class PairedGgufWireAttempt { val used = java.util.concurrent.atomic.AtomicBoolean(false) }

    internal fun createRoutedOkHttpClient(
        deviceToken: String,
        trustManager: RoutingTrustManager,
        router: EndpointRouter
    ): OkHttpClient {
        val context = javax.net.ssl.SSLContext.getInstance("TLS")
        context.init(null, arrayOf(trustManager), java.security.SecureRandom())
        return OkHttpClient.Builder()
            .sslSocketFactory(context.socketFactory, trustManager)
            .followRedirects(false)
            .followSslRedirects(false)
            .connectTimeout(10, TimeUnit.SECONDS)
            .readTimeout(0, TimeUnit.SECONDS)
            .writeTimeout(60, TimeUnit.SECONDS)
            .addInterceptor { chain ->
                val original = chain.request()
                MobileEndpointBoundary.desktopOnlyReason(original.method, original.url.encodedPath)?.let { reason ->
                    throw IOException(reason)
                }
                val stop = original.tag(UniversalStopDispatch::class.java)
                if (stop != null || UniversalStopDispatch.isEndpoint(original)) {
                    // No background probe, alternate route or app-level retry for control + readback.
                    if (stop == null) throw IOException("Missing paired automation control lease.")
                    return@addInterceptor chain.proceed(stop.prepare(original, router, deviceToken))
                }
                router.maybeReprobeInBackground()
                fun routed(request: Request): Request {
                    val u = request.url
                    val privateProposal = MobileEndpointBoundary.requiresPinnedLan(request.method, u.encodedPath)
                    if (!router.owns(u.scheme, u.host, u.port)) {
                        if (privateProposal) throw ResearchProposalRequiresLan()
                        return request
                    }
                    val base = router.activeBase().toHttpUrl()
                    if (privateProposal) MobileEndpointBoundary.requireProposalLan(base, router.lan, router.tunnel)
                    return request.newBuilder()
                        .url(u.newBuilder().scheme(base.scheme).host(base.host).port(base.port).build())
                        .addHeader("X-PaRuX-Device-Token", deviceToken)
                        .build()
                }
                // Updating route availability is still useful for a later explicit request.
                // Honor OkHttp's one-shot body contract here too: a private prompt must not be
                // replayed by the application interceptor on the alternate route.
                fun mayRetryViaTunnel(): Boolean =
                    router.reportLanUnreachable() && original.body?.isOneShot() != true

                try {
                    val onTunnel = router.route.value == EndpointRouter.Route.TUNNEL && router.tunnel != null
                    val response = try {
                        chain.proceed(routed(original))
                    } catch (e: java.net.UnknownHostException) {
                        // A host name that no longer resolves while on the tunnel: the quick-tunnel name changed.
                        if (onTunnel) router.markTunnelStale()
                        throw e
                    }
                    if (onTunnel) {
                        // Cloudflare answers 530 for a tunnel name that has no live tunnel behind it.
                        if (response.code == 530) router.markTunnelStale() else router.clearTunnelStale()
                    }
                    response
                } catch (e: java.net.ConnectException) {
                    if (mayRetryViaTunnel()) chain.proceed(routed(original)) else throw e
                } catch (e: java.net.UnknownHostException) {
                    if (mayRetryViaTunnel()) chain.proceed(routed(original)) else throw e
                } catch (e: java.net.SocketTimeoutException) {
                    // Only a connect-phase timeout proves the request never reached the PC.
                    if (e.message?.contains("connect", ignoreCase = true) == true && mayRetryViaTunnel())
                        chain.proceed(routed(original)) else throw e
                } catch (e: javax.net.ssl.SSLHandshakeException) {
                    // A different network that reuses the LAN address presents another certificate: the pin refuses it.
                    if (mayRetryViaTunnel()) chain.proceed(routed(original)) else throw e
                }
            }
            .addNetworkInterceptor { chain ->
                val request = chain.request()
                val stop = request.tag(UniversalStopDispatch::class.java)
                // Library follow-ups must not resend reviewed control on this or another route.
                if (stop != null && !stop.canSend(request))
                    throw IOException("Paired automation control was not resent.")
                chain.proceed(request)
            }
            .build()
    }

    internal fun createAuthenticatedOkHttpClient(
        deviceToken: String,
        trustManager: PinnedCertificateTrustManager
    ): OkHttpClient = OkHttpClient.Builder()
        .sslSocketFactory(trustManager.toSocketFactory(), trustManager)
        .followRedirects(false)
        .followSslRedirects(false)
        .connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.SECONDS)   // streaming chat/video responses can run for minutes
        .writeTimeout(60, TimeUnit.SECONDS)
        .addInterceptor { chain ->
            val original = chain.request()
            MobileEndpointBoundary.desktopOnlyReason(original.method, original.url.encodedPath)?.let { reason ->
                throw IOException(reason)
            }
            val request: Request = original.newBuilder()
                .addHeader("X-PaRuX-Device-Token", deviceToken)
                .build()
            chain.proceed(request)
        }
        .build()

    /** Unauthenticated client used only for the one pre-auth call: pairing completion. It still
     * pins the certificate fingerprint shown in the QR - the pairing code is single-use and
     * short-lived, but the TLS connection carrying it is not exempt from pinning. */
    fun buildForPairing(endpoint: String, certificateFingerprintHex: String): PaRuXApi {
        val trustManager = PinnedCertificateTrustManager(certificateFingerprintHex)
        val okHttp = OkHttpClient.Builder()
            .sslSocketFactory(trustManager.toSocketFactory(), trustManager)
            .followRedirects(false)
            .followSslRedirects(false)
            .connectTimeout(10, TimeUnit.SECONDS)
            .readTimeout(15, TimeUnit.SECONDS)
            .build()
        val contentType = "application/json".toMediaType()
        val retrofit = Retrofit.Builder()
            .baseUrl(endpoint.trimEnd('/') + "/")
            .client(okHttp)
            .addConverterFactory(json.asConverterFactory(contentType))
            .build()
        return retrofit.create(PaRuXApi::class.java)
    }

    /** Unauthenticated client for pairing through the Internet tunnel: the tunnel's public certificate is verified
     * normally (system CAs and host name); there is no fingerprint to pin because Cloudflare owns the certificate. */
    fun buildForTunnelPairing(endpoint: String): PaRuXApi {
        val okHttp = OkHttpClient.Builder()
            .followRedirects(false)
            .followSslRedirects(false)
            .connectTimeout(15, TimeUnit.SECONDS)
            .readTimeout(20, TimeUnit.SECONDS)
            .build()
        val retrofit = Retrofit.Builder()
            .baseUrl(endpoint.trimEnd('/') + "/")
            .client(okHttp)
            .addConverterFactory(json.asConverterFactory("application/json".toMediaType()))
            .build()
        return retrofit.create(PaRuXApi::class.java)
    }

    data class AuthenticatedClient(
        val okHttp: OkHttpClient,
        val api: PaRuXApi,
        val endpoint: String,
        val deviceToken: String,
        val router: EndpointRouter? = null,
        val pairedGgufApi: PairedGgufApi? = null
    )
}
