package com.parux.android.ui.jobs

import kotlin.coroutines.cancellation.CancellationException

enum class JobsCancelPhase { Requesting, AcceptedAwaitingTerminal, Unconfirmed }

/** Main-confined. Missing or nonterminal polls do not authorize repeating an uncertain request. */
internal class JobsCancellation<C : Any, R>(private val limit: Int = 128) {
    class Attempt<C : Any, R>(val id: String, val client: C, val route: R)
    private data class Row<C : Any, R>(val attempt: Attempt<C, R>?, val phase: JobsCancelPhase)
    private var owner: C? = null
    private val rows = LinkedHashMap<String, Row<C, R>>()

    init { require(limit > 0) }

    fun retireUnless(client: C?, route: R) {
        if (owner !== client) {
            owner = client
            rows.clear()
            return
        }
        rows.replaceAll { _, row ->
            if (row.attempt != null && row.attempt.route != route)
                Row(null, JobsCancelPhase.Unconfirmed) else row
        }
    }

    fun begin(id: String, shown: C, shownRoute: R, current: C?, route: R, rowStatus: String): Attempt<C, R>? {
        retireUnless(current, route)
        if (shown !== current || shownRoute != route || id.isBlank() || id.length > 128 ||
            (rowStatus != "queued" && rowStatus != "running") || id in rows || !hasCapacity()) return null
        return Attempt(id, shown, route).also { rows[id] = Row(it, JobsCancelPhase.Requesting) }
    }

    private fun owns(attempt: Attempt<C, R>, current: C?, route: R): Boolean =
        current === attempt.client && owner === current && attempt.route == route && rows[attempt.id]?.attempt === attempt

    suspend fun execute(
        attempt: Attempt<C, R>,
        current: () -> Pair<C?, R>,
        send: suspend (C, String) -> Unit,
        changed: () -> Unit
    ) {
        fun stillOwns(): Boolean {
            val (client, route) = current()
            return owns(attempt, client, route)
        }
        if (!stillOwns()) return
        val phase = try {
            send(attempt.client, attempt.id)
            JobsCancelPhase.AcceptedAwaitingTerminal
        } catch (cancelled: CancellationException) {
            if (stillOwns()) {
                rows[attempt.id] = Row(null, JobsCancelPhase.Unconfirmed)
                changed()
            }
            throw cancelled
        } catch (_: Exception) {
            JobsCancelPhase.Unconfirmed
        }
        if (stillOwns()) {
            rows[attempt.id] = Row(null, phase)
            changed()
        }
    }

    fun observeFreshRows(client: C, route: R, current: C?, currentRoute: R, fresh: List<Pair<String, String>>) {
        if (client !== current || route != currentRoute) return
        retireUnless(current, currentRoute)
        if (rows.isEmpty()) return
        val reported = HashSet<String>()
        val terminal = HashSet<String>()
        for ((id, status) in fresh) {
            if (id !in rows) continue
            if (!reported.add(id)) terminal.remove(id)
            else if (status == "completed" || status == "failed" || status == "cancelled") terminal.add(id)
        }
        terminal.forEach { rows.remove(it) }
    }

    fun snapshot(): Map<String, JobsCancelPhase> = rows.mapValues { it.value.phase }
    fun hasCapacity(): Boolean = rows.size < limit
}
