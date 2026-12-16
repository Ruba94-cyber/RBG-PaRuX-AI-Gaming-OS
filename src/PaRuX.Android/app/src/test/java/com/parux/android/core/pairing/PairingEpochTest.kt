package com.parux.android.core.pairing

import org.junit.Assert.*
import org.junit.Test

class PairingEpochTest {
    private data class Record(val pairing: PairingEpoch? = null, val address: Int = 1)
    private class Client

    private class Fixture {
        var stored: Record? = Record(PairingEpoch.fresh())
        var live: Client? = null
        val owner = PairedClientOwner(Any(), { stored }, { stored = it }, { Client() }, { live = it })
        fun epoch(client: Client) = owner.pairingEpoch(client) { it.pairing }
    }

    @Test
    fun routinePublicationAndExactAddressRefreshKeepThePairingIdentity() {
        val fixture = Fixture()
        val first = checkNotNull(fixture.owner.rebuild())
        val epoch = checkNotNull(fixture.epoch(first))
        val rebuilt = checkNotNull(fixture.owner.rebuild())

        assertNotSame(first, rebuilt)
        assertNull(fixture.epoch(first))
        assertEquals(epoch, fixture.epoch(rebuilt))

        val refreshed = checkNotNull(fixture.owner.updateIfCurrent(rebuilt) { it.copy(address = 2) })
        assertNull(fixture.epoch(rebuilt))
        assertEquals(epoch, fixture.epoch(refreshed))
        assertEquals(2, fixture.stored?.address)
        assertSame(refreshed, fixture.live)
    }

    @Test
    fun explicitReplacementWithOtherwiseIdenticalValuesHasASeparateEpochBeforePublication() {
        val fixture = Fixture()
        val previous = checkNotNull(fixture.owner.rebuild())
        val first = checkNotNull(fixture.stored)
        val replacement = first.copy(pairing = PairingEpoch.fresh())
        fixture.stored = replacement

        assertSame(previous, fixture.live)
        assertNull(fixture.epoch(previous))
        assertNull(fixture.owner.updateIfCurrent(previous) { it.copy(address = 2) })
        assertEquals(replacement, fixture.stored)
        val second = checkNotNull(fixture.owner.rebuild())
        assertNotEquals(first.pairing, fixture.epoch(second))
        assertEquals(replacement.pairing, fixture.epoch(second))
        assertEquals(first.address, fixture.stored?.address)
    }

    @Test
    fun failedLegacyWriteDoesNotPublishAnEpochOrEraseTheRecord() {
        val legacy = Record()
        var stored = legacy
        val failed = PairingEpoch.backfill(legacy, { record, epoch -> record.copy(pairing = epoch) }) { false }

        assertSame(legacy, failed)
        assertNull(stored.pairing)
        val migrated = PairingEpoch.backfill(legacy, { record, epoch -> record.copy(pairing = epoch) }) {
            stored = it
            true
        }

        assertEquals(legacy.address, migrated.address)
        assertEquals(stored, migrated)
        assertNotNull(migrated.pairing)
    }

    @Test
    fun failedPreferenceCommitCannotPublishTheNewBlobEvenIfItMutatedMemory() {
        var observed: String? = "previous-opaque-blob"
        val durable = ConfirmedPairingBlob()
        val writes = mutableListOf<String?>()
        val ok = durable.tryReplace("unconfirmed-opaque-blob", { observed }) { proposed ->
            writes += proposed
            // Simulate memory-first commit and an unavailable rollback write.
            if (proposed == "unconfirmed-opaque-blob") observed = proposed
            false
        }

        assertFalse(ok)
        assertEquals(listOf("unconfirmed-opaque-blob", "previous-opaque-blob"), writes)
        assertEquals("unconfirmed-opaque-blob", observed)
        assertEquals("previous-opaque-blob", durable.read { observed })
        assertTrue(durable.tryReplace("confirmed-opaque-blob", { observed }) { observed = it; true })
        assertEquals("confirmed-opaque-blob", durable.read { observed })
    }

    @Test
    fun refusedFirstWriteOrThrownCommitDoesNotLookLikeAPairing() {
        var observed: String? = null
        val durable = ConfirmedPairingBlob()

        assertFalse(durable.tryReplace("first-opaque-blob", { observed }) {
            observed = it
            throw IllegalStateException()
        })
        assertNull(durable.read { observed })
    }

    @Test
    fun malformedIdentityIsNotAnEpochAndTheDisplayRepresentationIsNotItsValue() {
        val epoch = PairingEpoch.fresh()
        assertEquals(epoch, PairingEpoch.parse(epoch.encoded))
        assertNull(PairingEpoch.parse(null))
        assertNull(PairingEpoch.parse("00000000-0000-0000-0000-000000000000"))
        assertNull(PairingEpoch.parse("AAAAAAAA-AAAA-4AAA-AAAA-AAAAAAAAAAAA"))
        assertFalse(epoch.toString().contains(epoch.encoded))
    }
}
