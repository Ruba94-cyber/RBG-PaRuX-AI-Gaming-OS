package com.parux.android.ui.goals

import com.parux.android.R
import com.parux.android.core.network.MobileResearchDetailsDto
import com.parux.android.core.network.MobileResearchScheduleDto
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.ResearchProposalReceiptDto
import com.parux.android.core.network.ResearchProposalRequiresLan
import com.parux.android.core.network.ReviewedMobileResearchPolicyReceipt
import com.parux.android.core.network.ReviewedMobileResearchScheduleDto
import com.parux.android.core.network.StopMobileResearchRunDto
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import kotlinx.coroutines.runInterruptible
import kotlinx.coroutines.withTimeoutOrNull
import retrofit2.HttpException
import java.io.IOException
import java.time.OffsetDateTime
import java.util.UUID

internal data class ResearchScheduleUiState(
    val paired: Boolean = false,
    val loaded: Boolean = false,
    val busy: Boolean = false,
    val stopCanPreemptRead: Boolean = false,
    val entries: List<MobileResearchScheduleDto> = emptyList(),
    val details: MobileResearchDetailsDto? = null,
    val message: String? = null,
    val reviewNonce: Any = Any(),
    val pcNonce: Any = Any(),
    val pendingProposal: ResearchProposalReceiptDto? = null,
    val proposalMessage: String? = null
)

