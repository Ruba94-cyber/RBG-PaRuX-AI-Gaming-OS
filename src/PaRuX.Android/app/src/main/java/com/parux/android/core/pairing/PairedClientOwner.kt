package com.parux.android.core.pairing

/**
 * Publishes each client with the exact persisted snapshot it was built from.
 * Credential reads, writes and client publication share the store monitor; never do network I/O in it.
 */
internal class PairedClientOwner<Credential : Any, Client : Any>(
    private val storeMonitor: Any,
    private val load: () -> Credential?,
    private val save: (Credential) -> Unit,
    private val build: () -> Client?,
    private val publish: (Client?) -> Unit,
) {
    private var publishedClient: Client? = null
    private var publishedCredential: Credential? = null

    fun rebuild(): Client? = synchronized(storeMonitor) { rebuildLocked() }

    fun isCurrent(client: Client): Boolean = synchronized(storeMonitor) { currentCredentialLocked(client) != null }

    /** Read a local witness only for the exact published client and credential. */
    fun pairingEpoch(client: Client, select: (Credential) -> PairingEpoch?): PairingEpoch? =
        readCurrent(client, select)

    fun <Evidence : Any> readCurrent(client: Client, select: (Credential) -> Evidence?): Evidence? =
        synchronized(storeMonitor) { currentCredentialLocked(client)?.let(select) }

    /** Apply an update only to the same live client and full credential, even if a re-pair has saved
     * its replacement credentials but has not yet published its replacement client. */
    fun updateIfCurrent(client: Client, transform: (Credential) -> Credential?): Client? = synchronized(storeMonitor) {
        val original = currentCredentialLocked(client) ?: return@synchronized null
        val updated = transform(original) ?: return@synchronized null
        save(updated)
        rebuildLocked()
    }

    private fun currentCredentialLocked(client: Client): Credential? {
        if (publishedClient !== client) return null
        val current = load() ?: return null
        return current.takeIf { it == publishedCredential }
    }

    private fun rebuildLocked(): Client? {
        val credential = load()
        val client = if (credential != null) build() else null
        publishedClient = client
        publishedCredential = if (client != null) credential else null
        publish(client)
        return client
    }
}
