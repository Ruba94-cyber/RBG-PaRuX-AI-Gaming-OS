package com.parux.android.core

import android.content.Context
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.pairing.DeviceCredentialStore
import com.parux.android.core.pairing.PairingEpoch
import com.parux.android.core.pairing.PairedClientOwner
import com.parux.android.core.pairing.PairingRepository
import com.parux.android.core.pairing.TunnelAddressRefresh
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

/**
 * A small hand-rolled service locator instead of a DI framework: this app has a handful of
 * singletons (credential store, one HTTP client, shared active Project scope), which does not
 * carry its weight in build time and boilerplate.
 */
class AppContainer(context: Context) {
    /** Process-safe application context used by durable local-only supervisors (WorkManager). */
    val appContext: Context = context.applicationContext

    val credentialStore = DeviceCredentialStore(appContext)
    val pairingRepository = PairingRepository(credentialStore)
    val activeProjectStore = ActiveProjectStore(appContext)

    private val ioScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val _client = MutableStateFlow<PaRuXHttpClient.AuthenticatedClient?>(null)
    private val clientOwner = PairedClientOwner(
        storeMonitor = DeviceCredentialStore.accessMonitor,
        load = credentialStore::load,
        save = credentialStore::saveTunnelRefresh,
        build = { PaRuXHttpClient.buildAuthenticated(credentialStore) },
        publish = { _client.value = it },
    )

    init { refreshClient() }

    /** Prefer the LAN when the PC answers there, else the Internet tunnel (see EndpointRouter). */
    private fun probeRoute() {
        val client = _client.value ?: return
        val router = client.router ?: return
        ioScope.launch {
            if (router.hasBoth) router.refresh()
            refreshTunnelAddress(client)
        }
    }

    /** Reached the PC by any route: pick up its current tunnel address if it changed (token stays valid). */
    suspend fun refreshTunnelAddress(client: PaRuXHttpClient.AuthenticatedClient? = _client.value) {
        client ?: return
        try {
            if (!clientOwner.isCurrent(client)) return
            val reported = client.api.remoteAddress().tunnelEndpoint
            val replacement = clientOwner.updateIfCurrent(client) { stored ->
                val updated = TunnelAddressRefresh.newAddressToStore(stored.tunnelEndpoint, reported)
                // A Core configuration report can arrive over LAN. Leave stale state
                // to the tunnel transport, not this configuration read.
                updated?.let { stored.copy(tunnelEndpoint = it) }
            } ?: return
            if (clientOwner.isCurrent(replacement)) replacement.router?.let { if (it.hasBoth) it.refresh() }
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            // Not reachable right now, or an older PC without the route: keep the stored address.
        }
    }

    /** Null when not paired. Screens observe this instead of the credential store directly,
     * so a re-pair or forget-device is reflected everywhere at once. */
    val client: StateFlow<PaRuXHttpClient.AuthenticatedClient?> = _client.asStateFlow()

    /** Check the persisted credential too, including a re-pair before its flow update arrives. */
    internal fun ownsCurrentClient(candidate: PaRuXHttpClient.AuthenticatedClient): Boolean =
        try { clientOwner.isCurrent(candidate) }
        catch (_: RuntimeException) { false }

    /** No continuity proof is reported for an unpersisted legacy epoch or retired client. */
    internal class PairingWitness(val epoch: PairingEpoch?)

    internal fun currentPairingWitness(candidate: PaRuXHttpClient.AuthenticatedClient): PairingWitness? =
        try { clientOwner.readCurrent(candidate) { PairingWitness(PairingEpoch.parse(it.pairingEpoch)) } }
        catch (_: RuntimeException) { null }

    internal fun currentPairingEpoch(candidate: PaRuXHttpClient.AuthenticatedClient): PairingEpoch? =
        currentPairingWitness(candidate)?.epoch

    /** Serialize only the nonblocking enqueue handoff with credential changes and publication. */
    internal fun enqueueForCurrentClient(
        candidate: PaRuXHttpClient.AuthenticatedClient,
        enqueue: () -> Boolean,
    ): Boolean = synchronized(DeviceCredentialStore.accessMonitor) {
        ownsCurrentClient(candidate) && enqueue()
    }

    fun refreshClient() {
        synchronized(DeviceCredentialStore.accessMonitor) {
            // Backfill before publishing, never during an ownership check for
            // a client built from legacy credentials.
            credentialStore.backfillPairingEpoch()
            clientOwner.rebuild()
        }
        probeRoute()
    }

    fun forgetDevice() {
        pairingRepository.forgetDevice()
        refreshClient()
    }
}
