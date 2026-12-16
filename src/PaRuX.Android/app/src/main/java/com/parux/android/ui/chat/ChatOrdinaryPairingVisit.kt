package com.parux.android.ui.chat

import com.parux.android.core.pairing.PairingEpoch

/** A live ordinary transcript belongs to one observed local pairing visit, not to a token or URL. */
internal class ChatOrdinaryPairingVisit<Client : Any> {
    internal class Route<Client : Any>(val client: Client, val epoch: PairingEpoch?)
    internal class Visit

    private data class Observed<Client : Any>(val route: Route<Client>, val visit: Visit)

    @Volatile private var observed: Observed<Client>? = null

    /** Only the owning ViewModel observes publications. A verified same-epoch route rebuild keeps
     * the transcript; a legacy route without an epoch proves only its exact existing client. */
    fun observe(route: Route<Client>?): Boolean {
        val previous = observed
        if (route == null) {
            observed = null
            return previous != null
        }
        if (previous != null && samePairing(previous.route, route)) {
            observed = Observed(route, previous.visit)
            return false
        }
        observed = Observed(route, Visit())
        return previous != null
    }

    fun capture(route: Route<Client>?): Visit? {
        val current = observed ?: return null
        return current.visit.takeIf { route != null && samePairing(current.route, route) }
    }

    fun admits(visit: Visit?, route: Route<Client>?): Boolean =
        visit != null && capture(route) === visit

    private fun samePairing(first: Route<Client>, next: Route<Client>): Boolean =
        if (first.epoch != null) first.epoch == next.epoch
        else first.client === next.client && next.epoch == null
}
