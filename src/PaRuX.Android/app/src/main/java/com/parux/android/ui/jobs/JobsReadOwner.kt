package com.parux.android.ui.jobs

/**
 * Main-thread ownership of jobs polling. StateFlow collection alone cannot stop a response
 * that's already finished when the paired client changes, or when the tab leaves and returns.
 */
internal class JobsReadOwner<Client : Any> {
    class Session<Client : Any>(val client: Client)

    private var session: Session<Client>? = null

    fun begin(client: Client): Session<Client> = Session(client).also { session = it }

    fun stop() { session = null }

    fun owns(read: Session<Client>, currentClient: Client?): Boolean =
        session === read && read.client === currentClient
}

/** Release only the lease returned to the disposing surface. Main-thread only. */
internal class JobsPollObservers {
    private val visible = mutableSetOf<Any>()

    fun add(): Any = Any().also(visible::add)

    /** True only on transition from one or more subscribers to none. */
    fun remove(lease: Any): Boolean = visible.remove(lease) && visible.isEmpty()
}
