package com.parux.android.core.pairing

/** An explicit QR approval authorizes only that exact DER leaf SHA-256. */
internal object LanPairingPinPolicy {
    private val plain = Regex("[0-9A-Fa-f]{64}")
    private val colonBytes = Regex("(?:[0-9A-Fa-f]{2}:){31}[0-9A-Fa-f]{2}")

    fun canonical(value: String): String? = when {
        plain.matches(value) -> value.uppercase()
        colonBytes.matches(value) -> value.replace(":", "").uppercase()
        else -> null
    }

    fun confirm(approved: String, returned: String): String? {
        val approvedCanonical = canonical(approved) ?: return null
        return approvedCanonical.takeIf { canonical(returned) == it }
    }
}
