package com.parux.android.ui.chat

import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Assert.assertThrows
import org.junit.Test

class ChatIncognitoCapabilityTest {
    @Test
    fun confirmedCapableAndNonAdvertisingCoresRemainDistinct() = runBlocking {
        assertEquals(ChatIncognitoCapability.SUPPORTED, ChatIncognitoCapability.observe { true })
        assertEquals(ChatIncognitoCapability.NOT_ADVERTISED, ChatIncognitoCapability.observe { false })
    }

    @Test
    fun anOfflineOrMalformedHealthResponseDoesNotAskForAnUpgrade() = runBlocking {
        assertEquals(ChatIncognitoCapability.UNCONFIRMED, ChatIncognitoCapability.observe { throw IOException() })
        assertEquals(ChatIncognitoCapability.UNCONFIRMED, ChatIncognitoCapability.observe { throw IllegalStateException() })
    }

    @Test
    fun cancellingAHealthProbeDoesNotCreateAnAvailabilityResult() {
        val cancelled = CancellationException("fixture cancelled")
        val actual = assertThrows(CancellationException::class.java) {
            runBlocking { ChatIncognitoCapability.observe { throw cancelled } }
        }
        assertSame(cancelled, actual)
    }
}
