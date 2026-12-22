package com.parux.android.ui.chat

import com.parux.android.R
import android.util.Base64
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.parux.android.core.AppContainer
import com.parux.android.core.network.ChatCompletionMessage
import com.parux.android.core.network.ChatCompletionRequest
import com.parux.android.core.network.ChatImageContent
import com.parux.android.core.network.IncognitoTextWindow
import com.parux.android.core.network.ChatModelRoutingClient
import com.parux.android.core.network.ChatRoutingPreference
import com.parux.android.core.network.ChatStreamClient
import com.parux.android.core.network.ChatStreamEvent
import com.parux.android.core.network.ChatStreamNotEnqueuedException
import com.parux.android.core.network.ConversationRenameRequest
import com.parux.android.core.network.ConversationUpsertRequest
import com.parux.android.core.network.ManagedChatModelInfo
import com.parux.android.core.network.MediaJobModelOption
import com.parux.android.core.network.MediaJobStatus
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.RetainedHistoryRow
import com.parux.android.core.network.reconcileRetainedHistoryRows
import com.parux.android.ui.jobs.MediaAdvancedOptions
import com.parux.android.core.network.ProjectDto
import com.parux.android.core.network.SetChatRoutingPreferenceRequest
import com.parux.android.core.network.SpeechStreamClient
import com.parux.android.core.network.SynthesizeRequest
import com.parux.android.core.network.TranscribeRequest
import java.time.Instant
import java.util.Locale
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import retrofit2.HttpException

enum class LiveVoicePhase { Off, Checking, Listening, Transcribing, Thinking, Speaking }

data class ChatUiState(
    val conversations: List<RetainedHistoryRow> = emptyList(),
    val current: UiConversation = UiConversation(),
    val isStreaming: Boolean = false,
    /** Incognito transcript stays in this screen session; inference runs on the paired Core. */
    val incognito: Boolean = false,
    val privateContextOmitted: Boolean = false,
    // Null while private; a new marker on return retires callbacks from the earlier ordinary visit.
    internal val sharedRoutingVisit: Any? = if (incognito) null else Any(),
    // Exact current publication only, so the screen can withhold an old
    // ordinary transcript while a changed pairing reaches this observer.
    internal val ordinaryDisplayClient: java.lang.ref.WeakReference<Any>? = null,
    // Set with the fresh private conversation. The screen never derives custody
    // from an independently published client change while it still holds old text.
    internal val privateDisplayVisit: ChatPrivateDisplayVisit? = null,
    // Ordinary history navigation does not rotate sharedRoutingVisit. The attachment picker
    // also needs one exact composer visit, independent of title and streamed message updates.
    internal val attachmentComposerVisit: Any = Any(),
    val isLoadingList: Boolean = false,
    val isMutatingHistory: Boolean = false,
    // Keep a previous confirmed Gaming-on gate until the new Core explicitly reports off.
    val gamingMode: Boolean = false,
    val coreHealthKnown: Boolean = false,
    internal val coreStatusClient: java.lang.ref.WeakReference<Any>? = null,
    val aiProfile: String? = null,
    val errorMessage: String? = null,
    val skills: List<com.parux.android.core.network.SkillManifest> = emptyList(),
    val projects: List<ProjectDto> = emptyList(),
    val selectedProjectId: String? = null,
    val voiceModeEnabled: Boolean = false,
    val voicePhase: LiveVoicePhase = LiveVoicePhase.Off,
    val voiceLastTranscript: String? = null,
    val forcedSkillId: String? = null,
    val forcedSkillLabel: String = "Auto",
    val modelRouting: ChatRoutingPreference = ChatRoutingPreference(),
    val managedModels: List<ManagedChatModelInfo> = emptyList(),
    internal val modelRoutingClient: java.lang.ref.WeakReference<Any>? = null,
    val mediaSubmitting: Boolean = false,
    val mediaError: String? = null,
    val mediaReceipt: MediaJobStatus? = null,
    internal val mediaReceiptVisit: Any? = null,
    val mediaReceiptConversation: String? = null,
    val mediaReceiptStale: Boolean = false,
    val mediaHistoryConversation: String? = null,
    val mediaHistoryReferences: List<String> = emptyList(),
    val mediaHistoryIndex: Int = 0,
    internal val mediaHistoryVisit: Any? = null,
    internal val mediaHistoryRetry: Any? = null,
    internal val mediaHistoryRetryPending: Boolean = false,
)

/** Retire read-only media data before publishing a new ordinary/private chat visit. */
private fun ChatUiState.withoutMediaReview(): ChatUiState = copy(
    mediaReceipt = null, mediaReceiptVisit = null, mediaReceiptConversation = null, mediaReceiptStale = false,
    mediaHistoryConversation = null, mediaHistoryReferences = emptyList(), mediaHistoryIndex = 0, mediaHistoryVisit = null,
    mediaHistoryRetry = null, mediaHistoryRetryPending = false, mediaError = null,
)

private fun ChatUiState.hasExactPendingTextTurn(
    conversationId: String, incognitoAtStart: Boolean, userId: String, assistantId: String,
): Boolean = current.id == conversationId && incognito == incognitoAtStart && isStreaming &&
    current.messages.lastOrNull()?.let { it.id == assistantId && it.isStreaming } == true &&
    current.messages.getOrNull(current.messages.lastIndex - 1)?.id == userId

/** Publish confirmed final text only to the exact pending turn. */
internal fun ChatUiState.confirmTextTurn(
    conversationId: String, incognitoAtStart: Boolean, userId: String, assistantId: String, answer: String,
): ChatUiState {
    if (!hasExactPendingTextTurn(conversationId, incognitoAtStart, userId, assistantId)) return this
    val messages = current.messages
    val completed = messages.last().copy(content = answer, isStreaming = false)
    return copy(current = current.copy(messages = messages.dropLast(1) + completed), isStreaming = false)
}

/** Complete an unfinished turn for display only, without changing a successor or privacy mode. */
internal fun ChatUiState.retainDisplayOnlyTurn(
    conversationId: String, incognitoAtStart: Boolean, userId: String, assistantId: String,
    visibleText: String, failureNotice: String? = null,
): ChatUiState {
    if (!hasExactPendingTextTurn(conversationId, incognitoAtStart, userId, assistantId)) return this
    return copy(
        current = current.retainInterruptedTurn(userId, assistantId, visibleText, isError = failureNotice != null),
        isStreaming = false,
        errorMessage = failureNotice,
    )
}

class ChatViewModel(private val container: AppContainer) : ViewModel() {
    private val _state = MutableStateFlow(ChatUiState())
    val state: StateFlow<ChatUiState> = _state.asStateFlow()

    /** Observable local-only connection for an honest, instantly updated
     * offline banner. No authentication data is rendered by the UI. */
    val localCoreConnection = container.client
    private var liveVoiceEngine: LocalVoiceEngine? = null
    private var chatJob: Job? = null
    private var voiceJob: Job? = null
    private var liveVoiceScreen: ChatVoicePermissionRequest? = null
    @Volatile private var liveVoiceVisit: ChatLiveVoiceVisit<PaRuXHttpClient.AuthenticatedClient>? = null
    private var historyListJob: Job? = null
    private val retainedChatOpen = RetainedChatOpenVisit()
    private var historyOpenJob: Job? = null
    private val historyPersistence = ChatHistoryPersistence()
    private val ordinaryPairedVisit = ChatOrdinaryPairingVisit<PaRuXHttpClient.AuthenticatedClient>().apply {
        observe(readOrdinaryRoute())
    }
    private val privatePairedVisit = ChatPrivatePairedVisit(container.client.value)

    private var streamClient: ChatStreamClient? = null
    private var voiceSpeechStreamClient: SpeechStreamClient? = null
    private var mediaReceiptClient: java.lang.ref.WeakReference<PaRuXHttpClient.AuthenticatedClient>? = null
    private var mediaHistoryClient: java.lang.ref.WeakReference<PaRuXHttpClient.AuthenticatedClient>? = null
    private var mediaHistoryJob: Job? = null
    private var mediaSubmissionVisit: Any? = null
    private var allowInitialProjectChoice = true

    private val coreHealthRefresh = ChatCoreHealthRefresh(
        scope = viewModelScope,
        currentClient = { container.client.value },
        resetStatus = { client ->
            _state.value = _state.value.copy(coreHealthKnown = false, aiProfile = null,
                coreStatusClient = client?.let { java.lang.ref.WeakReference<Any>(it) })
        },
        readGaming = { it.api.health().gamingMode },
        readProfile = { it.api.getAiProfile().textProfile },
        commitGaming = { _state.value = _state.value.copy(gamingMode = it, coreHealthKnown = true) },
        stopVoiceForGaming = { if (_state.value.voiceModeEnabled) stopVoiceMode() },
        commitProfile = { _state.value = _state.value.copy(aiProfile = it) },
    )

