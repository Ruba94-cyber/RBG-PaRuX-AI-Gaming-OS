package com.parux.android.ui.settings

import kotlinx.coroutines.CancellationException

enum class SettingsConnectionStatus { Unpaired, Checking, Reachable, Offline, RepairRequired, Forbidden, Unavailable }

/** Publishes only current client and route observations. Cancelling an old transport alone is not a fence. */
internal class SettingsConnectionProbe<C : Any, R> {
    class Attempt<C : Any, R>(val client: C, val route: R, val revision: Long)
    private var active: Attempt<C, R>? = null

    fun begin(client: C?, route: R, revision: Long): Attempt<C, R>? =
        client?.let { Attempt(it, route, revision) }.also { active = it }

    fun owns(attempt: Attempt<C, R>, client: C?, route: R, revision: Long): Boolean =
        active === attempt && attempt.client === client && attempt.route == route && attempt.revision == revision

    suspend fun <H> run(
        attempt: Attempt<C, R>, current: () -> Boolean,
        health: suspend (C) -> H, classifyFailure: (Exception) -> SettingsConnectionStatus,
        publish: (SettingsConnectionStatus, H?) -> Unit, ancillary: suspend (C) -> Unit,
    ) {
        if (!current()) return
        val result = try { health(attempt.client) }
        catch (e: CancellationException) { throw e }
        catch (e: Exception) { if (current()) publish(classifyFailure(e), null); return }
        if (!current()) return
        publish(SettingsConnectionStatus.Reachable, result)
        if (current()) ancillary(attempt.client)
    }
}

internal fun settingsConnectionFailure(httpStatus: Int?, isIo: Boolean): SettingsConnectionStatus = when {
    httpStatus == 401 -> SettingsConnectionStatus.RepairRequired
    httpStatus == 403 -> SettingsConnectionStatus.Forbidden
    httpStatus != null -> SettingsConnectionStatus.Unavailable
    isIo -> SettingsConnectionStatus.Offline
    else -> SettingsConnectionStatus.Unavailable
}
