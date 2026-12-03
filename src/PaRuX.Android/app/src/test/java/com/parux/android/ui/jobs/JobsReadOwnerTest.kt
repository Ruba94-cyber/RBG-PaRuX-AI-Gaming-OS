package com.parux.android.ui.jobs

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class JobsReadOwnerTest {
    // Equal metadata is not proof the old authenticated connection still owns a read.
    private data class Client(val endpoint: String)

    @Test
    fun replacement_or_disconnect_rejects_a_late_result_even_before_collector_runs() {
        val owner = JobsReadOwner<Client>()
        val old = Client("local")
        val replacement = old.copy()
        val pending = owner.begin(old)
        assertTrue(owner.owns(pending, old))
        assertFalse(owner.owns(pending, replacement))
        assertFalse(owner.owns(pending, null))

        val new = owner.begin(replacement)
        assertFalse(owner.owns(pending, replacement))
        assertTrue(owner.owns(new, replacement))
    }

    @Test
    fun stop_and_reopening_same_connection_does_not_revalidate_old_tab() {
        val owner = JobsReadOwner<Client>()
        val core = Client("local")
        val pending = owner.begin(core)
        owner.stop()
        assertFalse(owner.owns(pending, core))

        val current = owner.begin(core)
        assertFalse(owner.owns(pending, core))
        assertTrue(owner.owns(current, core))
    }
    @Test
    fun retiring_one_visible_surface_does_not_stop_polling_for_the_other() {
        val observers = JobsPollObservers()
        val jobs = observers.add()
        val gallery = observers.add()
        assertFalse(observers.remove(jobs))
        assertFalse(observers.remove(jobs))
        assertFalse(observers.remove(Any()))
        assertTrue(observers.remove(gallery))
        assertFalse(observers.remove(gallery))
    }
}
