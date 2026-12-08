package com.parux.android.ui.tools

import com.parux.android.core.network.ModelFileOption
import com.parux.android.core.network.ModelSearchResult
import com.parux.android.core.network.PairedGgufOfferDto
import com.parux.android.core.network.PairedGgufReceiptDto
import java.time.Instant
import java.util.UUID

/** An immutable public publisher selection, not a local filesystem path or URL. */
data class PairedGgufCandidate(val repoId: String, val revision: String, val repositoryPath: String) {
    companion object {
        private val repo = Regex("[A-Za-z0-9][A-Za-z0-9_.-]{0,94}[A-Za-z0-9]|[A-Za-z0-9]")
        private val revisionId = Regex("[0-9a-f]{40}")
        private val splitSet = Regex("(?i)-[0-9]{5}-of-[0-9]{5}\\.gguf$")

        fun from(result: ModelSearchResult, file: ModelFileOption): PairedGgufCandidate? {
            val revision = result.repositoryRevision?.takeIf(revisionId::matches) ?: return null
            val parts = result.repoId.split('/')
            val path = file.repositoryPath ?: return null
            val segments = path.split('/')
            if (parts.size != 2 || parts.any { !repo.matches(it) } || path.length > 512 ||
                segments.size !in 1..16 || segments.any { part ->
                    part.length !in 1..240 || part != part.trim() || part.endsWith('.') ||
                        part.any { it.isISOControl() || Character.getType(it) == Character.FORMAT.toInt() ||
                            it in "\\:<>\"|?*#%" }
                }) return null
            val leaf = segments.last()
            if (leaf != file.fileName || leaf.length <= 5 || !leaf.endsWith(".gguf", ignoreCase = true)
                || splitSet.containsMatchIn(leaf)) return null
            return PairedGgufCandidate(result.repoId, revision, path)
        }
    }
}

data class PairedGgufReviewedOffer(val details: PairedGgufOfferDto, val expiresAtMillis: Long)

internal object PairedGgufReviewPolicy {
    private val hash = Regex("[0-9a-f]{64}")
    private val license = Regex("[A-Za-z0-9][A-Za-z0-9 .()+-]{0,199}")
    private const val maxSize = 700L * 1024 * 1024 * 1024
    private const val maxReviewMillis = 6 * 60_000L // Core offers five minutes; tolerate small clock differences.

    fun reviewed(candidate: PairedGgufCandidate, nonce: UUID, offer: PairedGgufOfferDto,
        nowMillis: Long): PairedGgufReviewedOffer? {
        val pin = offer.selection
        if (!hash.matches(offer.offerId) || offer.requestId != nonce.toString() ||
            pin.repoId != candidate.repoId || pin.revision != candidate.revision || pin.repositoryPath != candidate.repositoryPath
            || pin.sizeBytes !in 1..maxSize || !hash.matches(pin.sha256) || !license.matches(pin.publisherLicense))
            return null
        val expires = runCatching { Instant.parse(offer.expiresUtc).toEpochMilli() }.getOrNull() ?: return null
        if (expires <= nowMillis || expires > nowMillis + maxReviewMillis) return null
        return PairedGgufReviewedOffer(offer, expires)
    }

    /** A receipt for an earlier offer/approval must not become status of the visible selection. */
    fun acceptedReceipt(offer: PairedGgufReviewedOffer, startNonce: UUID, receipt: PairedGgufReceiptDto): Boolean {
        if (receipt.offerId != offer.details.offerId || receipt.offerRequestId != offer.details.requestId ||
            receipt.startRequestId != startNonce.toString()) return false
        return when (receipt.state) {
            "Claimed", "Uncertain", "AlreadyVerified", "Refused", "Expired" -> receipt.transferStatus == null
            "Queued" -> receipt.transferStatus == null || receipt.transferStatus in
                setOf("queued", "downloading", "retrying", "paused", "completed", "failed", "cancelled")
            else -> false
        }
    }

    fun terminal(receipt: PairedGgufReceiptDto): Boolean =
        receipt.state in setOf("AlreadyVerified", "Refused", "Expired") ||
            receipt.state == "Queued" && receipt.transferStatus in setOf("completed", "failed", "cancelled")
}
