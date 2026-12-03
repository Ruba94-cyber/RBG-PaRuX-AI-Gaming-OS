package com.parux.android.core.pairing

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class LanPairingPinPolicyTest {
    private val plain = "aB01".repeat(16)
    private val colonBytes = plain.chunked(2).joinToString(":")

    @Test fun equivalent_exact_encodings_retain_only_the_original_approval() {
        assertEquals(plain.uppercase(), LanPairingPinPolicy.confirm(plain, colonBytes.lowercase()))
        assertEquals(plain.uppercase(), LanPairingPinPolicy.confirm(colonBytes, plain.uppercase()))
    }

    @Test fun different_or_malformed_peer_pin_is_never_retained() {
        for (value in listOf("", " ", plain.dropLast(1), plain + "0", " " + plain,
            plain.replaceRange(0, 1, "g"), colonBytes.replaceFirst(":", "::"),
            colonBytes.replaceFirst(":", ""), "00".repeat(32))) {
            assertNull(LanPairingPinPolicy.confirm(plain, value))
        }
        assertNull(LanPairingPinPolicy.confirm("", plain))
        assertNull(LanPairingPinPolicy.confirm(plain + ":", plain))
    }
}
