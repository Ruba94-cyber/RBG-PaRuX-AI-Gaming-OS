package com.parux.android.ui.tools

import com.parux.android.core.network.ModelFileOption
import com.parux.android.core.network.ModelSearchResult
import com.parux.android.core.network.PairedGgufOfferDto
import com.parux.android.core.network.PairedGgufReceiptDto
import com.parux.android.core.network.PairedGgufSelectionDto
import com.parux.android.core.network.isPairedGgufRoute
import java.time.Instant
import java.util.UUID
import org.junit.Assert.*
import org.junit.Test

class PairedGgufReviewTest {
    private val now = Instant.parse("2026-12-08T12:00:00Z").toEpochMilli()
    private val revision = "a".repeat(40)
    private val offerId = "b".repeat(64)
    private val nonce = UUID.fromString("0f701aeb-349a-4aeb-8348-c2bf405430bb")
    private val start = UUID.fromString("0facb93e-be69-4673-bf98-a9ddbc799eef")
    private val file = ModelFileOption("model.gguf", 400, repositoryPath = "nested/model.gguf")
    private val result = ModelSearchResult(repoId = "owner/repo", ggufFiles = listOf(file), repositoryRevision = revision)
    private val offer = PairedGgufOfferDto(offerId, nonce.toString(),
        PairedGgufSelectionDto("owner/repo", revision, "nested/model.gguf", 512, "c".repeat(64), "apache-2.0"),
        "2026-12-08T12:05:00+00:00")

    @Test
    fun legacy_search_fields_can_never_create_a_selection() {
        assertNull(PairedGgufCandidate.from(result.copy(repositoryRevision = null), file))
        assertNull(PairedGgufCandidate.from(result.copy(repositoryRevision = "main"), file))
        assertNull(PairedGgufCandidate.from(result, file.copy(repositoryPath = null)))
        assertNull(PairedGgufCandidate.from(result, file.copy(repositoryPath = "nested/../model.gguf")))
        assertNull(PairedGgufCandidate.from(result, file.copy(repositoryPath = "nested/another.gguf")))
        assertNull(PairedGgufCandidate.from(result, file.copy(fileName = "m-00001-of-00002.gguf",
            repositoryPath = "nested/m-00001-of-00002.gguf")))
        assertEquals("nested/model.gguf", PairedGgufCandidate.from(result, file)?.repositoryPath)
    }

    @Test
    fun review_uses_exact_offer_and_rejects_late_or_swapped_nonce() {
        val selected = PairedGgufCandidate.from(result, file)!!
        assertEquals(512L, PairedGgufReviewPolicy.reviewed(selected, nonce, offer, now)?.details?.selection?.sizeBytes)
        assertNull(PairedGgufReviewPolicy.reviewed(selected, start, offer, now))
        assertNull(PairedGgufReviewPolicy.reviewed(selected, nonce, offer, now + 301_000))
        assertNull(PairedGgufReviewPolicy.reviewed(selected, nonce, offer.copy(
            selection = offer.selection.copy(repositoryPath = "other/model.gguf")), now))
        assertNull(PairedGgufReviewPolicy.reviewed(selected, nonce, offer.copy(
            selection = offer.selection.copy(sha256 = "")), now))
        assertNull(PairedGgufReviewPolicy.reviewed(selected, nonce, offer.copy(
            selection = offer.selection.copy(publisherLicense = "invalid\nlicense")), now))
    }

    @Test
    fun receipts_require_both_nonces_and_preserve_unconfirmed_transfer_state() {
        val approved = PairedGgufReviewPolicy.reviewed(PairedGgufCandidate.from(result, file)!!, nonce, offer, now)!!
        val receipt = PairedGgufReceiptDto(offerId, nonce.toString(), start.toString(), "Queued")
        assertTrue(PairedGgufReviewPolicy.acceptedReceipt(approved, start, receipt))
        assertFalse(PairedGgufReviewPolicy.terminal(receipt))
        assertTrue(PairedGgufReviewPolicy.terminal(receipt.copy(transferStatus = "completed")))
        assertFalse(PairedGgufReviewPolicy.acceptedReceipt(approved, start, receipt.copy(startRequestId = null)))
        assertFalse(PairedGgufReviewPolicy.acceptedReceipt(approved, start, receipt.copy(offerRequestId = start.toString())))
        assertFalse(PairedGgufReviewPolicy.acceptedReceipt(approved, start, receipt.copy(offerId = "0".repeat(64))))
        assertFalse(PairedGgufReviewPolicy.acceptedReceipt(approved, start, receipt.copy(state = "AlreadyVerified", transferStatus = "completed")))
    }

    @Test
    fun dedicated_authorization_routes_never_accept_unrelated_or_legacy_paths() {
        val root = "/api/v2/mobile/model-download-offers"
        assertTrue(isPairedGgufRoute("POST", root))
        assertTrue(isPairedGgufRoute("GET", "$root/$offerId"))
        assertTrue(isPairedGgufRoute("POST", "$root/$offerId/start"))
        assertFalse(isPairedGgufRoute("POST", "/api/v1/models/downloads"))
        assertFalse(isPairedGgufRoute("GET", "$root/$offerId/start"))
        assertFalse(isPairedGgufRoute("POST", "$root/$offerId%2Fstart"))
    }
}
