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

/** Immutable UI custody captured with the private conversation, not with a render or request.
 * A truly neutral unpaired draft is distinct from a paired visit whose weak owner was retired. */
class ChatPrivateDisplayVisit internal constructor(client: Any?) {
    private val clientReference = client?.let { java.lang.ref.WeakReference(it) }

    internal fun allows(currentClient: Any?): Boolean = if (clientReference == null) {
        currentClient == null
    } else {
        currentClient != null && clientReference.get() === currentClient
    }
}
