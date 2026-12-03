package com.parux.android.ui.chat

import java.io.IOException
import kotlin.coroutines.Continuation
import kotlin.coroutines.resume
import kotlin.coroutines.suspendCoroutine
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import org.junit.Assert.*
import org.junit.Test

class ChatCoreHealthRefreshTest {
    private data class Client(val route: String, val token: String = "fixture-only")

    private class Fixture(scope: CoroutineScope) {
        var current: Client? = null
        var provenGaming = false
        var healthKnown = false
        var displayedProfile: String? = null
        var voiceOn = true
        var voiceStops = 0
        val gamerRequests = mutableListOf<Client>()
        val profileRequests = mutableListOf<Client>()
        var gaming: suspend (Client) -> Boolean = { false }
        var profile: suspend (Client) -> String = { "STANDARD" }
        val refresh = ChatCoreHealthRefresh(
            scope = scope,
            currentClient = { current },
            resetStatus = { healthKnown = false; displayedProfile = null },
            readGaming = { gamerRequests += it; gaming(it) },
            readProfile = { profileRequests += it; profile(it) },
            commitGaming = { provenGaming = it; healthKnown = true },
            stopVoiceForGaming = { if (voiceOn) { voiceStops++; voiceOn = false } },
            commitProfile = { displayedProfile = it },
        )

        fun bind(client: Client?) {
            current = client
            refresh.replace(client)
        }
    }

    @Test
    fun offlineToPairedReadsBothAndCurrentGamingStopsVoice() = runBlocking {
        val fixture = Fixture(this)
        fixture.bind(null)
        yield()
        assertTrue(fixture.gamerRequests.isEmpty())
        assertNull(fixture.displayedProfile)

        val lan = Client("lan")
        fixture.gaming = { true }
        fixture.profile = { "UNCENSORED" }
        fixture.bind(lan)
        yield()
        assertEquals(listOf(lan), fixture.gamerRequests)
        assertEquals(listOf(lan), fixture.profileRequests)
        assertTrue(fixture.healthKnown)
        assertTrue(fixture.provenGaming)
        assertEquals("UNCENSORED", fixture.displayedProfile)
        assertEquals(1, fixture.voiceStops)
    }

    @Test
    fun lateGamingOnFromOldSameTokenLanDoesNotStopVoiceOrRequestOldProfile() = runBlocking {
        val fixture = Fixture(this)
        val lan = Client("lan")
        val tunnel = Client("tunnel", lan.token)
        var oldHealth: Continuation<Boolean>? = null
        fixture.gaming = { client -> if (client === lan) suspendCoroutine { oldHealth = it } else false }
        fixture.profile = { "new-profile" }
        try {
            fixture.bind(lan)
            yield()
            assertNotNull(oldHealth)
            fixture.bind(tunnel)
            assertFalse(fixture.healthKnown)
            assertNull(fixture.displayedProfile)
            yield()
            assertEquals("new-profile", fixture.displayedProfile)
            val lateReply = checkNotNull(oldHealth)
            oldHealth = null
            lateReply.resume(true) // Deliberately resumes even after old request cancellation.
            yield()
            assertTrue(fixture.healthKnown)
            assertFalse(fixture.provenGaming)
            assertTrue(fixture.voiceOn)
            assertEquals(0, fixture.voiceStops)
            assertEquals(listOf(lan, tunnel), fixture.gamerRequests)
            assertEquals(listOf(tunnel), fixture.profileRequests)
        } finally {
            oldHealth?.resume(true)
        }
    }

    @Test
    fun clientReferenceChangeFencesCompletionEvenBeforeCollectorRestartsRefresh() = runBlocking {
        val fixture = Fixture(this)
        val old = Client("lan")
        val replacement = old.copy() // Equal descriptor, different actual client.
        var oldHealth: Continuation<Boolean>? = null
        fixture.gaming = { suspendCoroutine { oldHealth = it } }
        try {
            fixture.bind(old)
            yield()
            val lateReply = checkNotNull(oldHealth)
            oldHealth = null
            fixture.current = replacement // No new generation and no Job cancellation yet.
            lateReply.resume(true)
            yield()
            assertFalse(fixture.healthKnown)
            assertFalse(fixture.provenGaming)
            assertTrue(fixture.profileRequests.isEmpty())
            assertEquals(0, fixture.voiceStops)
        } finally {
            oldHealth?.resume(true)
        }
    }

    @Test
    fun generationRejectsOldProfileAfterSameObjectRefreshAndUnknownDoesNotClearGaming() = runBlocking {
        val fixture = Fixture(this)
        val lan = Client("lan")
        var oldProfile: Continuation<String>? = null
        fixture.gaming = { true }
        fixture.profile = { suspendCoroutine { oldProfile = it } }
        try {
            fixture.bind(lan)
            yield()
            assertTrue(fixture.healthKnown)
            assertTrue(fixture.provenGaming)
            assertNotNull(oldProfile)

            fixture.gaming = { throw IOException("inert unavailable health") }
            fixture.profile = { "new-profile" }
            fixture.bind(lan) // Exactly the same reference; the generation still advances.
            yield()
            assertFalse(fixture.healthKnown)
            assertTrue(fixture.provenGaming)
            assertEquals("new-profile", fixture.displayedProfile)
            val lateReply = checkNotNull(oldProfile)
            oldProfile = null
            lateReply.resume("previous-profile")
            yield()
            assertEquals("new-profile", fixture.displayedProfile)
            fixture.bind(null)
            assertFalse(fixture.healthKnown)
            assertNull(fixture.displayedProfile)
            assertTrue(fixture.provenGaming)
        } finally {
            oldProfile?.resume("previous-profile")
        }
    }
}
