package com.parux.android.core.pairing

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class PairedClientOwnerTest {
    private data class Credential(val computer: String, val tunnel: String)
    private data class Client(val credential: Credential)

    private class Fixture {
        val lock = Any()
        val pcA = Credential("PC-A", "https://original-a.example.invalid")
        val pcB = Credential("PC-B", "https://original-b.example.invalid")
        var stored: Credential? = pcA
        var live: Client? = null
        var refreshWrites = 0
        val owner = PairedClientOwner(
            storeMonitor = lock,
            load = { stored },
            save = { refreshWrites++; stored = it },
            build = { stored?.let(::Client) },
            publish = { live = it },
        )

        fun saveFromPairing(credential: Credential?) = synchronized(lock) { stored = credential }

        fun rotate(client: Client, tunnel: String): Client? =
            owner.updateIfCurrent(client) { original ->
                TunnelAddressRefresh.newAddressToStore(original.tunnel, tunnel)?.let { original.copy(tunnel = it) }
            }
    }

    @Test
    fun delayedOldAddressCannotChangeSavedReplacementBeforeItsClientIsPublished() = runBlocking {
        val fixture = Fixture()
        val oldClient = checkNotNull(fixture.owner.rebuild())
        assertTrue(fixture.owner.isCurrent(oldClient))
        val response = CompletableDeferred<String>()
        val pending = async(start = CoroutineStart.UNDISPATCHED) { fixture.rotate(oldClient, response.await()) }

        fixture.saveFromPairing(fixture.pcB)
        // The pairing screen has persisted B, but its refreshClient call has not run yet.
        assertSame(oldClient, fixture.live)
        assertFalse(fixture.owner.isCurrent(oldClient))
        response.complete("https://rotated-a.example.invalid")
        assertNull(pending.await())
        assertEquals(fixture.pcB, fixture.stored)
        assertEquals(0, fixture.refreshWrites)
        assertEquals(fixture.pcB, fixture.owner.rebuild()?.credential)
    }

    @Test
    fun delayedOldAddressCannotOverwriteReplacementClientAndOwner() = runBlocking {
        val fixture = Fixture()
        val oldClient = checkNotNull(fixture.owner.rebuild())
        val response = CompletableDeferred<String>()
        val pending = async(start = CoroutineStart.UNDISPATCHED) { fixture.rotate(oldClient, response.await()) }

        fixture.saveFromPairing(fixture.pcB)
        val current = checkNotNull(fixture.owner.rebuild())
        response.complete("https://rotated-a.example.invalid")
        assertNull(pending.await())
        assertSame(current, fixture.live)
        assertEquals(fixture.pcB, fixture.stored)
        assertEquals(0, fixture.refreshWrites)
    }

    @Test
    fun sameOwnerRotationPersistsAndPublishesOnlyForExactCurrentClient() {
        val fixture = Fixture()
        val oldClient = checkNotNull(fixture.owner.rebuild())
        val sameCredentialNewClient = checkNotNull(fixture.owner.rebuild())
        assertEquals(oldClient, sameCredentialNewClient)
        assertNotSame(oldClient, sameCredentialNewClient)
        assertNull(fixture.rotate(oldClient, "https://late-old-route.example.invalid"))

        assertNull(fixture.rotate(sameCredentialNewClient, "http://ineligible.example.invalid"))
        assertNull(fixture.rotate(sameCredentialNewClient, "https://original-a.example.invalid/"))
        assertEquals(0, fixture.refreshWrites)
        val replacement = checkNotNull(fixture.rotate(sameCredentialNewClient, " https://rotated-a.example.invalid/ "))
        assertEquals(fixture.pcA.copy(tunnel = "https://rotated-a.example.invalid"), fixture.stored)
        assertEquals(fixture.stored, replacement.credential)
        assertSame(replacement, fixture.live)
        assertEquals(1, fixture.refreshWrites)
        assertTrue(fixture.owner.isCurrent(replacement))
        assertFalse(fixture.owner.isCurrent(sameCredentialNewClient))
    }

    @Test
    fun aForgottenOwnerCannotBeResurrectedByLateTunnelMetadata() {
        val fixture = Fixture()
        val oldClient = checkNotNull(fixture.owner.rebuild())
        fixture.saveFromPairing(null)
        assertNull(fixture.rotate(oldClient, "https://late.example.invalid"))
        assertNull(fixture.stored)
        assertNull(fixture.owner.rebuild())
        assertNull(fixture.live)
        assertEquals(0, fixture.refreshWrites)
    }
}
