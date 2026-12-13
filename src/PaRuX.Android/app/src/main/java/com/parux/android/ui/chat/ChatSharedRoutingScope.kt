package com.parux.android.ui.chat

/** Exact paired route and ordinary Chat visit from which a shared setting was requested. */
internal class ChatSharedRoutingScope<Client : Any>(
    private val client: Client,
    private val ordinaryVisit: Any,
) {
    fun isCurrent(currentClient: Client?, currentVisit: Any?): Boolean =
        client === currentClient && ordinaryVisit === currentVisit

    /** Do not start a retired operation or publish its result into a different visit. */
    suspend fun <T> runIfCurrent(
        currentClient: () -> Client?,
        currentVisit: () -> Any?,
        operation: suspend (Client) -> T,
    ): T? {
        if (!isCurrent(currentClient(), currentVisit())) return null
        val result = operation(client)
        return result.takeIf { isCurrent(currentClient(), currentVisit()) }
    }
}
