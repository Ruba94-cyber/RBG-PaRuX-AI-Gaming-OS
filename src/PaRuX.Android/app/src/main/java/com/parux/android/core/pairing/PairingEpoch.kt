package com.parux.android.core.pairing

import java.util.UUID

/** Local identity of one successful pairing, not its credential or a server-facing value. */
@JvmInline
internal value class PairingEpoch private constructor(internal val encoded: String) {
    override fun toString(): String = "[local pairing epoch]"

    companion object {
        fun fresh(): PairingEpoch = PairingEpoch(UUID.randomUUID().toString())

        fun parse(value: String?): PairingEpoch? {
            if (value?.length != 36) return null
            val id = try { UUID.fromString(value) } catch (_: IllegalArgumentException) { return null }
            return if (id.version() == 4 && id.variant() == 2 && id.toString() == value) PairingEpoch(value) else null
        }

        /** Legacy credentials stay usable if the backfill cannot be durably committed. */
        fun <Record> backfill(legacy: Record, withEpoch: (Record, PairingEpoch) -> Record,
            tryPersist: (Record) -> Boolean): Record {
            val migrated = withEpoch(legacy, fresh())
            return if (tryPersist(migrated)) migrated else legacy
        }
    }
}

/**
 * SharedPreferences can expose a new in-memory value even when commit() reports
 * failure. Never expose that unconfirmed ciphertext as the current pairing.
 * Call under the credential store monitor; this holds ciphertext only.
 */
internal class ConfirmedPairingBlob {
    private data class Refused(val attempted: String, val previous: String?)
    private var refused: Refused? = null

    fun read(readStored: () -> String?): String? {
        val observed = readStored()
        val failure = refused
        return if (failure != null && observed == failure.attempted) failure.previous else observed
    }

    fun tryReplace(candidate: String, readStored: () -> String?, writeDurably: (String?) -> Boolean): Boolean {
        val previous = read(readStored)
        if (tryWrite(candidate, writeDurably)) {
            refused = null
            return true
        }
        refused = Refused(candidate, previous)
        // Restore SharedPreferences' in-memory view even if its disk write
        // remains unavailable. If it did not restore, read() still fences it.
        tryWrite(previous, writeDurably)
        return false
    }

    fun reset() { refused = null }

    private fun tryWrite(blob: String?, writeDurably: (String?) -> Boolean): Boolean =
        try { writeDurably(blob) } catch (_: RuntimeException) { false }
}
