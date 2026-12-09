package com.parux.android.ui.goals

/** UI-thread request identity, separate from a credential itself. */
internal class GoalClientEpoch<C : Any> {
    class Lease<C : Any>(val client: C)

    private var active: Lease<C>? = null

    fun adopt(client: C?): Boolean {
        if (active?.client === client) return false
        active = client?.let { Lease(it) }
        return true
    }

    fun borrow(client: C?): Lease<C>? = active?.takeIf { it.client === client }

    fun owns(lease: Lease<C>, client: C?): Boolean = active === lease && lease.client === client
}
