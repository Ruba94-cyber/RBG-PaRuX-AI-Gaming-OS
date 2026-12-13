package com.parux.android.ui.chat

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Test

@OptIn(kotlinx.coroutines.ExperimentalCoroutinesApi::class)
class ChatSharedRoutingScopeTest {
    private data class Client(val pairedOwner: String)

    private class Fixture {
        val original = Client("owner")
        var client: Client? = original
        val ordinary = Any()
        var visit: Any? = ordinary
        val scope = ChatSharedRoutingScope(original, ordinary)
        val requests = mutableListOf<Client>()

        suspend fun submit(persist: suspend () -> String = { "confirmed" }): String? =
            scope.runIfCurrent({ client }, { visit }) {
                requests += it
                persist()
            }
    }

    @Test
    fun ordinaryTapUsesExactCurrentPairedClientAndPublishesItsResult() = runTest {
        val fixture = Fixture()
        assertEquals("confirmed", fixture.submit())
        assertSame(fixture.original, fixture.requests.single())
    }

    @Test
    fun enteringIncognitoBeforeAQueuedWritePreventsNetworkDispatch() = runTest {
        val fixture = Fixture()
        val pending = async { fixture.submit() }
        fixture.visit = null
        assertNull(pending.await())
        assertEquals(0, fixture.requests.size)
    }

    @Test
    fun aPreviousOrdinaryMenuCannotWriteAfterReturningFromIncognito() = runTest {
        val fixture = Fixture()
        fixture.visit = null
        fixture.visit = Any()
        assertNull(fixture.submit())
        assertEquals(0, fixture.requests.size)
    }

    @Test
    fun equalButReplacedClientCannotInheritOldTap() = runTest {
        val fixture = Fixture()
        val replacement = fixture.original.copy()
        fixture.client = replacement
        assertEquals(fixture.original, replacement)
        assertFalse(fixture.scope.isCurrent(replacement, fixture.ordinary))
        assertNull(fixture.submit())
        assertEquals(0, fixture.requests.size)
    }

    @Test
    fun aDispatchedOrdinaryWriteCannotPublishItsLateReplyIntoPrivateOrNewOrdinaryChat() = runTest {
        val fixture = Fixture()
        val reply = CompletableDeferred<String>()
        val pending = async { fixture.submit { reply.await() } }
        runCurrent()
        assertSame(fixture.original, fixture.requests.single())
        fixture.visit = null
        fixture.visit = Any()
        reply.complete("late")
        assertNull(pending.await())
        assertEquals(1, fixture.requests.size)
    }

    @Test
    fun aLateResponseFromPreviousOwnerDoesNotPublishToReplacement() = runTest {
        val fixture = Fixture()
        val reply = CompletableDeferred<String>()
        val pending = async { fixture.submit { reply.await() } }
        runCurrent()
        fixture.client = Client("different owner")
        reply.complete("late")
        assertNull(pending.await())
        assertEquals(1, fixture.requests.size)
    }
}
