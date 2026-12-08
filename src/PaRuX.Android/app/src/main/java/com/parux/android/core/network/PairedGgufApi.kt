package com.parux.android.core.network

import kotlinx.serialization.Serializable
import retrofit2.http.Body
import retrofit2.http.GET
import retrofit2.http.POST
import retrofit2.http.Path
import retrofit2.http.Tag

/** Fixed Core routes only. No publisher URL, local path, job ID or account token in the DTOs. */
interface PairedGgufApi {
    @POST("api/v2/mobile/model-download-offers")
    suspend fun review(@Body request: PairedGgufSelectionRequest, @Tag guard: PairedGgufDispatch): PairedGgufOfferDto

    @POST("api/v2/mobile/model-download-offers/{id}/start")
    suspend fun approve(@Path("id") id: String, @Body request: PairedGgufApprovalRequest, @Tag guard: PairedGgufDispatch): PairedGgufReceiptDto

    @GET("api/v2/mobile/model-download-offers/{id}")
    suspend fun receipt(@Path("id") id: String, @Tag guard: PairedGgufDispatch): PairedGgufReceiptDto
}

/** An in-process scope guard, never part of any HTTP request body. */
class PairedGgufDispatch(internal val isCurrent: () -> Boolean)

@Serializable
data class PairedGgufSelectionRequest(val requestId: String, val repoId: String, val revision: String, val repositoryPath: String)

@Serializable
data class PairedGgufApprovalRequest(val requestId: String, val confirm: Boolean)

@Serializable
data class PairedGgufSelectionDto(
    val repoId: String, val revision: String, val repositoryPath: String,
    val sizeBytes: Long, val sha256: String, val publisherLicense: String
)

@Serializable
data class PairedGgufOfferDto(
    val offerId: String, val requestId: String, val selection: PairedGgufSelectionDto, val expiresUtc: String
)

@Serializable
data class PairedGgufReceiptDto(
    val offerId: String, val offerRequestId: String, val startRequestId: String? = null,
    val state: String, val transferStatus: String? = null
)

private const val offerRoot = "/api/v2/mobile/model-download-offers"
private val offerLeaf = Regex("[0-9a-f]{64}")

internal fun isPairedGgufRoute(method: String, path: String): Boolean {
    if (path == offerRoot) return method == "POST"
    if (!path.startsWith("$offerRoot/")) return false
    val tail = path.removePrefix("$offerRoot/")
    return if (method == "GET") offerLeaf.matches(tail)
    else method == "POST" && tail.endsWith("/start") && offerLeaf.matches(tail.removeSuffix("/start"))
}
