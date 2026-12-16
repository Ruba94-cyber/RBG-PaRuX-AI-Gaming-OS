package com.parux.android.ui.chat

/** Private transcript custody follows the exact paired client publication, never a reused token or address. */
internal class ChatPrivatePairedVisit<Client : Any>(initial: Client?) {
    @Volatile private var observed = initial

    // Only the owning ViewModel observes publications. A different instance also
    // covers a conflated forget/re-pair; an offline route on this client is not a replacement.
    fun observe(client: Client?): Boolean {
        if (client === observed) return false
        observed = client
        return true
    }

    fun admits(client: Client?): Boolean = client != null && client === observed
}
