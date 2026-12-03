package com.parux.android.ui.settings

import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

class SettingsConnectionProbeTest {
    @Test fun lateRejectionFromOldPcCannotReplaceCurrentHealth() = runBlocking {
        val probe = SettingsConnectionProbe<Any, String>()
        val previous = Any()
        var client = previous
        val old = probe.begin(previous, "LAN", 0)!!
        val pending = CompletableDeferred<Unit>()
        val statuses = mutableListOf<SettingsConnectionStatus>()
        val oldJob = launch(start = CoroutineStart.UNDISPATCHED) {
            probe.run<String>(old, { probe.owns(old, client, "LAN", 0) },
                health = { pending.await(); throw IOException() },
                classifyFailure = { settingsConnectionFailure(401, true) },
                publish = { status, _ -> statuses += status },
                ancillary = { error("stale diagnostics") })
        }

        client = Any()
        val replacement = probe.begin(client, "LAN", 0)!!
        probe.run(replacement, { probe.owns(replacement, client, "LAN", 0) },
            health = { "current" }, classifyFailure = { error("current health succeeded") },
            publish = { status, result -> statuses += status; assertEquals("current", result) },
            ancillary = { assertEquals(listOf(SettingsConnectionStatus.Reachable), statuses); assertSame(client, it) })
        pending.complete(Unit)
        oldJob.join()

        assertEquals(listOf(SettingsConnectionStatus.Reachable), statuses)
    }

    @Test fun routeChangeAndReadOnlyRetryInvalidatePreviousAttemptWithoutReplacingClient() {
        val probe = SettingsConnectionProbe<Any, String>()
        val client = Any()
        val lan = probe.begin(client, "LAN", 0)!!
        assertFalse(probe.owns(lan, client, "TUNNEL", 0))
        val tunnel = probe.begin(client, "TUNNEL", 0)!!
        assertFalse(probe.owns(tunnel, client, "TUNNEL", 1))
        val retry = probe.begin(client, "TUNNEL", 1)!!
        assertTrue(probe.owns(retry, client, "TUNNEL", 1))
        assertSame(client, retry.client)
        assertNull(probe.begin(null, "TUNNEL", 1))
        assertFalse(probe.owns(retry, client, "TUNNEL", 1))
    }

    @Test fun probeCancellationIsNotReportedAsOffline() = runBlocking {
        val probe = SettingsConnectionProbe<Any, String>()
        val client = Any()
        val attempt = probe.begin(client, "LAN", 0)!!
        var propagated = false
        try {
            probe.run<String>(attempt, { true }, health = { throw CancellationException() },
                classifyFailure = { error("cancel is not a connection result") },
                publish = { _, _ -> error("cancel must not replace health") },
                ancillary = { error("cancel must not trigger diagnostics") })
        } catch (_: CancellationException) { propagated = true }
        assertTrue(propagated)
    }

    @Test fun currentFailuresAreDistinguishedAndDoNotRunDiagnostics() = runBlocking {
        val probe = SettingsConnectionProbe<Any, String>()
        val client = Any()
        val cases = mapOf(
            401 to SettingsConnectionStatus.RepairRequired,
            403 to SettingsConnectionStatus.Forbidden,
            500 to SettingsConnectionStatus.Unavailable,
            null to SettingsConnectionStatus.Offline,
        )
        for ((code, expected) in cases) {
            val attempt = probe.begin(client, "LAN", 0)!!
            val statuses = mutableListOf<SettingsConnectionStatus>()
            probe.run<String>(attempt, { probe.owns(attempt, client, "LAN", 0) },
                health = { throw IOException("inert") },
                classifyFailure = { settingsConnectionFailure(code, it is IOException) },
                publish = { status, value -> assertNull(value); statuses += status },
                ancillary = { error("failure did not authorize diagnostics") })
            assertEquals(listOf(expected), statuses)
        }
        assertEquals(SettingsConnectionStatus.Unavailable, settingsConnectionFailure(null, false))
    }
}
