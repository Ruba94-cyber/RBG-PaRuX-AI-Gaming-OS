package com.parux.android.ui.studio

import com.parux.android.core.ActiveProjectSelection
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PcStudioReadFenceTest {
    private data class FixtureClient(val label: String)

    @Test
    fun late_success_and_failure_cannot_publish_or_start_supervision_after_reconnect() = runBlocking {
        val fence = PcStudioReadFence<FixtureClient, ActiveProjectSelection>()
        val original = FixtureClient("PC")
        val replacement = FixtureClient("PC") // Equal data is not the same live client.
        val selection = ActiveProjectSelection(initialized = true, projectId = "pathless-id")
        var connection: FixtureClient? = original
        var status = "old snapshot"
        val monitored = mutableListOf<String>()
        val entered = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        val old = fence.begin(original, selection)
        val oldWork = launch {
            entered.complete(Unit)
            release.await()
            // The transport can finish after cancellation or replacement.
            fence.publish(old, connection, selection) {
                status = "old late success"
                monitored += "old task"
            }
            fence.publish(old, connection, selection) { status = "old late failure" }
        }

        entered.await()
        connection = null
        assertFalse(fence.owns(old, connection))
        fence.invalidate()
        status = "disconnected"
        connection = replacement
        val fresh = fence.begin(replacement, selection)
        fence.publish(fresh, connection, selection) {
            status = "fresh status"
            monitored += "fresh task"
        }
        release.complete(Unit)
        oldWork.join()

        assertEquals("fresh status", status)
        assertEquals(listOf("fresh task"), monitored)
        assertFalse(fence.allows(old, replacement, selection))
        assertTrue(fence.allows(fresh, replacement, selection))
    }

    @Test
    fun newer_refresh_or_owner_scope_change_blocks_old_results_without_changing_preference() {
        val fence = PcStudioReadFence<FixtureClient, ActiveProjectSelection>()
        val client = FixtureClient("PC")
        val firstProject = ActiveProjectSelection(initialized = true, projectId = "old")
        val noProject = ActiveProjectSelection(initialized = true, projectId = null)
        val original = fence.begin(client, firstProject)
        val second = fence.begin(client, firstProject)
        var applied = 0
        fence.publish(original, client, firstProject) { applied++ }
        fence.publish(second, client, noProject) { applied++ }
        assertEquals(0, applied)
        assertTrue(fence.owns(second, client))
        val new = fence.begin(client, noProject)
        fence.publish(new, client, noProject) { applied++ }
        assertEquals(1, applied)
    }
}