    init {
        viewModelScope.launch {
            container.client.collect { client ->
                if (liveVoiceVisit?.let { !isLiveVoiceCurrent(it) } == true)
                    stopVoiceMode()
                val retry = _state.value.mediaHistoryRetry as? ChatSavedMediaRetry
                if (retry != null && retry.jobIfCurrent(_state.value, client) == null) {
                    _state.value = _state.value.copy(mediaHistoryRetry = null, mediaHistoryRetryPending = false)
                }
                if (container.client.value !== client) return@collect
                val route = readOrdinaryRoute()
                if (container.client.value !== client || (route != null && route.client !== client)) return@collect
                val retiredOrdinaryVisit = ordinaryPairedVisit.observe(route)
                val displayClient = route?.let { java.lang.ref.WeakReference<Any>(it.client) }
                val retiredPrivateVisit = privatePairedVisit.observe(client) && _state.value.incognito
                if (retiredPrivateVisit || retiredOrdinaryVisit && !_state.value.incognito) {
                    retainedChatOpen.retire()
                    historyOpenJob?.cancel()
                    retireMediaReview()
                    stopGeneration()
                    mediaSubmissionVisit = null
                    if (retiredOrdinaryVisit) allowInitialProjectChoice = false
                    val current = _state.value
                    _state.value = current.withoutMediaReview().copy(
                        current = UiConversation(), privateContextOmitted = false, sharedRoutingVisit = if (current.incognito) null else Any(),
                        ordinaryDisplayClient = displayClient,
                        privateDisplayVisit = if (current.incognito && (client == null || route?.client === client))
                            ChatPrivateDisplayVisit(client) else null,
                        attachmentComposerVisit = Any(), isStreaming = false,
                        errorMessage = null, conversations = emptyList(),
                        projects = emptyList(), selectedProjectId = null, skills = emptyList(),
                        forcedSkillId = null, forcedSkillLabel = "Auto", modelRoutingClient = null,
                        mediaSubmitting = false,
                    )
                } else {
                    _state.value = _state.value.copy(ordinaryDisplayClient = displayClient)
                }
                refreshConversationList()
            }
        }
    }

    fun canCreateMedia(): Boolean {
        val s = _state.value
        return ChatMediaPolicy.canSubmit(currentPairedRoutingClient() != null, s.incognito, s.gamingMode,
            s.isStreaming || chatJob?.isActive == true || s.isMutatingHistory, s.voiceModeEnabled, s.mediaSubmitting)
    }

    fun clearMediaError() { _state.value = _state.value.copy(mediaError = null) }

    internal suspend fun listMediaModels(type: String, scope: ChatMediaDialogScope): List<MediaJobModelOption> {
        val client = currentPairedRoutingClient() ?: throw IllegalStateException("Core disconnected")
        if (!scope.isCurrent(_state.value, client))
            throw IllegalStateException("Media context changed")
        val models = client.api.listMediaJobModels(type)
        if (!scope.isCurrent(_state.value, currentPairedRoutingClient()))
            throw IllegalStateException("Media context changed")
        return models
    }

