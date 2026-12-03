package com.parux.android.ui.settings

import com.parux.android.R
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.parux.android.core.AppContainer
import com.parux.android.core.network.EndpointRouter
import com.parux.android.core.network.EngineRaceSummaryDto
import com.parux.android.core.network.ObservabilityMetricDto
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.SetExecutionQualityProfileRequestDto
import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import retrofit2.HttpException

data class SettingsUiState(
    val endpoint: String = "",
    /** Which of the PC's addresses is in use: LAN (home network) or the Internet tunnel; null when unknown. */
    val route: EndpointRouter.Route? = null,
    val hasTunnel: Boolean = false,
    val deviceName: String = "",
    val connection: SettingsConnectionStatus = SettingsConnectionStatus.Unpaired,
    val gamingMode: Boolean = false,
    val providerReady: Boolean = false,
    val executionQualityProfile: String? = null,
    val preferredContextTokens: Int = 0,
    val reasoningEffort: Int? = null,
    val executionEvidenceSource: String = "",
    val executionProfileChanging: Boolean = false,
    val executionProfileError: String? = null,
    val workstationMetrics: List<ObservabilityMetricDto> = emptyList(),
    val engineRaceSummary: EngineRaceSummaryDto = EngineRaceSummaryDto()
)

class SettingsViewModel(private val container: AppContainer) : ViewModel() {
    private val _state = MutableStateFlow(SettingsUiState())
    val state: StateFlow<SettingsUiState> = _state.asStateFlow()

    private val retry = MutableStateFlow(0L)
    private val connectionProbe = SettingsConnectionProbe<PaRuXHttpClient.AuthenticatedClient, EndpointRouter.Route?>()
    private var probeJob: Job? = null
    private var lastRetry = 0L
    private var currentAttempt: SettingsConnectionProbe.Attempt<PaRuXHttpClient.AuthenticatedClient, EndpointRouter.Route?>? = null
    private var profileRevision = 0L

    init {
        viewModelScope.launch {
            container.client.collectLatest { client ->
                val routes = client?.router?.route ?: flowOf<EndpointRouter.Route?>(null)
                routes.combine(retry) { route, revision -> route to revision }.collect { (route, revision) ->
                    if (container.client.value !== client || client?.router?.route?.value != route || retry.value != revision) return@collect
                    val manual = revision != lastRetry
                    lastRetry = revision
                    startProbe(client, route, revision, refreshTunnel = !manual)
                }
            }
        }
    }

    private fun owns(attempt: SettingsConnectionProbe.Attempt<PaRuXHttpClient.AuthenticatedClient, EndpointRouter.Route?>): Boolean {
        val live = container.client.value
        return connectionProbe.owns(attempt, live, live?.router?.route?.value, retry.value)
    }

    private fun startProbe(client: PaRuXHttpClient.AuthenticatedClient?, route: EndpointRouter.Route?, revision: Long, refreshTunnel: Boolean) {
        val attempt = connectionProbe.begin(client, route, revision)
        currentAttempt = attempt
        probeJob?.cancel()
        val credential = if (client == null) null else container.credentialStore.load()
        _state.value = SettingsUiState(
            endpoint = client?.endpoint.orEmpty(), deviceName = credential?.deviceName.orEmpty(),
            hasTunnel = credential?.tunnelEndpoint?.isNotBlank() == true, route = route,
            connection = if (attempt == null) SettingsConnectionStatus.Unpaired else SettingsConnectionStatus.Checking,
        )
        if (attempt == null) return
        probeJob = viewModelScope.launch {
            connectionProbe.run(attempt, current = { owns(attempt) },
                health = { withTimeoutOrNull(8_000) { it.api.health() } ?: throw IOException("Health probe timed out") },
                classifyFailure = { settingsConnectionFailure((it as? HttpException)?.code(), it is IOException) },
                publish = { status, health ->
                    _state.value = _state.value.copy(connection = status,
                        gamingMode = health?.gamingMode == true, providerReady = health?.providerReady == true)
                },
                ancillary = { active ->
                    // Retain existing owner-managed discovery on opening/automatic route changes, never on Retry.
                    if (refreshTunnel) optionalRead { container.refreshTunnelAddress(active) }
                    if (!owns(attempt)) return@run
                    val revisionAtRead = profileRevision
                    val profile = optionalRead { active.api.getExecutionProfile() }
                    if (!owns(attempt)) return@run
                    val dashboard = optionalRead { active.api.getObservabilityDashboard(20, 6) }
                    if (!owns(attempt)) return@run
                    val effective = profile ?: dashboard?.executionProfile
                    val state = _state.value
                    val publishProfile = revisionAtRead == profileRevision && !state.executionProfileChanging
                    _state.value = state.copy(
                        executionQualityProfile = if (publishProfile) effective?.activeQualityProfile else state.executionQualityProfile,
                        preferredContextTokens = if (publishProfile) effective?.preferredContextTokens ?: 0 else state.preferredContextTokens,
                        reasoningEffort = if (publishProfile) effective?.reasoningEffort else state.reasoningEffort,
                        executionEvidenceSource = if (publishProfile) effective?.evidenceSource.orEmpty() else state.executionEvidenceSource,
                        executionProfileError = if (!publishProfile) state.executionProfileError else
                            if (effective == null) container.appContext.getString(R.string.settings_err_profile_unavailable) else null,
                        workstationMetrics = dashboard?.metrics.orEmpty(),
                        engineRaceSummary = dashboard?.engineRaceSummary ?: EngineRaceSummaryDto(),
                    )
                })
        }
    }

    private suspend fun <T> optionalRead(read: suspend () -> T): T? = try {
        withTimeoutOrNull(8_000) { read() }
    } catch (e: CancellationException) { throw e }
    catch (_: Exception) { null }

    fun refreshStatus() {
        // A read-only check of the current pairing. Global tunnel refresh and credentials belong to AppContainer.
        if (container.client.value != null && !_state.value.executionProfileChanging) retry.value += 1
    }

    fun setExecutionQuality(profile: String) {
        if (profile !in QualityProfiles || _state.value.executionProfileChanging) return
        val attempt = currentAttempt ?: return
        if (!owns(attempt) || _state.value.connection != SettingsConnectionStatus.Reachable) return
        profileRevision += 1
        _state.value = _state.value.copy(executionProfileChanging = true, executionProfileError = null)
        viewModelScope.launch {
            if (!owns(attempt)) return@launch
            try {
                val updated = attempt.client.api.setExecutionQuality(SetExecutionQualityProfileRequestDto(profile))
                if (!owns(attempt)) return@launch
                _state.value = _state.value.copy(
                    executionQualityProfile = updated.activeQualityProfile,
                    preferredContextTokens = updated.preferredContextTokens,
                    reasoningEffort = updated.reasoningEffort,
                    executionEvidenceSource = updated.evidenceSource,
                    executionProfileChanging = false,
                    executionProfileError = null
                )
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                if (!owns(attempt)) return@launch
                _state.value = _state.value.copy(
                    executionProfileChanging = false,
                    executionProfileError = container.appContext.getString(R.string.settings_err_profile_update)
                )
            }
        }
    }

    fun forgetDevice() {
        container.forgetDevice()
    }

    companion object {
        val QualityProfiles = listOf("fast", "balanced", "maximum-quality", "overnight")
    }
}
