package com.parux.android.ui.jobs

import android.app.NotificationManager
import android.content.Context
import androidx.core.app.NotificationCompat
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.parux.android.PaRuXApplication
import com.parux.android.R
import com.parux.android.core.AppContainer
import com.parux.android.core.network.EndpointRouter
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.MediaJobStatus
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/** Safe to carry in UI state: object identity only, no credential-bearing toString(). */
class JobsQueueSource internal constructor(
    private val client: PaRuXHttpClient.AuthenticatedClient,
    private val route: EndpointRouter.Route? = client.router?.route?.value
) {
    internal fun isFor(candidate: PaRuXHttpClient.AuthenticatedClient?): Boolean = client === candidate
    internal fun isFor(candidate: PaRuXHttpClient.AuthenticatedClient?, candidateRoute: EndpointRouter.Route?): Boolean =
        isFor(candidate) && route == candidateRoute

    internal companion object {
        // Same-owner polls update rows, not the owner key used by the Gallery viewer.
        fun forSnapshot(existing: JobsQueueSource?, client: PaRuXHttpClient.AuthenticatedClient,
                        route: EndpointRouter.Route?): JobsQueueSource =
            existing?.takeIf { it.isFor(client, route) } ?: JobsQueueSource(client, route)
    }
}

class JobsSubmissionSource internal constructor(
    private val attempt: JobsCreateOwner.Attempt<PaRuXHttpClient.AuthenticatedClient, EndpointRouter.Route?>
) {
    internal fun isFor(client: PaRuXHttpClient.AuthenticatedClient?, route: EndpointRouter.Route?): Boolean =
        attempt.isFor(client, route)
}

data class JobsUiState(
    val jobs: List<MediaJobStatus> = emptyList(),
    val queueSource: JobsQueueSource? = null,
    val isLoading: Boolean = false,
    val errorMessage: String? = null,
    val submissionSource: JobsSubmissionSource? = null,
    val isSubmitting: Boolean = false,
    val submissionError: String? = null,
    val cancellation: Map<String, JobsCancelPhase> = emptyMap(),
    val cancellationAtLimit: Boolean = false
)

/**
 * Polls the shared job queue (GET /api/v1/jobs - the same list Windows sees, since the server
 * no longer partitions jobs per authenticated caller) while this screen is active. No push
 * notifications from a closed app in 1.0 (no FCM, LAN-only by design); a completed job while
 * the app was backgrounded is picked up the next time polling resumes.
 */
class JobsViewModel(private val container: AppContainer) : ViewModel() {
    private val _state = MutableStateFlow(JobsUiState())
    val state: StateFlow<JobsUiState> = _state.asStateFlow()
    val localCoreConnection = container.client

    private var pollingJob: Job? = null
    private val observers = JobsPollObservers()
    private val readOwner = JobsReadOwner<PaRuXHttpClient.AuthenticatedClient>()
    private var notificationClient: PaRuXHttpClient.AuthenticatedClient? = null
    private var completionNotifications = JobCompletionNotificationPolicy()

    private val createOwner = JobsCreateOwner<PaRuXHttpClient.AuthenticatedClient, EndpointRouter.Route?>()
    private val cancelOwner = JobsCancellation<PaRuXHttpClient.AuthenticatedClient, EndpointRouter.Route?>()

    private fun publishCancellation() {
        _state.value = _state.value.copy(cancellation = cancelOwner.snapshot(),
            cancellationAtLimit = !cancelOwner.hasCapacity())
    }

    private fun createRoute(): Pair<PaRuXHttpClient.AuthenticatedClient?, EndpointRouter.Route?> {
        val client = container.client.value
        return client to client?.router?.route?.value
    }

    init {
        // Retire old presentation state on observed replacements even when Jobs polling
        // is inactive. The execution fence also samples the route directly before dispatch/results.
        viewModelScope.launch {
            localCoreConnection.collectLatest { client ->
                fun retire() {
                    val (currentClient, currentRoute) = createRoute()
                    createOwner.retireUnless(currentClient, currentRoute)
                    val state = _state.value
                    if (state.submissionSource?.isFor(currentClient, currentRoute) == false)
                        _state.value = state.copy(submissionSource = null, isSubmitting = false, submissionError = null)
                    cancelOwner.retireUnless(currentClient, currentRoute)
                    publishCancellation()
                }
                retire()
                client?.router?.route?.collect { retire() }
            }
        }
    }

    fun observeQueue(context: Context): Any {
        val lease = observers.add()
        if (pollingJob?.isActive == true) return lease
        val appContext = context.applicationContext
        pollingJob = viewModelScope.launch {
            localCoreConnection.collectLatest { client ->
                readOwner.stop()
                if (notificationClient !== client) {
                    notificationClient = client
                    completionNotifications = JobCompletionNotificationPolicy()
                }

                val previous = _state.value
                if (client == null || previous.queueSource?.isFor(client) != true) {
                    _state.value = previous.copy(jobs = emptyList(), queueSource = client?.let { JobsQueueSource(it) },
                        isLoading = client != null, errorMessage = null)
                }
                if (client == null) return@collectLatest
                val read = readOwner.begin(client)
                while (isActive) {
                    refreshOnce(appContext, read)
                    delay(3000)
                }
            }
        }
        return lease
    }