    /** Explicit media submission, not a chat completion. The original draft
     * is not persisted as a chat message or included in the LLM context. */
    internal fun submitMedia(type: String, prompt: String, sourceImage: String?, options: MediaAdvancedOptions,
                             scope: ChatMediaDialogScope, onAccepted: () -> Unit) {
        val client = currentPairedRoutingClient() ?: return
        if (!scope.isCurrent(_state.value, client)) return
        val expectedConversation = scope.conversationId
        if (!canCreateMedia()) {
            _state.value = _state.value.copy(mediaError = container.appContext.getString(R.string.chat_media_context_changed))
            return
        }
        val request = try { options.toRequest(type, prompt, sourceImage) }
        catch (_: IllegalArgumentException) {
            _state.value = _state.value.copy(mediaError = container.appContext.getString(R.string.chat_media_invalid))
            return
        }
        if (!ChatMediaPolicy.validDraft(type, prompt, sourceImage)) {
            _state.value = _state.value.copy(mediaError = container.appContext.getString(R.string.chat_media_invalid))
            return
        }
        val submission = Any()
        mediaSubmissionVisit = submission
        // An explicitly admitted submission remains separate from the dialog.
        // Its receipt still belongs only to the same composer and paired route.
        fun ownsSubmission() = mediaSubmissionVisit === submission && currentPairedRoutingClient() === client &&
            scope.matchesRoute(_state.value, client)
        mediaHistoryJob?.cancel()
        _state.value = _state.value.let { current ->
            current.copy(mediaSubmitting = true, mediaError = null,
                mediaHistoryVisit = current.mediaHistoryVisit?.let { Any() },
                mediaHistoryRetry = null, mediaHistoryRetryPending = false)
        }
        viewModelScope.launch {
            try {
                val receipt = historyPersistence.afterPendingWrites {
                    if (!ownsSubmission()) return@afterPendingWrites null
                    val conversation = _state.value.current
                    val createsAnchor = conversation.messages.none { !it.sessionOnly }
                    if (createsAnchor) conversation.historyCreation.retire()
                    client.api.createJob(request.copy(
                        conversationId = expectedConversation,
                        createMediaConversationAnchor = createsAnchor,
                    ))
                } ?: return@launch
                if (!ownsSubmission()) return@launch
                if (!ChatMediaResultPolicy.validJobId(receipt.id)) throw IllegalStateException("Missing job receipt")
                // A late acknowledgement belongs to the original and is not
                // adopted by another pairing or replayed on a replacement PC.
                mediaReceiptClient = java.lang.ref.WeakReference(client)
                _state.value = _state.value.copy(mediaReceipt = receipt.copy(asset = receipt.asset?.copy(base64Data = "")),
                    mediaReceiptVisit = Any(), mediaReceiptConversation = expectedConversation, mediaReceiptStale = false)
                if (ownsSubmission()) {
                    if (receipt.conversationLink == "attached") {
                        val state = _state.value
                        val prior = if (state.mediaHistoryConversation == expectedConversation &&
                            mediaHistoryClient?.get() === client) state.mediaHistoryReferences else emptyList()
                        mediaHistoryClient = java.lang.ref.WeakReference(client)
                        _state.value = state.copy(mediaHistoryConversation = expectedConversation,
                            mediaHistoryReferences = ChatMediaResultPolicy.validatedReferences(listOf(receipt.id) + prior),
                            mediaHistoryIndex = 0, mediaHistoryVisit = Any(), mediaHistoryRetry = null, mediaHistoryRetryPending = false)
                        refreshConversationList()
                    } else {
                        _state.value = _state.value.copy(mediaError =
                            container.appContext.getString(R.string.chat_media_history_unconfirmed))
                    }
                    onAccepted()
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (ownsSubmission()) _state.value = _state.value.copy(mediaError = ChatErrors.sanitize(friendlyError(e)) + "\n" +
                    container.appContext.getString(R.string.chat_media_verify_queue))
            } finally {
                if (mediaSubmissionVisit === submission) {
                    mediaSubmissionVisit = null
                    _state.value = _state.value.copy(mediaSubmitting = false)
                }
            }
        }
    }

    internal fun receiptMatchesConnection(visit: Any?, composer: Any, expectedConnection: Any?): Boolean {
        if (visit == null || expectedConnection == null) return false
        val state = _state.value
        val client = currentPairedRoutingClient() ?: return false
        return state.mediaReceiptVisit === visit && state.attachmentComposerVisit === composer &&
            client === expectedConnection && mediaReceiptClient?.get() === client &&
            !state.incognito && state.mediaReceipt != null && state.mediaReceiptConversation == state.current.id
    }

    /** Polling is owned by one exact visible receipt publication. A reopened
     * chat or reselected identical job never revives a former request. */
    internal suspend fun refreshMediaReceipt(id: String, conversation: String, expectedConnection: Any?,
                                             visit: Any, composer: Any): Boolean {
        val client = currentPairedRoutingClient() ?: return false
        fun current(): Boolean {
            val s = _state.value
            return receiptMatchesConnection(visit, composer, expectedConnection) && client === expectedConnection &&
                s.current.id == conversation && s.mediaReceipt?.id == id
        }
        if (!current()) return false
        return try {
            currentCoroutineContext().ensureActive()
            val job = client.api.getJobMetadata(id)
            currentCoroutineContext().ensureActive()
            if (!current()) return false
            if (job.id != id) throw IllegalStateException("Mismatched job status")
            _state.value = _state.value.copy(mediaReceipt = job.copy(asset = job.asset?.copy(base64Data = "")),
                mediaReceiptStale = false)
            !ChatMediaResultPolicy.isTerminal(job.status)
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            currentCoroutineContext().ensureActive()
            if (current()) _state.value = _state.value.copy(mediaReceiptStale = true)
            false // manual refresh, never a continuous retry storm
        }
    }

    internal fun dismissMediaReceipt(visit: Any?, composer: Any, expectedConnection: Any?) {
        if (!receiptMatchesConnection(visit, composer, expectedConnection)) return
        mediaReceiptClient = null
        _state.value = _state.value.copy(mediaReceipt = null, mediaReceiptVisit = null,
            mediaReceiptConversation = null, mediaReceiptStale = false)
    }

    private fun retireMediaReview() {
        mediaHistoryJob?.cancel()
        mediaHistoryClient = null
        mediaReceiptClient = null
    }

    fun refreshConversationList() {
        val client = currentPairedRoutingClient()
        val visit = currentSharedRoutingVisit()
        historyListJob?.cancel()
        if (client == null || visit == null) {
            _state.value = _state.value.copy(conversations = emptyList(), isLoadingList = false)
            return
        }
        val scope = ChatSharedRoutingScope(client, visit)
        _state.value = _state.value.copy(isLoadingList = true)
        historyListJob = viewModelScope.launch {
            try {
                val admitted = scope.onCurrentRoute { it.api.listConversations() }?.rows ?: return@launch
                if (scope.isCurrent() && currentCoroutineContext().isActive) {
                    val state = _state.value
                    val conversations = reconcileRetainedHistoryRows(state.conversations, admitted)
                    _state.value = state.copy(conversations = conversations, isLoadingList = false)
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (scope.isCurrent() && currentCoroutineContext().isActive) {
                    _state.value = _state.value.copy(isLoadingList = false, errorMessage = friendlyError(e))
                }
            }
        }
    }

    fun refreshProjects() {
        val client = currentPairedRoutingClient() ?: return
        val visit = currentSharedRoutingVisit() ?: return
        val scope = ChatSharedRoutingScope(client, visit)
        viewModelScope.launch {
            try {
                val projects = scope.onCurrentRoute {
                    it.api.listProjects().projects.sortedByDescending { project -> project.updatedUtc }
                } ?: return@launch
                if (!scope.isCurrent()) return@launch
                val active = container.activeProjectStore.selection.value
                val selected = if (allowInitialProjectChoice && active.initialized)
                    active.projectId?.takeIf { id -> projects.any { it.id == id } }
                else _state.value.selectedProjectId?.takeIf { id -> projects.any { it.id == id } }
                _state.value = _state.value.copy(projects = projects, selectedProjectId = selected)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) { }
        }
    }

    internal fun setProject(id: String?, scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>) {
        if (!scope.isCurrent()) return
        container.activeProjectStore.select(id)
        _state.value = _state.value.copy(selectedProjectId = id)
    }

    suspend fun refreshHealthAndProfile(expected: PaRuXHttpClient.AuthenticatedClient?) {
        val refresh = coreHealthRefresh.replace(expected) ?: return
        try {
            refresh.join()
        } finally {
            refresh.cancel() // Also stop this screen's owned refresh when leaving Chat.
        }
    }

    private fun currentSharedRoutingVisit(): Any? =
        _state.value.let { if (it.incognito) null else it.sharedRoutingVisit }

    private fun readOrdinaryRoute(): ChatOrdinaryPairingVisit.Route<PaRuXHttpClient.AuthenticatedClient>? {
        val client = container.client.value ?: return null
        val witness = container.currentPairingWitness(client) ?: return null
        return ChatOrdinaryPairingVisit.Route(client, witness.epoch)
    }

    private fun currentPairedRoutingClient(): PaRuXHttpClient.AuthenticatedClient? {
        if (_state.value.incognito) return container.client.value?.takeIf(container::ownsCurrentClient)
        val route = readOrdinaryRoute() ?: return null
        return route.client.takeIf { ordinaryPairedVisit.capture(route) != null }
    }

    private fun ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>.isCurrent(): Boolean =
        isCurrent(currentPairedRoutingClient(), currentSharedRoutingVisit())

    private suspend fun <T> ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>.onCurrentRoute(
        operation: suspend (PaRuXHttpClient.AuthenticatedClient) -> T,
    ): T? = runIfCurrent(::currentPairedRoutingClient, ::currentSharedRoutingVisit, operation)

    internal fun refreshModelRouting(scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>) {
        if (!scope.isCurrent()) return
        viewModelScope.launch {
            try {
                val (client, preference, models) = scope.onCurrentRoute { client ->
                    val routing = ChatModelRoutingClient(client.okHttp, client.endpoint)
                    val preference = routing.getPreference()
                    if (!scope.isCurrent()) return@onCurrentRoute null
                    val models = routing.listManagedModels().sortedBy { it.alias?.takeIf(String::isNotBlank) ?: it.fileName }
                    Triple(client, preference, models)
                } ?: return@launch
                _state.value = _state.value.copy(modelRouting = preference, managedModels = models,
                    modelRoutingClient = java.lang.ref.WeakReference<Any>(client))
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (scope.isCurrent()) _state.value = _state.value.copy(errorMessage = friendlyError(e))
            }
        }
    }

    internal fun setAutoModelRouting(profile: String, scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>) =
        setModelRouting(SetChatRoutingPreferenceRequest(mode = "auto", autoProfile = profile), scope)

    internal fun setManualModelRouting(fileName: String, scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>) =
        setModelRouting(SetChatRoutingPreferenceRequest(mode = "manual", manualModelFileName = fileName), scope)

    private fun setModelRouting(
        request: SetChatRoutingPreferenceRequest,
        scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>,
    ) {
        if (!scope.isCurrent()) return
        viewModelScope.launch {
            try {
                val (client, preference) = scope.onCurrentRoute { client ->
                    ChatModelRoutingClient(client.okHttp, client.endpoint)
                        .setPreference(request) { scope.isCurrent() }?.let { client to it }
                } ?: return@launch
                _state.value = _state.value.copy(modelRouting = preference, errorMessage = null,
                    modelRoutingClient = java.lang.ref.WeakReference<Any>(client))
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (scope.isCurrent()) {
                    _state.value = _state.value.copy(errorMessage = friendlyError(e))
                    refreshModelRouting(scope)
                }
            }
        }
    }

    internal fun setAiProfile(profile: String, scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>) {
        if (!scope.isCurrent()) return
        viewModelScope.launch {
            try {
                val (client, updated) = scope.onCurrentRoute { client ->
                    client to client.api.setAiProfile(com.parux.android.core.network.AiProfileRequest(profile))
                } ?: return@launch
                if (_state.value.coreStatusClient?.get() === client)
                    _state.value = _state.value.copy(aiProfile = updated.textProfile)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (scope.isCurrent()) _state.value = _state.value.copy(errorMessage = friendlyError(e))
            }
        }
    }

    fun newConversation() {
        if (_state.value.mediaSubmitting || _state.value.isStreaming) return
        retainedChatOpen.retire()
        historyOpenJob?.cancel()
        retireMediaReview()
        if (_state.value.voiceModeEnabled) stopVoiceMode()
        _state.value = _state.value.withoutMediaReview().copy(current = UiConversation(), privateContextOmitted = false, attachmentComposerVisit = Any())
    }

    /** Switching modes always starts a fresh conversation so a saved chat never becomes incognito (or vice versa) mid-way. */
    fun setIncognito(enabled: Boolean) {
        if (_state.value.isStreaming || _state.value.mediaSubmitting || _state.value.incognito == enabled) return
        if (_state.value.voiceModeEnabled) stopVoiceMode()
        retainedChatOpen.retire()
        historyOpenJob?.cancel()
        retireMediaReview()
        val client = if (enabled) container.client.value else null
        val privateDisplayVisit = if (enabled && (client == null || container.ownsCurrentClient(client)))
            ChatPrivateDisplayVisit(client) else null
        _state.value = _state.value.withoutMediaReview().copy(incognito = enabled, privateContextOmitted = false,
            privateDisplayVisit = privateDisplayVisit, sharedRoutingVisit = if (enabled) null else Any(),
            modelRoutingClient = null,
            current = UiConversation(), attachmentComposerVisit = Any(), errorMessage = null,
            voiceLastTranscript = null)
        refreshConversationList()
    }

    private fun ownsHistoryRow(target: RetainedHistoryRow): Boolean =
        !_state.value.incognito && _state.value.conversations.any { it === target }

    /** Renames a saved conversation on the PC after any preceding turn write. */
    internal fun renameConversation(target: RetainedHistoryRow, newTitle: String,
        scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>) {
        val client = currentPairedRoutingClient() ?: return
        if (!scope.isCurrent() || !ownsHistoryRow(target)) return
        val id = target.id
        val title = newTitle.trim().take(120)
        if (title.isEmpty() || !beginHistoryMutation()) return
        fun canApply() = scope.isCurrent() && ownsHistoryRow(target)
        viewModelScope.launch {
            try {
                historyPersistence.afterPendingWrites {
                    if (!canApply() || _state.value.isStreaming) return@afterPendingWrites
                    // Never fall back to rewriting a typed phone projection: it omits
                    // fields owned by the desktop and can overwrite newer conversation data.
                    client.api.renameConversation(id, ConversationRenameRequest(title))
                    if (canApply()) {
                        val state = _state.value
                        if (state.current.id == id) _state.value = state.copy(current = state.current.copy(title = title))
                        refreshConversationList()
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                if (canApply()) _state.value = _state.value.copy(errorMessage =
                    container.appContext.getString(R.string.chatvm_rename_unconfirmed))
            } finally {
                _state.value = _state.value.copy(isMutatingHistory = false)
            }
        }
    }

    internal fun deleteConversation(target: RetainedHistoryRow, scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>) {
        val client = currentPairedRoutingClient() ?: return
        if (!scope.isCurrent() || !ownsHistoryRow(target)) return
        val id = target.id
        if (!beginHistoryMutation()) return
        fun canApply() = scope.isCurrent() && ownsHistoryRow(target)
        viewModelScope.launch {
            try {
                historyPersistence.afterPendingWrites {
                    if (!canApply() || _state.value.isStreaming) return@afterPendingWrites
                    client.api.deleteConversation(id)
                    if (canApply()) {
                        if (_state.value.current.id == id && !_state.value.isStreaming) newConversation()
                        refreshConversationList()
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (canApply()) _state.value = _state.value.copy(errorMessage = friendlyError(e))
            } finally {
                _state.value = _state.value.copy(isMutatingHistory = false)
            }
        }
    }

    private fun beginHistoryMutation(): Boolean {
        val state = _state.value
        if (state.incognito || state.isStreaming || state.isMutatingHistory || state.mediaSubmitting) return false
        if (state.voiceModeEnabled) stopVoiceMode()
        _state.value = _state.value.copy(isMutatingHistory = true)
        return true
    }

    /** Drops the last answer and asks again with the same prompt (and image). */
    internal fun regenerateLast(scope: ChatRegenerateScope): Boolean {
        val state = _state.value
        val client = currentPairedRoutingClient() ?: return false
        val prompt = scope.currentPrompt(state, client) ?: return false
        return enqueueChatTurn(prompt.content, prompt.imageAttachment, null,
            expectedChatId = state.current.id, expectedIncognito = state.incognito, regeneration = scope)
    }

    fun refreshSkills() {
        val client = currentPairedRoutingClient() ?: return
        val visit = currentSharedRoutingVisit() ?: return
        val scope = ChatSharedRoutingScope(client, visit)
        viewModelScope.launch {
            try {
                val skills = scope.onCurrentRoute {
                    it.api.listSkills().filter { skill -> skill.enabled && skill.platforms.contains("Android") }
                } ?: return@launch
                if (scope.isCurrent()) _state.value = _state.value.copy(skills = skills)
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) { }
        }
    }

    internal fun setForcedSkill(id: String?, label: String,
        scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>) {
        if (!scope.isCurrent()) return
        _state.value = _state.value.copy(forcedSkillId = id, forcedSkillLabel = label)
    }

    fun parseSlashCommand(text: String): Pair<String?, String> {
        if (text.isEmpty() || text[0] != '/') return null to text
        val end = text.indexOfFirst { it.isWhitespace() }.let { if (it < 0) text.length else it }
        val command = text.substring(0, end)
        val match = _state.value.skills.firstOrNull { it.slashCommand.isNotEmpty() && it.slashCommand.equals(command, ignoreCase = true) }
            ?: return null to text
        return match.id to if (end < text.length) text.substring(end).trimStart() else ""
    }

    internal fun openConversation(target: RetainedHistoryRow, scope: ChatSharedRoutingScope<PaRuXHttpClient.AuthenticatedClient>) {
        if (!scope.isCurrent() || !ownsHistoryRow(target)) return
        val id = target.id
        if (_state.value.mediaSubmitting || _state.value.isStreaming || _state.value.incognito) return
        val client = currentPairedRoutingClient() ?: return
        if (_state.value.voiceModeEnabled) stopVoiceMode()
        val ticket = retainedChatOpen.begin()
        historyOpenJob?.cancel()
        mediaHistoryJob?.cancel()
        val previous = _state.value.current
        fun ownsOpen(): Boolean = retainedChatOpen.owns(ticket) && scope.isCurrent() && ownsHistoryRow(target) &&
            !_state.value.incognito && !_state.value.isStreaming && !_state.value.mediaSubmitting
        fun canApply() = ownsOpen() && _state.value.current === previous
        historyOpenJob = viewModelScope.launch {
            try {
                val response = historyPersistence.afterPendingWrites {
                    if (canApply()) client.api.getConversation(id) else null
                } ?: return@launch
                if (!canApply()) return@launch
                if (!response.isSuccessful) throw HttpException(response)
                val doc = response.body() ?: throw IllegalStateException("Missing history document")
                val parsed = RetainedChatDocument.read(PaRuXHttpClient.json, id, doc)
                if (parsed == null) {
                    if (canApply()) _state.value = _state.value.copy(errorMessage =
                        container.appContext.getString(R.string.chatvm_history_unconfirmed))
                    return@launch
                }
                if (canApply()) {
                    val opened = parsed.toUi()
                    val route = readOrdinaryRoute()
                    if (route?.client === client) ordinaryPairedVisit.capture(route)?.let { original ->
                        RetainedHistoryRevision.observed(response, opened, client, original)
                            ?.let(opened.historyCreation::remember)
                    }
                    if (!canApply()) return@launch
                    retireMediaReview()
                    _state.value = _state.value.withoutMediaReview().copy(current = opened, attachmentComposerVisit = Any())
                    restoreMediaHistory(id, client) {
                        val state = _state.value
                        ownsOpen() && state.current === opened && state.mediaReceipt == null
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (canApply()) _state.value = _state.value.copy(errorMessage =
                    if (e is HttpException && e.code() == 401) ChatErrors.PAIR_AGAIN
                    else container.appContext.getString(R.string.chatvm_history_unconfirmed))
            }
        }
    }

    private suspend fun restoreMediaHistory(
        conversationId: String,
        client: PaRuXHttpClient.AuthenticatedClient,
        canApply: () -> Boolean,
    ) {
        if (!canApply()) return
        // Old Core versions do not have this endpoint. Never fall back to downloading
        // a payload or submitting another media job when restoring history.
        val ids = try {
            ChatMediaResultPolicy.validatedReferences(client.api.getConversationMediaRefs(conversationId))
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            // HTTP 404 is expected on older Core. Other lookup failures are visible.
            if (canApply() && !(e is HttpException && e.code() == 404)) {
                _state.value = _state.value.copy(mediaError =
                    container.appContext.getString(R.string.chat_media_history_unavailable))
            }
            null
        } ?: return
        if (!canApply()) return
        mediaHistoryClient = java.lang.ref.WeakReference(client)
        _state.value = _state.value.copy(mediaHistoryConversation = conversationId, mediaHistoryReferences = ids,
            mediaHistoryIndex = 0, mediaHistoryVisit = Any(), mediaHistoryRetry = null, mediaHistoryRetryPending = false)
        val selection = ChatSavedMediaSelection.capture(_state.value, client) ?: return
        loadHistoryMedia(selection.jobId, conversationId, client) {
            canApply() && selection.isCurrent(_state.value, currentPairedRoutingClient())
        }
    }

    internal fun captureSavedMediaSelection(state: ChatUiState, expectedClient: Any?): ChatSavedMediaSelection? {
        if (state.mediaHistoryVisit == null || expectedClient == null) return null
        val client = currentPairedRoutingClient() ?: return null
        if (client !== expectedClient || mediaHistoryClient?.get() !== client) return null
        return ChatSavedMediaSelection.capture(state, client)?.takeIf { it.isCurrent(_state.value, client) }
    }

    internal fun browseHistoryMedia(expected: ChatSavedMediaSelection, delta: Int) {
        val client = currentPairedRoutingClient() ?: return
        val state = _state.value
        if (mediaHistoryClient?.get() !== client) return
        val position = expected.nextIndex(state, client, delta) ?: return
        val moved = state.copy(mediaHistoryIndex = position, mediaHistoryVisit = Any(), mediaReceipt = null,
            mediaReceiptVisit = null, mediaReceiptConversation = null, mediaReceiptStale = false,
            mediaError = null, mediaHistoryRetry = null, mediaHistoryRetryPending = false)
        val selection = ChatSavedMediaSelection.capture(moved, client) ?: return
        mediaHistoryJob?.cancel()
        mediaReceiptClient = null
        _state.value = moved
        mediaHistoryJob = viewModelScope.launch {
            loadHistoryMedia(selection.jobId, selection.conversationId, client) {
                mediaHistoryClient?.get() === client && selection.isCurrent(_state.value, currentPairedRoutingClient())
            }
        }
    }

    internal fun canRetrySavedMedia(expected: Any?): Boolean {
        val state = _state.value
        val retry = expected as? ChatSavedMediaRetry ?: return false
        return state.mediaHistoryRetry === retry && !state.mediaHistoryRetryPending &&
            retry.jobIfCurrent(state, currentPairedRoutingClient()) != null
    }

    internal fun retrySavedMedia(expected: Any?) {
        val state = _state.value
        val retry = expected as? ChatSavedMediaRetry ?: return
        if (state.mediaHistoryRetry !== retry || state.mediaHistoryRetryPending) return
        val client = currentPairedRoutingClient() ?: return
        val id = retry.jobIfCurrent(state, client) ?: return
        mediaHistoryJob?.cancel()
        _state.value = state.copy(mediaHistoryRetryPending = true, mediaError = null)
        mediaHistoryJob = viewModelScope.launch {
            try {
                loadHistoryMedia(id, retry.conversationId, client) {
                    val current = _state.value
                    current.mediaHistoryRetry === retry && retry.jobIfCurrent(current, currentPairedRoutingClient()) == id
                }
            } finally {
                val current = _state.value
                if (current.mediaHistoryRetry === retry) {
                    _state.value = current.copy(mediaHistoryRetryPending = false)
                }
            }
        }
    }

    private suspend fun loadHistoryMedia(
        id: String,
        conversationId: String,
        client: PaRuXHttpClient.AuthenticatedClient,
        canApply: () -> Boolean,
    ) {
        try {
            currentCoroutineContext().ensureActive()
            if (!canApply()) return
            val status = client.api.getJobMetadata(id)
            currentCoroutineContext().ensureActive()
            if (!canApply()) return
            if (status.id != id) throw IllegalStateException("Mismatched job status")
            mediaReceiptClient = java.lang.ref.WeakReference(client)
            _state.value = _state.value.copy(mediaReceipt = status.copy(asset = status.asset?.copy(base64Data = "")),
                mediaReceiptVisit = Any(), mediaReceiptConversation = conversationId, mediaReceiptStale = false,
                mediaHistoryRetry = null, mediaHistoryRetryPending = false, mediaError = null)
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            currentCoroutineContext().ensureActive()
            if (canApply()) {
                val current = _state.value
                _state.value = current.copy(
                    mediaError = container.appContext.getString(R.string.chat_media_history_unavailable),
                    mediaHistoryRetry = ChatSavedMediaRetry.capture(current, conversationId, id, client),
                    mediaHistoryRetryPending = false)
            }
        }
    }

    private fun gamingGateMessage(confirmedMessage: Int): String {
        val status = _state.value
        val client = container.client.value
        val message = if (client == null) R.string.chatvm_not_connected
            else if (status.coreHealthKnown && status.coreStatusClient?.get() === client) confirmedMessage
            else R.string.chatvm_core_status_unconfirmed
        return container.appContext.getString(message)
    }

    /**
     * Returns whether the turn was admitted to the local queue. The Compose
     * composer must retain the draft if there is no connected Core, Gaming
     * has suspended AI, or another answer is already streaming.
     */
    internal fun captureAttachmentPickerScope(
        picker: ChatAttachmentPickerVisit, expectedState: ChatUiState, expectedClient: PaRuXHttpClient.AuthenticatedClient?,
    ): ChatAttachmentPickerScope? {
        val state = _state.value
        val client = currentPairedRoutingClient()
        if (state.attachmentComposerVisit !== expectedState.attachmentComposerVisit ||
            state.sharedRoutingVisit !== expectedState.sharedRoutingVisit || state.current.id != expectedState.current.id ||
            client !== expectedClient) return null
        return ChatAttachmentPickerScope.capture(picker, state, client, client != null && container.ownsCurrentClient(client))
    }

    internal fun ownsAttachmentPickerScope(scope: ChatAttachmentPickerScope): Boolean {
        val client = currentPairedRoutingClient()
        return scope.matches(_state.value, client, client != null && container.ownsCurrentClient(client))
    }

    internal fun sendPickedAttachmentMessage(text: String, image: ScopedPendingChatImage, oneShotSkillId: String?): Boolean =
        enqueueChatTurn(text, image.value, oneShotSkillId, expectedChatId = null, expectedIncognito = false,
            pickedAttachment = image.scope)

    fun sendMessage(
        text: String,
        image: PendingImage? = null,
        oneShotSkillId: String? = null,
        expectedChatId: String? = null,
        expectedIncognito: Boolean? = null,
        expectedSharedVisit: Any? = null,
    ): Boolean = enqueueChatTurn(text, image, oneShotSkillId, expectedChatId, expectedIncognito,
        expectedSharedVisit = expectedSharedVisit)

    private fun enqueueChatTurn(
        text: String,
        image: PendingImage?,
        oneShotSkillId: String?,
        expectedChatId: String?,
        expectedIncognito: Boolean?,
        regeneration: ChatRegenerateScope? = null,
        pickedAttachment: ChatAttachmentPickerScope? = null,
        expectedSharedVisit: Any? = null,
    ): Boolean {
        if (text.isBlank() && image == null) return false
        val admitted = _state.value
        if (pickedAttachment != null && !ownsAttachmentPickerScope(pickedAttachment)) return false
        if (expectedChatId != null && expectedChatId != admitted.current.id
            || expectedIncognito != null && expectedIncognito != admitted.incognito
            || expectedSharedVisit != null && expectedSharedVisit !== admitted.sharedRoutingVisit) return false
        if (admitted.isStreaming || admitted.mediaSubmitting || admitted.isMutatingHistory
            || admitted.incognito && image != null) return false
        if (_state.value.gamingMode) {
            _state.value = _state.value.copy(errorMessage = gamingGateMessage(R.string.chatvm_gaming))
            return false
        }
        val route = if (admitted.incognito) null else readOrdinaryRoute()
        val ordinaryVisit = ordinaryPairedVisit.capture(route)
        val client = if (admitted.incognito) currentPairedRoutingClient() else route?.client
        if (regeneration != null && regeneration.currentPrompt(admitted, currentPairedRoutingClient()) == null) return false
        if (client == null || (if (admitted.incognito) !privatePairedVisit.admits(client) else ordinaryVisit == null)) {
            _state.value = _state.value.copy(errorMessage = container.appContext.getString(R.string.chatvm_not_connected))
            return false
        }
        val privateWindow = if (admitted.incognito) {
            val fitted = if (text.length > IncognitoTextWindow.MaximumBodyBytes) null else {
                val instruction = RouterService.systemPrompt(RouterService.classify(text))
                val history = admitted.current.messagesForModel().map {
                    ChatCompletionMessage(it.role, it.content,
                        images = it.imageAttachment?.let { image ->
                            listOf(ChatImageContent(image.fileName, image.mediaType, image.base64Data))
                        } ?: emptyList())
                }
                IncognitoTextWindow.prepare(instruction, history, text)
            }
            fitted ?: run {
                _state.value = admitted.copy(errorMessage = container.appContext.getString(R.string.chat_incognito_context_too_large))
                return false
            }
        } else null
        if (_state.value.voiceModeEnabled) stopVoiceMode()
        chatJob?.cancel()
        chatJob = viewModelScope.launch {
            val current = _state.value
            if (current.current.id != admitted.current.id || current.incognito != admitted.incognito) return@launch
            if (admitted.incognito && (current.current !== admitted.current ||
                current.privateDisplayVisit !== admitted.privateDisplayVisit)) return@launch
            if (pickedAttachment != null && !ownsAttachmentPickerScope(pickedAttachment)) return@launch
            if (regeneration != null && regeneration.currentPrompt(current, currentPairedRoutingClient()) == null)
                return@launch
            runChatTurn(text, image, oneShotSkillId,
                expectedClient = client, expectedOrdinaryVisit = ordinaryVisit, regeneration = regeneration,
                privateWindow = privateWindow)
        }
        return true
    }

    private fun isLiveVoiceCurrent(visit: ChatLiveVoiceVisit<PaRuXHttpClient.AuthenticatedClient>,
        requireCurrentCredential: Boolean = true): Boolean {
        val state = _state.value
        val currentClient = if (requireCurrentCredential) currentPairedRoutingClient() else container.client.value
        return visit.isCurrent(liveVoiceVisit, currentClient, state.current.id,
            state.incognito, state.voiceModeEnabled, state.gamingMode)
    }

    internal fun captureVoicePermission(screen: ChatVoicePermissionRequest, state: ChatUiState,
        client: Any?): ChatVoicePermissionIntent? {
        if (client == null) return null
        val intent = ChatVoicePermissionIntent(screen, state.current.id, state.attachmentComposerVisit, client)
        return intent.takeIf(::ownsVoicePermission)
    }

    internal fun ownsVoicePermission(intent: ChatVoicePermissionIntent): Boolean {
        val state = _state.value
        return !state.incognito && !state.gamingMode && !state.isStreaming &&
            !state.voiceModeEnabled && !state.mediaSubmitting && !state.isMutatingHistory &&
            intent.matches(state.current.id, state.attachmentComposerVisit, currentPairedRoutingClient())
    }

    internal fun startVoiceMode(permissionIntent: ChatVoicePermissionIntent) {
        if (!ownsVoicePermission(permissionIntent)) return
        val state = _state.value
        if (state.incognito || state.mediaSubmitting || state.isMutatingHistory || state.voiceModeEnabled || state.isStreaming) return
        val client = currentPairedRoutingClient() ?: return
        if (currentPairedRoutingClient() !== client ||
            !permissionIntent.matches(state.current.id, state.attachmentComposerVisit, client)) return
        if (state.gamingMode) {
            _state.value = state.copy(errorMessage = gamingGateMessage(R.string.chatvm_gaming_voice))
            return
        }
        val visit = ChatLiveVoiceVisit.capture(client, state.current.id, state.incognito, state.gamingMode) ?: return
        liveVoiceEngine?.stopAll()
        voiceSpeechStreamClient?.cancel()
        voiceSpeechStreamClient = null
        voiceJob?.cancel()
        val voiceEngine = LocalVoiceEngine(container.appContext)
        liveVoiceEngine = voiceEngine
        liveVoiceScreen = permissionIntent.screen
        liveVoiceVisit = visit
        _state.value = state.copy(voiceModeEnabled = true, voicePhase = LiveVoicePhase.Checking,
            voiceLastTranscript = null, errorMessage = null)
        voiceJob = viewModelScope.launch {
            fun isCurrent() = isActive && isLiveVoiceCurrent(visit)
            try {
                if (!isCurrent()) return@launch
                val speech = client.api.getSpeechEngineStatus()
                if (!isCurrent()) return@launch
                if (!speech.sttInstalled || !speech.ttsInstalled) {
                    failVoice(container.appContext.getString(R.string.chatvm_voice_runtime))
                    return@launch
                }
                while (isCurrent()) {
                    _state.value = _state.value.copy(voicePhase = LiveVoicePhase.Listening)
                    val wav = voiceEngine.captureUtterance()
                    if (!isCurrent()) break
                    if (wav == null) continue
                    _state.value = _state.value.copy(voicePhase = LiveVoicePhase.Transcribing)
                    val request = TranscribeRequest(Base64.encodeToString(wav, Base64.NO_WRAP), "parux-live-voice.wav")
                    if (!isCurrent()) break
                    val transcription = client.api.transcribe(request)
                    if (!isCurrent()) break
                    val spokenText = transcription.text.trim()
                    if (spokenText.isBlank()) continue
                    _state.value = _state.value.copy(voicePhase = LiveVoicePhase.Thinking, voiceLastTranscript = spokenText)
                    val answer = runChatTurn(
                        spokenText,
                        expectedClient = client,
                        expectedVoiceVisit = visit,
                        additionalSystemPrompt = "Live Voice mode is active. Answer conversationally and directly for speech playback. Prefer concise natural sentences; avoid markdown tables or long code blocks unless essential."
                    )
                    if (!isCurrent()) break
                    if (answer.isNullOrBlank()) continue
                    _state.value = _state.value.copy(voicePhase = LiveVoicePhase.Speaking)
                    val localVoice = if (Locale.getDefault().language.equals("it", ignoreCase = true)) "if_sara" else ""
                    val speechStream = SpeechStreamClient(client.okHttp, client.endpoint)
                    voiceSpeechStreamClient = speechStream
                    try {
                        if (isCurrent()) voiceEngine.playStreamingPcmWithBargeIn(
                            speechStream.stream(SynthesizeRequest(answer, localVoice)) { enqueue ->
                                container.enqueueForCurrentClient(client) {
                                    isLiveVoiceCurrent(visit, requireCurrentCredential = false) && enqueue()
                                }
                            }
                        )
                    } finally {
                        speechStream.cancel()
                        if (voiceSpeechStreamClient === speechStream) voiceSpeechStreamClient = null
                    }
                }
            } catch (_: CancellationException) { }
            catch (_: SecurityException) {
                if (isCurrent()) failVoice(container.appContext.getString(R.string.chatvm_mic))
            } catch (e: Exception) {
                if (isCurrent()) failVoice(container.appContext.getString(R.string.chatvm_voice_stopped) + friendlyError(e))
            } finally {
                // A retired coroutine must never cancel playback or clear a successor session.
                if (liveVoiceVisit === visit) {
                    liveVoiceVisit = null
                    liveVoiceScreen = null
                    liveVoiceEngine = null
                    voiceEngine.stopAll()
                    _state.value = _state.value.copy(voiceModeEnabled = false, voicePhase = LiveVoicePhase.Off,
                        voiceLastTranscript = null)
                }
            }
        }
    }

    fun interruptVoicePlayback() {
        if (!_state.value.voiceModeEnabled || _state.value.voicePhase != LiveVoicePhase.Speaking) return
        liveVoiceEngine?.stopPlayback()
        voiceSpeechStreamClient?.cancel()
        voiceSpeechStreamClient = null
        _state.value = _state.value.copy(voicePhase = LiveVoicePhase.Listening)
    }

    internal fun retireVoiceScreen(screen: ChatVoicePermissionRequest) {
        if (liveVoiceScreen === screen) stopVoiceMode()
    }

    fun stopVoiceMode() {
        if (!_state.value.voiceModeEnabled && _state.value.voicePhase == LiveVoicePhase.Off) return
        liveVoiceVisit = null
        liveVoiceScreen = null
        _state.value = _state.value.copy(voiceModeEnabled = false, voicePhase = LiveVoicePhase.Off, voiceLastTranscript = null)
        liveVoiceEngine?.stopAll()
        liveVoiceEngine = null
        voiceSpeechStreamClient?.cancel()
        voiceSpeechStreamClient = null
        voiceJob?.cancel()
        streamClient?.cancel()
        voiceJob = null
    }

    private fun failVoice(message: String) {
        liveVoiceVisit = null
        liveVoiceScreen = null
        liveVoiceEngine?.stopAll()
        liveVoiceEngine = null
        voiceSpeechStreamClient?.cancel()
        voiceSpeechStreamClient = null
        _state.value = _state.value.copy(voiceModeEnabled = false, voicePhase = LiveVoicePhase.Off,
            voiceLastTranscript = null, errorMessage = message)
    }

    private suspend fun runChatTurn(
        text: String,
        image: PendingImage? = null,
        oneShotSkillId: String? = null,
        additionalSystemPrompt: String? = null,
        expectedClient: PaRuXHttpClient.AuthenticatedClient? = null,
        regeneration: ChatRegenerateScope? = null,
        expectedVoiceVisit: ChatLiveVoiceVisit<PaRuXHttpClient.AuthenticatedClient>? = null,
        expectedOrdinaryVisit: ChatOrdinaryPairingVisit.Visit? = null,
        privateWindow: IncognitoTextWindow? = null,
    ): String? {
        if (text.isBlank() && image == null) return null
        val client = currentPairedRoutingClient() ?: return null
        if (expectedClient != null && client !== expectedClient) return null
        fun voiceIsCurrent() = expectedVoiceVisit == null || isLiveVoiceCurrent(expectedVoiceVisit)
        if (!voiceIsCurrent()) return null
        if (_state.value.isStreaming || _state.value.isMutatingHistory) return null
        if (_state.value.gamingMode) {
            _state.value = _state.value.copy(errorMessage = gamingGateMessage(R.string.chatvm_gaming_long))
            return null
        }

        val route = if (image != null) RouteKind.Vision else RouterService.classify(text)
        val before = _state.value
        if (regeneration != null && regeneration.currentPrompt(before, currentPairedRoutingClient()) == null) return null
        val previous = if (regeneration == null) before.current
            else before.current.copy(messages = before.current.messages.dropLast(2))
        val incognito = before.incognito
        val ordinaryRoute = if (incognito) null else readOrdinaryRoute()
        val ordinaryVisit = expectedOrdinaryVisit ?: ordinaryPairedVisit.capture(ordinaryRoute)
        if (!incognito && (ordinaryRoute?.client !== client || !ordinaryPairedVisit.admits(ordinaryVisit, ordinaryRoute)))
            return null
        if (incognito && (privateWindow == null || image != null || !privatePairedVisit.admits(client) || currentPairedRoutingClient() !== client))
            return null
        val userMessage = UiMessage(role = "user", content = text, route = RouterService.label(route), imageAttachment = image)
        val assistantMessage = UiMessage(role = "assistant", content = "", isStreaming = true)
        val conversation = previous.copy(messages = previous.messages + userMessage + assistantMessage, updatedUtc = Instant.now().toString())
        _state.value = _state.value.copy(current = conversation, isStreaming = true, errorMessage = null,
            privateContextOmitted = incognito && privateWindow?.omittedEarlierPairs == true)

        val wireMessages = if (incognito) mutableListOf() else buildList {
            var system = RouterService.systemPrompt(route)
            if (!additionalSystemPrompt.isNullOrBlank()) system = if (system.isNullOrBlank()) additionalSystemPrompt else system + "\n\n" + additionalSystemPrompt
            system?.takeIf { it.isNotBlank() }?.let { add(ChatCompletionMessage(role = "system", content = it)) }
            conversation.messagesForModel().forEach { m ->
                add(ChatCompletionMessage(
                    role = m.role,
                    content = m.content,
                    images = if (m.imageAttachment != null) listOf(ChatImageContent(m.imageAttachment.fileName, m.imageAttachment.mediaType, m.imageAttachment.base64Data)) else emptyList()
                ))
            }
        }.toMutableList()

        val forcedSkillId = if (incognito) null else oneShotSkillId ?: _state.value.forcedSkillId
        val selectedProjectId = _state.value.selectedProjectId.takeUnless { incognito }
        val sc = ChatStreamClient(client.okHttp, client.endpoint)
        streamClient = sc
        val builder = StringBuilder()
        var settled = false
        var confirmedAnswer: String? = null

        fun stillOwnsVisibleTurn(): Boolean = if (incognito)
            privatePairedVisit.admits(client) && container.client.value === client
        else ordinaryPairedVisit.admits(ordinaryVisit, readOrdinaryRoute())

        fun keepUnconfirmedTurn(notice: String, showError: Boolean = true) {
            if (settled) return
            settled = true
            if (!stillOwnsVisibleTurn()) return
            val partial = finalAssistantText(builder.toString())
            _state.value = _state.value.retainDisplayOnlyTurn(conversation.id, incognito,
                userMessage.id, assistantMessage.id, partial.ifEmpty { notice }, notice.takeIf { showError })
        }

        var enqueueAdmitted = false

        fun canEnqueueRegeneration(): Boolean {
            val current = _state.value
            return regeneration?.routeIsCurrent(current.incognito, currentPairedRoutingClient()) == true &&
                container.client.value === client &&
                current.hasExactPendingTextTurn(conversation.id, incognito, userMessage.id, assistantMessage.id)
        }

        fun restoreUnsentRegeneration(): Boolean {
            if (regeneration == null || enqueueAdmitted || settled) return false
            settled = true
            val current = _state.value
            if (stillOwnsVisibleTurn() && current.hasExactPendingTextTurn(
                    conversation.id, incognito, userMessage.id, assistantMessage.id)) {
                _state.compareAndSet(current, current.copy(current = before.current, isStreaming = false))
            }
            return true
        }

        fun retireUnsentRegeneration(): Boolean =
            regeneration != null && !canEnqueueRegeneration() && restoreUnsentRegeneration()

        try {
            if (incognito) {
                val capability = ChatIncognitoCapability.observe { client.api.health().incognitoChat }
                if (retireUnsentRegeneration()) return null
                val refusal = when (capability) {
                    ChatIncognitoCapability.SUPPORTED -> null
                    ChatIncognitoCapability.NOT_ADVERTISED -> R.string.chat_incognito_upgrade_core
                    ChatIncognitoCapability.UNCONFIRMED -> R.string.chat_incognito_capability_unavailable
                }
                if (refusal != null) {
                    keepUnconfirmedTurn(container.appContext.getString(refusal))
                    return null
                }
            }
            if (!selectedProjectId.isNullOrBlank()) {
                val pack = try { client.api.getProjectKnowledge(selectedProjectId) }
                catch (e: CancellationException) { throw e }
                catch (e: Exception) {
                    if (retireUnsentRegeneration()) return null
                    val message = container.appContext.getString(R.string.chatvm_project_ctx) + friendlyError(e)
                    keepUnconfirmedTurn(message)
                    return null
                }
                val projectContext = "You are working inside the explicitly selected PaRuX Project. Use the following Core-resolved bounded Project evidence as context. Do not invent missing Project state.\n\n" + pack.promptText
                if (wireMessages.firstOrNull()?.role == "system") {
                    val currentSystem = wireMessages.first()
                    wireMessages[0] = currentSystem.copy(content = currentSystem.content + "\n\n" + projectContext)
                } else wireMessages.add(0, ChatCompletionMessage(role = "system", content = projectContext))
            }

            // Project preflight suspends. Do not dispatch on a route or turn that changed meanwhile.
            if (retireUnsentRegeneration()) return null
            if (!voiceIsCurrent() || currentPairedRoutingClient() !== client || !stillOwnsVisibleTurn()
                || !_state.value.hasExactPendingTextTurn(
                    conversation.id, incognito, userMessage.id, assistantMessage.id)) {
                keepUnconfirmedTurn(container.appContext.getString(R.string.chatvm_stream_interrupted))
                return null
            }
            val request = if (incognito) checkNotNull(privateWindow).request else ChatCompletionRequest(
                model = "local-default", messages = wireMessages, stream = true, skillId = forcedSkillId)
            val turnContext = currentCoroutineContext()
            val events = sc.streamReviewed(request, conversation.id, selectedProjectId, incognito) { enqueue ->
                container.enqueueForCurrentClient(client) {
                    // Both ordinary and private turns pass the persisted-owner gate.
                    val canEnqueue = if (regeneration != null) canEnqueueRegeneration()
                        else _state.value.hasExactPendingTextTurn(conversation.id, incognito,
                            userMessage.id, assistantMessage.id)
                    if (!canEnqueue || !voiceIsCurrent() || !stillOwnsVisibleTurn()) false
                    else {
                        turnContext.ensureActive()
                        enqueue { enqueueAdmitted = true }
                        true
                    }
                }
            }
            events.collect { event ->
                // Streaming deltas remain in memory. Confirmed completion and every
                // outbound transition use the full persisted-owner check.
                if (settled || expectedVoiceVisit?.let { !isLiveVoiceCurrent(it, requireCurrentCredential = false) } == true
                    || !stillOwnsVisibleTurn() || !_state.value.hasExactPendingTextTurn(
                        conversation.id, incognito, userMessage.id, assistantMessage.id)) return@collect
                when (event) {
                    is ChatStreamEvent.ModelRouted -> {
                        val selected = event.selectedModel ?: "configured model"
                        val policy = if (event.manualLock) "Manual lock" else "Auto · ${prettyAutoProfile(event.autoProfile)}"
                        val evidence = buildList {
                            event.selectedIntelligence?.let { add("capability ${"%.2f".format(Locale.US, it)}") }
                            event.tokensPerSecond?.let { add("${"%.1f".format(Locale.US, it)} tok/s") }
                        }.joinToString(" · ")
                        val label = listOf(selected, policy, evidence.takeIf { it.isNotBlank() }).filterNotNull().joinToString(" · ")
                        updateAssistantMessage(assistantMessage.id, builder.toString(), true, modelRouteLabel = label, modelRouteReason = event.reason)
                    }
                    is ChatStreamEvent.Delta -> {
                        builder.append(event.text)
                        updateAssistantMessage(assistantMessage.id, builder.toString(), true)
                    }
                    is ChatStreamEvent.CloudFallback -> {
                        val model = event.model.takeIf { it.isNotBlank() }?.let { " ($it)" } ?: ""
                        val why = event.reason?.takeIf { it.isNotBlank() }?.let { container.appContext.getString(R.string.chatvm_cloud_why) + it.take(140) } ?: ""
                        updateAssistantMessage(
                            assistantMessage.id, builder.toString(), true,
                            cloudFallbackNotice = container.appContext.getString(R.string.chatvm_cloud, event.provider, model, why)
                        )
                    }
                    ChatStreamEvent.SwitchedToUncensored -> updateAssistantMessage(assistantMessage.id, builder.toString(), true, switchedToUncensored = true)
                    is ChatStreamEvent.RagSources -> updateAssistantMessage(assistantMessage.id, builder.toString(), true, ragSources = event.files)
                    is ChatStreamEvent.SkillSelected -> {
                        if (!(event.mode == "auto" && event.displayName.equals("General", ignoreCase = true))) {
                            val label = event.displayName + when (event.mode) {
                                "forced" -> " (forced)"
                                "slash" -> " (/" + event.displayName.lowercase() + ")"
                                else -> ""
                            }
                            updateAssistantMessage(assistantMessage.id, builder.toString(), true, skillUsed = label)
                        }
                    }
                    ChatStreamEvent.Done -> {
                        if (!voiceIsCurrent() || currentPairedRoutingClient() !== client) {
                            keepUnconfirmedTurn(container.appContext.getString(R.string.chatvm_stream_interrupted))
                            return@collect
                        }
                        val answer = finalAssistantText(builder.toString())
                        val before = _state.value
                        val after = before.confirmTextTurn(conversation.id, incognito, userMessage.id, assistantMessage.id, answer)
                        if (after === before) return@collect
                        settled = true
                        _state.value = after
                        confirmedAnswer = answer.takeIf { it.isNotBlank() }
                        if (!incognito && ordinaryVisit != null)
                            persistConfirmedTextTurn(client, conversation.id, ordinaryVisit,
                                previous, userMessage.id, assistantMessage.id, regeneration == null)
                    }
                    ChatStreamEvent.Interrupted, ChatStreamEvent.StreamFailed -> {
                        val message = container.appContext.getString(
                            if (event == ChatStreamEvent.StreamFailed) R.string.chatvm_stream_failed
                            else R.string.chatvm_stream_interrupted
                        )
                        keepUnconfirmedTurn(message)
                    }
                    is ChatStreamEvent.Error -> {
                        val message = event.failure?.let { failure ->
                            ChatErrors.render(failure) { id, args -> container.appContext.getString(id, *args) }
                        } ?: event.message
                        keepUnconfirmedTurn(message)
                    }
                }
            }
            return confirmedAnswer
        } catch (_: ChatStreamNotEnqueuedException) {
            restoreUnsentRegeneration()
            return null
        } catch (e: CancellationException) {
            if (!restoreUnsentRegeneration())
                keepUnconfirmedTurn(container.appContext.getString(R.string.chat_media_status_cancelled), showError = false)
            throw e
        } catch (e: Exception) {
            if (!retireUnsentRegeneration()) keepUnconfirmedTurn(friendlyError(e))
            return null
        } finally {
            if (streamClient === sc) streamClient = null
            if (!settled && !retireUnsentRegeneration()) keepUnconfirmedTurn(container.appContext.getString(R.string.chatvm_stream_interrupted))
        }
    }

    internal fun stopVisibleGeneration(scope: ChatStopScope) {
        val client = container.client.value ?: return
        if (!container.ownsCurrentClient(client) || !scope.isCurrent(_state.value, client)) return
        stopGeneration()
    }

    fun stopGeneration() {
        // Cancel the owner coroutine before the socket can report an error for the stopped turn.
        chatJob?.cancel()
        chatJob = null
        if (_state.value.voiceModeEnabled) stopVoiceMode()
        else streamClient?.cancel()
    }

    private fun updateAssistantMessage(
        id: String,
        content: String,
        streaming: Boolean,
        isError: Boolean = false,
        switchedToUncensored: Boolean? = null,
        ragSources: List<String>? = null,
        skillUsed: String? = null,
        modelRouteLabel: String? = null,
        modelRouteReason: String? = null,
        cloudFallbackNotice: String? = null
    ) {
        val conversation = _state.value.current
        val updatedMessages = conversation.messages.map { message ->
            if (message.id == id) message.copy(
                content = content,
                isStreaming = streaming,
                isError = isError,
                switchedToUncensored = switchedToUncensored ?: message.switchedToUncensored,
                ragSources = ragSources ?: message.ragSources,
                skillUsed = skillUsed ?: message.skillUsed,
                modelRouteLabel = modelRouteLabel ?: message.modelRouteLabel,
                modelRouteReason = modelRouteReason ?: message.modelRouteReason,
                cloudFallbackNotice = cloudFallbackNotice ?: message.cloudFallbackNotice
            ) else message
        }
        _state.value = _state.value.copy(current = conversation.copy(messages = updatedMessages))
    }

    private fun persistConfirmedTextTurn(
        client: PaRuXHttpClient.AuthenticatedClient,
        conversationId: String,
        visit: ChatOrdinaryPairingVisit.Visit,
        previous: UiConversation,
        userMessageId: String,
        assistantMessageId: String,
        ordinaryFollowUp: Boolean,
    ) {
        fun ownsOriginalRoute(): Boolean {
            val route = readOrdinaryRoute()
            return route?.client === client && ordinaryPairedVisit.admits(visit, route)
        }
        val current = _state.value
        if (!ownsOriginalRoute() || current.current.id != conversationId || current.incognito) return
        val conversation = current.current
        if (conversation.messages.isEmpty() || previous.historyCreation !== conversation.historyCreation) return
        val title = if (conversation.title == "New chat") deriveTitle(conversation) else conversation.title
        val toSave = conversation.copy(title = title)
        fun ownsVisibleOrdinaryConversation(): Boolean {
            val state = _state.value
            return ownsOriginalRoute() && !state.incognito && state.current.id == conversationId &&
                state.current.historyCreation === toSave.historyCreation
        }
        fun showNotSaved(message: Int) {
            val state = _state.value
            if (ownsVisibleOrdinaryConversation() && state.current.updatedUtc == toSave.updatedUtc)
                _state.value = state.copy(errorMessage = container.appContext.getString(message))
        }
        viewModelScope.launch {
            var heldLocally = false
            historyPersistence.persist(
                isOriginalClient = ::ownsVisibleOrdinaryConversation,
                canRefresh = { !_state.value.incognito },
                save = {
                    check(ownsVisibleOrdinaryConversation())
                    if (toSave.historyCreation.reserve(toSave.id)) {
                        val documentJson = PaRuXHttpClient.json.encodeToString(
                            com.parux.android.core.network.ConversationDoc.serializer(), toSave.toDoc())
                        val request = ConversationUpsertRequest(title, toSave.createdUtc, toSave.updatedUtc, documentJson)
                        val response = client.api.saveConversation(toSave.id, retainedHistoryCreateBody(PaRuXHttpClient.json, request))
                        val acknowledged = response.body()
                        if (!response.isSuccessful || acknowledged?.id != toSave.id ||
                            acknowledged.documentJson != documentJson) throw IllegalStateException("Unconfirmed history creation")
                        if (ownsVisibleOrdinaryConversation()) {
                            RetainedHistoryRevision.observed(response, toSave, client, visit)
                                ?.let(toSave.historyCreation::remember)
                        }
                        return@persist
                    }

                    val prefix = previous.messages.filter { !it.sessionOnly && !it.isStreaming }
                    val complete = toSave.messages.filter { !it.sessionOnly && !it.isStreaming }
                    val user = complete.getOrNull(prefix.size)
                    val assistant = complete.getOrNull(prefix.size + 1)
                    if (!ordinaryFollowUp || complete.size != prefix.size + 2 ||
                        prefix.indices.any { prefix[it] !== complete[it] } ||
                        user == null || user.id != userMessageId || user.role != "user" ||
                        assistant == null || assistant.id != assistantMessageId || assistant.role != "assistant" ||
                        user.imageAttachment != null || user.isError || assistant.isError) {
                        heldLocally = true
                        return@persist
                    }
                    val basis = toSave.historyCreation.reserveAppend(toSave.id, client, visit, prefix)
                    val body = basis?.body(PaRuXHttpClient.json, user.content, assistant.content)
                    if (basis == null || body == null) {
                        heldLocally = true
                        return@persist
                    }
                    val response = client.api.appendRetainedText(toSave.id, body)
                    if (!response.isSuccessful) {
                        response.errorBody()?.close()
                        when (response.code()) {
                            400, 403, 404, 405, 409 -> {
                                heldLocally = true
                                return@persist
                            }
                            else -> throw IllegalStateException("Unconfirmed history append")
                        }
                    }
                    val received = response.body()?.takeIf { response.isSuccessful }?.let { basis.accept(it, complete) }
                        ?: throw IllegalStateException("Unconfirmed history append")
                    if (ownsVisibleOrdinaryConversation()) toSave.historyCreation.remember(received)
                },
                refresh = {
                    if (heldLocally) showNotSaved(R.string.chatvm_history_update_held_locally)
                    else refreshConversationList()
                },
                unconfirmed = { showNotSaved(R.string.chatvm_history_save_unconfirmed) },
            )
        }
    }

    fun dismissError() { _state.value = _state.value.copy(errorMessage = null) }

    override fun onCleared() {
        liveVoiceVisit = null
        liveVoiceScreen = null
        liveVoiceEngine?.stopAll()
        liveVoiceEngine = null
        voiceSpeechStreamClient?.cancel()
        voiceSpeechStreamClient = null
        voiceJob?.cancel()
        chatJob?.cancel()
        streamClient?.cancel()
        super.onCleared()
    }

    private fun prettyAutoProfile(profile: String?): String = when (profile) {
        "max_intelligence" -> "Max intelligence"
        "responsive" -> "Responsive"
        "custom" -> "Custom"
        else -> "Balanced"
    }

    private fun friendlyError(e: Exception): String = ChatErrors.describe(e)
}