internal class ResearchScheduleController(
    private val clients: StateFlow<PaRuXHttpClient.AuthenticatedClient?>,
    private val getString: (Int) -> String,
    private val scope: CoroutineScope,
    private val ownsPersistedClient: (PaRuXHttpClient.AuthenticatedClient) -> Boolean
) {
    private val _state = MutableStateFlow(ResearchScheduleUiState())
    val state: StateFlow<ResearchScheduleUiState> = _state.asStateFlow()
    private var current: PaRuXHttpClient.AuthenticatedClient? = null
    private var session: ResearchScheduleSession? = null
    private var active: Job? = null
    private var activeOperation: Operation? = null
    private var stopObservation: Job? = null

    private data class ReviewedSelection(
        val owner: ResearchScheduleSession,
        val client: PaRuXHttpClient.AuthenticatedClient,
        val ownsSnapshot: (ResearchScheduleUiState) -> Boolean
    )

    private class ExactRunReview(
        val owner: ResearchScheduleSession,
        val client: PaRuXHttpClient.AuthenticatedClient,
        val detail: MobileResearchDetailsDto,
        val nonce: Any,
        val revision: String,
        val runId: String
    ) {
        fun matches(other: ExactRunReview): Boolean =
            owner === other.owner && client === other.client && detail === other.detail &&
                nonce === other.nonce && revision == other.revision && runId == other.runId
    }

    private class Operation(val canStopRead: ExactRunReview?)

    init {
        scope.launch {
            clients.collect { client ->
                if (current !== client) {
                    stopObservation?.cancel()
                    stopObservation = null
                    activeOperation = null
                    active?.cancel()
                    active = null
                    current = client
                    session = client?.let(::ResearchScheduleSession)
                    _state.value = ResearchScheduleUiState(paired = client != null)
                    if (client != null) refresh()
                }
            }
        }
    }

    fun refresh() = start(mutation = false, detailsCall = false) { client ->
        val entries = client.api.listResearchSchedules()
        _state.value.copy(loaded = true, entries = entries, details = null)
    }

    fun open(reviewed: MobileResearchScheduleDto, pcNonce: Any) {
        val owner = session ?: return
        val client = current ?: return
        val selected = ReviewedSelection(owner, client) { state ->
            state.pcNonce === pcNonce && state.entries.any { it === reviewed }
        }
        val revision = reviewed.schedule.approval.revision
        start(mutation = false, detailsCall = true, reviewedSelection = selected) { client ->
            val detail = client.api.getResearchSchedule(revision)
            check(detail.overview.schedule.approval.revision == revision)
            _state.value.copy(details = detail, reviewNonce = Any())
        }
    }

    fun refreshDetails(reviewed: MobileResearchDetailsDto) =
        readReviewedDetails(reviewed, _state.value.reviewNonce, activeRun = false)

    fun checkRun(reviewed: MobileResearchDetailsDto, reviewNonce: Any) =
        readReviewedDetails(reviewed, reviewNonce, activeRun = true)

    private fun readReviewedDetails(reviewed: MobileResearchDetailsDto, reviewNonce: Any, activeRun: Boolean) {
        val owner = session ?: return
        val client = current ?: return
        val visible = _state.value
        if (visible.reviewNonce !== reviewNonce) return
        val allowed = if (activeRun) owner.canCheckRun(clients.value, reviewed, visible.details)
            else owner.canRefreshDetails(clients.value, reviewed, visible.details)
        if (!allowed) return
        val revision = reviewed.overview.schedule.approval.revision
        val selected = ReviewedSelection(owner, client) { state -> state.details === reviewed && state.reviewNonce === reviewNonce }
        val pendingStop = reviewed.overview.schedule.takeIf { activeRun && it.stopRequested }?.activeRunId
        val stoppableRead = if (activeRun && pendingStop == null && owner.canStop(clients.value, reviewed, visible.details))
            exactRunReview(selected, reviewed, reviewNonce) else null
        start(mutation = false, detailsCall = true, reviewedSelection = selected, stoppableRead = stoppableRead) { client ->
            if (pendingStop == null) {
                val detail = client.api.getResearchSchedule(revision)
                check(detail.overview.schedule.approval.revision == revision)
                _state.value.withScheduleDetail(revision, detail, null)
            } else {
                val detail = try {
                    withTimeoutOrNull(4_000) { client.api.getResearchSchedule(revision) }
                } catch (e: HttpException) {
                    when (e.code()) {
                        401, 403, 404 -> return@start _state.value.withoutScheduleAccess()
                        // The acknowledged Stop still belongs to this exact reviewed run.
                        503 -> null
                        else -> throw e
                    }
                } catch (_: IOException) {
                    null
                }
                val state = _state.value
                when (detail?.let { reviewed.classifyStopReadback(it, revision, pendingStop) }) {
                    StopReadback.SETTLED -> state.withScheduleDetail(revision, requireNotNull(detail), R.string.research_schedule_stop_confirmed)
                    StopReadback.ACCESS_CHANGED -> state.withoutScheduleAccess()
                    else -> state.copy(message = getString(R.string.research_schedule_stop_unconfirmed))
                }
            }
        }
    }

    private fun reviewedDetails(reviewed: MobileResearchDetailsDto, reviewNonce: Any): ReviewedSelection? {
        val owner = session ?: return null
        val client = current ?: return null
        val visible = _state.value
        if (visible.details !== reviewed || visible.reviewNonce !== reviewNonce) return null
        return ReviewedSelection(owner, client) { state ->
            state.details === reviewed && state.reviewNonce === reviewNonce
        }
    }

    private fun exactRunReview(
        selected: ReviewedSelection, reviewed: MobileResearchDetailsDto, reviewNonce: Any
    ): ExactRunReview? {
        val schedule = reviewed.overview.schedule
        val runId = schedule.activeRunId ?: return null
        if (runId.length != 36) return null
        // This extra preemption capability needs the exact canonical run ID;
        // it does not change ordinary Stop or its existing Core validation.
        val canonical = try { UUID.fromString(runId) } catch (_: IllegalArgumentException) { return null }
        if (canonical.toString() != runId || canonical == UUID(0, 0)) return null
        return ExactRunReview(selected.owner, selected.client, reviewed, reviewNonce, schedule.approval.revision, runId)
    }

    fun setEnabled(reviewed: MobileResearchDetailsDto, reviewNonce: Any, enabled: Boolean) {
        val selected = reviewedDetails(reviewed, reviewNonce) ?: return
        if (!selected.owner.canApply(clients.value, reviewed, _state.value.details, enabled)) return
        val request = reviewed.reviewedPolicyChange(enabled) ?: return
        val revision = reviewed.overview.schedule.approval.revision
        start(mutation = true, detailsCall = true, reviewedSelection = selected) { client ->
            val response = withTimeoutOrNull(12_000) {
                val raw = client.api.updateReviewedResearchSchedule(revision, ReviewedMobileResearchScheduleDto(request).oneShotBody())
                if (raw.code() != 200) {
                    raw.body()?.close()
                    raw.errorBody()?.close()
                    throw HttpException(raw)
                }
                checkNotNull(raw.body()).use { body ->
                    runInterruptible(Dispatchers.IO) { ReviewedMobileResearchPolicyReceipt.read(body) }
                }
            } ?: error("No reviewed policy acknowledgement")
            check(response.matches(revision, request))
            val message = if (response.outcome == "review-changed") R.string.research_schedule_review_changed
                else if (enabled) R.string.research_schedule_enabled else R.string.research_schedule_paused
            // A receipt confirms only the decision on that reviewed state. The old
            // details never become the next review, even after a successful change.
            _state.value.copy(loaded = false, details = null, reviewNonce = Any(),
                entries = _state.value.entries.filterNot { it.schedule.approval.revision == revision },
                message = getString(message))
        }
    }

    fun stopActiveRun(reviewed: MobileResearchDetailsDto, reviewNonce: Any) {
        val selected = reviewedDetails(reviewed, reviewNonce) ?: return
        if (!selected.owner.canStop(clients.value, reviewed, _state.value.details)) return
        val schedule = reviewed.overview.schedule
        val runId = schedule.activeRunId ?: return
        val revision = schedule.approval.revision
        start(mutation = true, detailsCall = true, afterSuccess = { client ->
            observeExactStop(client, revision, runId)
        }, reviewedSelection = selected, stoppingReview = exactRunReview(selected, reviewed, reviewNonce)) { client ->
            val response = withTimeoutOrNull(12_000) {
                client.api.stopResearchRun(revision, StopMobileResearchRunDto(runId))
            } ?: error("No Stop acknowledgement")
            if (!response.isSuccessful) {
                response.errorBody()?.close()
                throw HttpException(response)
            }
            val receipt = response.body()
            check(response.code() == 202 && receipt != null && receipt.runId == runId && receipt.status == "requested")
            val pending = reviewed.overview.copy(schedule = schedule.copy(stopRequested = true))
            _state.value.copy(
                entries = _state.value.entries.map { if (it.schedule.approval.revision == revision) pending else it },
                // Stop acknowledged one run, not the current scheduling policy.
                details = reviewed.copy(overview = pending, policyRevision = null),
                message = getString(R.string.research_schedule_stop_requested)
            )
        }
    }

    /** A 202 admits an exact Stop request; it does not certify that the run ended. */
    private fun observeExactStop(client: PaRuXHttpClient.AuthenticatedClient, revision: String, runId: String) {
        val owner = session ?: return
        val review = _state.value.reviewNonce
        val pending = _state.value.details ?: return
        fun sameReview(): Boolean = session === owner && owner.isCurrent(clients.value) &&
            _state.value.reviewNonce === review && _state.value.details === pending && !_state.value.busy
        fun mayObserve(): Boolean {
            if (!sameReview()) return false
            if (ownsPersistedClient(client)) return sameReview()
            if (sameReview()) _state.value = ResearchScheduleUiState()
            return false
        }
        fun loseAccess() {
            if (mayObserve()) _state.value = _state.value.withoutScheduleAccess()
        }
        fun unconfirmed() {
            if (mayObserve()) _state.value = _state.value.copy(message = getString(R.string.research_schedule_stop_unconfirmed))
        }

        stopObservation = scope.launch {
            repeat(3) {
                delay(750)
                if (!mayObserve()) return@launch
                val latest = try {
                    withTimeoutOrNull(1_500) { client.api.getResearchSchedule(revision) }
                } catch (e: CancellationException) {
                    throw e
                } catch (e: HttpException) {
                    if (e.code() == 401 || e.code() == 403 || e.code() == 404) loseAccess()
                    else unconfirmed()
                    return@launch
                } catch (_: Exception) {
                    unconfirmed()
                    return@launch
                }
                currentCoroutineContext().ensureActive()
                if (!mayObserve()) return@launch
                if (latest == null) return@repeat
                when (pending.classifyStopReadback(latest, revision, runId)) {
                    StopReadback.SETTLED -> {
                        _state.value = _state.value.withScheduleDetail(revision, latest, R.string.research_schedule_stop_confirmed)
                        return@launch
                    }
                    StopReadback.ACCESS_CHANGED -> { loseAccess(); return@launch }
                    StopReadback.UNCONFIRMED -> { unconfirmed(); return@launch }
                    StopReadback.SAME_ACTIVE -> Unit
                }
            }
            unconfirmed()
        }
    }

    private fun ResearchScheduleUiState.withScheduleDetail(revision: String, detail: MobileResearchDetailsDto,
        messageResource: Int?) = copy(
        entries = entries.map { if (it.schedule.approval.revision == revision) detail.overview else it },
        details = detail, message = messageResource?.let(getString), reviewNonce = Any()
    )

    private fun ResearchScheduleUiState.withoutScheduleAccess() = copy(
        loaded = false, entries = emptyList(), details = null, message = getString(R.string.research_schedule_access)
    )

    fun proposalSubmitter(pcNonce: Any): (ResearchProposalForm) -> Unit =
        { form -> submitProposal(pcNonce, form) }

    fun submitProposal(pcNonce: Any, form: ResearchProposalForm) {
        if (_state.value.pcNonce !== pcNonce) return
        val request = form.request(UUID.randomUUID()) ?: return
        start(mutation = true, detailsCall = false, proposalCall = true) { client ->
            val receipt = withTimeoutOrNull(20_000) { client.api.submitResearchProposal(request) }
                ?: error("No proposal receipt")
            check(receipt.requestId == request.requestId && receipt.status == "pending_review" &&
                receipt.proposalId.length == 64 && receipt.proposalId.all { it in '0'..'9' || it in 'a'..'f' })
            OffsetDateTime.parse(receipt.expiresUtc)
            _state.value.copy(pendingProposal = receipt)
        }
    }

    fun closeDetails() {
        if (_state.value.busy) return
        stopObservation?.cancel()
        stopObservation = null
        _state.value = _state.value.copy(details = null, message = null)
    }

    private fun start(
        mutation: Boolean,
        detailsCall: Boolean,
        proposalCall: Boolean = false,
        afterSuccess: ((PaRuXHttpClient.AuthenticatedClient) -> Unit)? = null,
        reviewedSelection: ReviewedSelection? = null,
        stoppableRead: ExactRunReview? = null,
        stoppingReview: ExactRunReview? = null,
        block: suspend (PaRuXHttpClient.AuthenticatedClient) -> ResearchScheduleUiState
    ) {
        val client = reviewedSelection?.client ?: current ?: return
        val owner = reviewedSelection?.owner ?: session ?: return
        fun stillCurrent(): Boolean =
            session === owner && owner.isCurrent(clients.value) && ownsPersistedClient(client)
        fun ownsReviewedSelection(): Boolean {
            if (reviewedSelection == null) return true
            val visible = _state.value
            return session === owner && current === client && owner.isCurrent(clients.value) &&
                reviewedSelection.ownsSnapshot(visible)
        }

        fun retireOldState() {
            // If the collector already adopted a new owner, its state is not ours to clear.
            if (session === owner) _state.value = ResearchScheduleUiState()
        }

        if (!ownsReviewedSelection()) return
        if (!stillCurrent()) {
            retireOldState()
            return
        }
        if (!ownsReviewedSelection()) return
        val preempted = if (_state.value.busy) {
            if (stoppingReview == null || activeOperation?.canStopRead?.matches(stoppingReview) != true) return
            active ?: return
        } else null
        val operation = Operation(stoppableRead)
        // Retire the read before cancellation: even its late catch path must
        // never clear the next Stop's busy state or the reviewed run.
        activeOperation = operation
        preempted?.cancel()
        stopObservation?.cancel()
        stopObservation = null
        val admitted = _state.value.copy(
            busy = true, stopCanPreemptRead = stoppableRead != null, message = null,
            pendingProposal = if (proposalCall) null else _state.value.pendingProposal,
            proposalMessage = if (proposalCall) null else _state.value.proposalMessage
        )
        _state.value = admitted
        fun finishRetiredReview() {
            if (activeOperation === operation && _state.value === admitted)
                _state.value = admitted.copy(busy = false, stopCanPreemptRead = false)
        }
        active = scope.launch {
            try {
                // The credential can be replaced before its flow publishes a different client.
                if (activeOperation !== operation) return@launch
                if (!stillCurrent()) {
                    retireOldState()
                    return@launch
                }
                if (!ownsReviewedSelection()) {
                    finishRetiredReview()
                    return@launch
                }
                val result = block(client)
                currentCoroutineContext().ensureActive()
                if (activeOperation !== operation) return@launch
                if (stillCurrent()) {
                    if (!ownsReviewedSelection()) finishRetiredReview()
                    else {
                        _state.value = result.copy(busy = false, stopCanPreemptRead = false)
                        afterSuccess?.invoke(client)
                    }
                } else retireOldState()
            } catch (e: CancellationException) {
                if (activeOperation !== operation) throw e
                if (stillCurrent()) {
                    if (!ownsReviewedSelection()) finishRetiredReview()
                    else _state.value = _state.value.copy(busy = false, stopCanPreemptRead = false, details = null)
                } else retireOldState()
                throw e
            } catch (e: Exception) {
                if (activeOperation !== operation) return@launch
                if (!stillCurrent()) {
                    retireOldState()
                    return@launch
                }
                if (!ownsReviewedSelection()) {
                    finishRetiredReview()
                    return@launch
                }
                if (proposalCall) {
                    val id = when {
                        e is ResearchProposalRequiresLan -> R.string.research_proposal_lan
                        else -> when ((e as? HttpException)?.code()) {
                            403 -> R.string.research_proposal_operator
                            404, 405 -> R.string.research_proposal_older_core
                            400 -> R.string.research_proposal_invalid
                            else -> R.string.research_proposal_unknown
                        }
                    }
                    _state.value = _state.value.copy(busy = false, stopCanPreemptRead = false, proposalMessage = getString(id))
                    return@launch
                }
                val id = when {
                    mutation -> R.string.research_schedule_change_unknown
                    e is HttpException && e.code() == 404 && !detailsCall -> R.string.research_schedule_older_core
                    e is HttpException && (e.code() == 403 || e.code() == 404) -> R.string.research_schedule_access
                    else -> R.string.research_schedule_unavailable
                }
                // Do not keep showing evidence whose access may have been withdrawn, or retry a mutation.
                _state.value = _state.value.copy(
                    loaded = false, busy = false, stopCanPreemptRead = false, entries = emptyList(), details = null, message = getString(id)
                )
            } finally {
                if (activeOperation === operation) activeOperation = null
            }
        }
    }
}
