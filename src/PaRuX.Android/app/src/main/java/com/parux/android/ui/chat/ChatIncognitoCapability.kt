package com.parux.android.ui.chat

import kotlinx.coroutines.CancellationException

/** Availability from this paired PC only. A failed read is not an old Core. */
internal enum class ChatIncognitoCapability {
    SUPPORTED, NOT_ADVERTISED, UNCONFIRMED;

    companion object {
        suspend fun observe(readHealthCapability: suspend () -> Boolean): ChatIncognitoCapability = try {
            if (readHealthCapability()) SUPPORTED else NOT_ADVERTISED
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            // A private preflight does not display transport/response details
            // or authorize an ordinary request when the exact route is unavailable.
            UNCONFIRMED
        }
    }
}