    /** Stop network polling when the retained tab isn't visible. */
    fun releaseQueue(lease: Any) {
        if (!observers.remove(lease)) return
        readOwner.stop()
        pollingJob?.cancel()
        pollingJob = null
    }

    private suspend fun refreshOnce(
        appContext: Context,
        read: JobsReadOwner.Session<PaRuXHttpClient.AuthenticatedClient>
    ) {
        val route = read.client.router?.route?.value
        fun ownsResponse(): Boolean {
            val (currentClient, currentRoute) = createRoute()
            return readOwner.owns(read, currentClient) && route == currentRoute
        }
        try {
            val jobs = read.client.api.listJobs()
            currentCoroutineContext().ensureActive()
            if (!ownsResponse()) return
            // Only an unambiguous row may own completion or cancellation; duplicate IDs
            // also cannot be used as Compose keys or mutation targets.
            val unique = jobs.groupBy { it.id }.values.mapNotNull { it.singleOrNull() }
            cancelOwner.observeFreshRows(read.client, route, read.client, route, unique.map { it.id to it.status })
            val completed = completionNotifications.newlyCompleted(unique)
            val previous = _state.value
            _state.value = previous.copy(jobs = unique,
                queueSource = JobsQueueSource.forSnapshot(previous.queueSource, read.client, route),
                isLoading = false, errorMessage = null, cancellation = cancelOwner.snapshot(),
                cancellationAtLimit = !cancelOwner.hasCapacity())
            completed.forEach { notifyCompleted(appContext, it) }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            currentCoroutineContext().ensureActive()
            if (!ownsResponse()) return
            // Queue freshness cannot erase a cancellation receipt or uncertainty.
            _state.value = _state.value.copy(isLoading = false,
                errorMessage = container.appContext.getString(R.string.jobs_err_refresh))
        }
    }

    suspend fun listMediaModels(type: String): List<com.parux.android.core.network.MediaJobModelOption> {
        val client = container.client.value ?: throw IllegalStateException("Core disconnected")
        val models = client.api.listMediaJobModels(type)
        if (container.client.value !== client) throw IllegalStateException("Core changed")
        return models
    }

    fun createJob(
        type: String, prompt: String, sourceImageBase64: String?,
        options: MediaAdvancedOptions,
        displayedClient: PaRuXHttpClient.AuthenticatedClient?,
        displayedRoute: EndpointRouter.Route?,
        onAccepted: () -> Unit
    ) {
        val (currentClient, currentRoute) = createRoute()
        val attempt = createOwner.begin(displayedClient, displayedRoute, currentClient, currentRoute) ?: return
        _state.value = _state.value.copy(
            submissionSource = JobsSubmissionSource(attempt), isSubmitting = true, submissionError = null)
        viewModelScope.launch {
            createOwner.execute(attempt, ::createRoute,
                submit = { client ->
                    currentCoroutineContext().ensureActive()
                    val receipt = client.api.createJob(options.toRequest(type, prompt, sourceImageBase64))
                    currentCoroutineContext().ensureActive()
                    check(receipt.id.isNotBlank()) { "Missing job receipt" }
                },
                onAccepted = onAccepted,
                onUnconfirmed = { failure ->
                    // Ordinary explicit client-side HTTP refusals retain the existing sanitized
                    // detail. Transport loss/cancellation and server faults cannot prove rejection.
                    val code = (failure as? retrofit2.HttpException)?.code()
                    val feedback = if (code != null && code in setOf(400, 401, 403, 404, 409, 413, 415, 422, 429))
                        com.parux.android.ui.chat.ChatErrors.describe(failure) +
                            container.appContext.getString(R.string.jobs_draft_kept)
                    else container.appContext.getString(R.string.chat_media_verify_queue)
                    _state.value = _state.value.copy(submissionError = feedback)
                },
                onFinished = { _state.value = _state.value.copy(isSubmitting = false) })
        }
    }

    fun cancelJob(id: String, displayedClient: PaRuXHttpClient.AuthenticatedClient, displayedRoute: EndpointRouter.Route?) {
        val (client, route) = createRoute()
        val state = _state.value
        if (state.queueSource?.isFor(displayedClient, displayedRoute) != true) return
        val row = state.jobs.singleOrNull { it.id == id } ?: return
        val attempt = cancelOwner.begin(id, displayedClient, displayedRoute, client, route, row.status) ?: return
        publishCancellation()
        viewModelScope.launch {
            cancelOwner.execute(attempt, ::createRoute, send = { owner, jobId ->
                currentCoroutineContext().ensureActive()
                owner.api.cancelJob(jobId)
                currentCoroutineContext().ensureActive()
            }, changed = ::publishCancellation)
        }
    }

    private fun notifyCompleted(appContext: Context, job: MediaJobStatus) {
        val manager = appContext.getSystemService(NotificationManager::class.java) ?: return
        val notification = NotificationCompat.Builder(appContext, PaRuXApplication.CHANNEL_JOBS)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(appContext.getString(R.string.app_display_name))
            .setContentText(container.appContext.getString(R.string.jobs_completed, job.type.replaceFirstChar { it.uppercase() }))
            .setAutoCancel(true)
            .build()
        manager.notify(job.id.hashCode(), notification)
    }
}
