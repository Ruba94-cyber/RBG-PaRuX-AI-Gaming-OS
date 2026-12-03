package com.parux.android.ui.jobs

import kotlin.coroutines.cancellation.CancellationException

/** Main-thread, reference-based ownership; structurally equal clients need not represent the same pairing. */
internal class JobsCreateOwner<Client : Any, Route> {
    class Attempt<Client : Any, Route>(val client: Client, val route: Route) {
        fun isFor(currentClient: Client?, currentRoute: Route): Boolean =
            currentClient === client && currentRoute == route
    }

    private var active: Attempt<Client, Route>? = null

    fun begin(displayed: Client?, displayedRoute: Route, current: Client?, route: Route): Attempt<Client, Route>? {
        if (displayed == null || displayed !== current || displayedRoute != route ||
            active?.isFor(current, route) == true) return null
        return Attempt(displayed, route).also { active = it }
    }

    fun retireUnless(current: Client?, route: Route) {
        if (active?.isFor(current, route) != true) active = null
    }

    suspend fun execute(
        attempt: Attempt<Client, Route>,
        current: () -> Pair<Client?, Route>,
        submit: suspend (Client) -> Unit,
        onAccepted: () -> Unit,
        onUnconfirmed: (Exception) -> Unit,
        onFinished: () -> Unit
    ) {
        fun owns(): Boolean {
            val (client, route) = current()
            return active === attempt && attempt.isFor(client, route)
        }

        if (!owns()) return
        try {
            try {
                submit(attempt.client)
            } catch (cancelled: CancellationException) {
                if (owns()) onUnconfirmed(cancelled)
                throw cancelled
            } catch (failure: Exception) {
                if (owns()) onUnconfirmed(failure)
                return
            }
            if (owns()) onAccepted()
        } finally {
            // An old coroutine may finish its transport, but it cannot touch a
            // replacement attempt's busy state or feedback.
            if (owns()) {
                active = null
                onFinished()
            }
        }
    }
}
