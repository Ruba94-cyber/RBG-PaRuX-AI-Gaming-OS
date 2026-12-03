package com.parux.android.ui.tools

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.withTimeoutOrNull

/** Main-confined action tickets. Identity is the exact client instance and route seen on selection. */
internal class DocumentUploadOwner<C : Any, R> {
    class Selection<C : Any, R>(val client: C, val route: R)
    class Receipt<C : Any, R>(val selection: Selection<C, R>, val sourceId: String)

    private var activeSelection: Selection<C, R>? = null
    private var activeReceipt: Receipt<C, R>? = null

    fun begin(client: C?, route: R): Selection<C, R>? {
        if (client == null || activeSelection != null) return null
        return Selection(client, route).also { activeSelection = it }
    }

    fun owns(selection: Selection<C, R>, client: C?, route: R): Boolean =
        activeSelection === selection && selection.client === client && selection.route == route

    fun abandon(selection: Selection<C, R>) {
        if (activeSelection === selection) activeSelection = null
    }

    fun accept(selection: Selection<C, R>, client: C?, route: R, sourceId: String): Receipt<C, R>? {
        if (!owns(selection, client, route) || sourceId.isBlank() || sourceId.length > 128 ||
            sourceId.any { it.isISOControl() }) return null
        activeSelection = null
        return Receipt(selection, sourceId).also { activeReceipt = it }
    }

    fun owns(receipt: Receipt<C, R>, client: C?, route: R): Boolean =
        activeReceipt === receipt && receipt.selection.client === client && receipt.selection.route == route

    fun retireUnless(client: C?, route: R): Boolean {
        val selection = activeSelection
        val receipt = activeReceipt
        val dropSelection = selection != null && (selection.client !== client || selection.route != route)
        val dropReceipt = receipt != null && (receipt.selection.client !== client || receipt.selection.route != route)
        if (dropSelection) activeSelection = null
        if (dropReceipt) activeReceipt = null
        return dropSelection || dropReceipt
    }
}

/** A bounded read of the original inbox's status; no status proves a particular file is indexed. */
internal suspend fun <S> pollOwnedDocument(
    current: () -> Boolean, read: suspend () -> S, status: (S) -> String,
    publish: (S) -> Unit, attempts: Int = 400, maxMisses: Int = 5,
    budgetMs: Long = 600_000, intervalMs: Long = 1_500,
): Boolean = withTimeoutOrNull(budgetMs) {
    var misses = 0
    repeat(attempts) {
        if (!current()) return@withTimeoutOrNull false
        val value = try { withTimeoutOrNull(8_000) { read() } }
        catch (cancel: CancellationException) { throw cancel }
        catch (_: Exception) { null }
        if (!current()) return@withTimeoutOrNull false
        val phase = value?.let(status)
        if (value != null && phase in setOf("running", "paused", "deferred", "done", "failed", "cancelled")) {
            publish(value)
            if (phase == "done" || phase == "failed" || phase == "cancelled") return@withTimeoutOrNull true
            misses = 0
        } else if (++misses >= maxMisses) return@withTimeoutOrNull false
        delay(intervalMs)
    }
    false
} ?: false
