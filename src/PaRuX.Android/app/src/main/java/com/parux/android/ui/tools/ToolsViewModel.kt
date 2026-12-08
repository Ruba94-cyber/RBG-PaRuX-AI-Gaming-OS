package com.parux.android.ui.tools

import com.parux.android.R
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.parux.android.core.AppContainer
import com.parux.android.core.network.AiStorageBudgetStatus
import com.parux.android.core.network.AvatarGenerateRequest
import com.parux.android.core.network.AvatarProviderStatus
import com.parux.android.core.network.CreateAgentTaskRequest
import com.parux.android.core.network.EndpointRouter
import com.parux.android.core.network.MemoryAddRequest
import com.parux.android.core.network.MemoryEntryDto
import com.parux.android.core.network.MobileIndexStatusDto
import com.parux.android.core.network.ModelFileOption
import com.parux.android.core.network.PairedGgufApi
import com.parux.android.core.network.PairedGgufApprovalRequest
import com.parux.android.core.network.PairedGgufDispatch
import com.parux.android.core.network.PairedGgufReceiptDto
import com.parux.android.core.network.PairedGgufSelectionRequest
import com.parux.android.core.network.ModelSearchResult
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.core.network.PresentationResponse
import com.parux.android.core.network.RagSourceDto
import com.parux.android.core.network.ResearchRequest
import com.parux.android.core.network.ResearchResult
import com.parux.android.core.network.SkillManifest
import com.parux.android.core.network.SpeechEngineStatus
import com.parux.android.core.network.SynthesizeRequest
import com.parux.android.core.network.ThreedEngineStatus
import com.parux.android.core.network.ThreedGenerateRequest
import com.parux.android.core.network.TranscribeRequest
import java.io.IOException
import java.util.UUID
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull

/** A user-facing message held as a string resource so it follows the phone language. */
data class UiNotice(@androidx.annotation.StringRes val res: Int, val arg: String? = null)

data class ToolsUiState(
    val runtime: com.parux.android.core.network.MobileRuntimeStatusDto? = null,
    val runtimeLoading: Boolean = false,
    val runtimeNotice: UiNotice? = null,
    val documentUploading: Boolean = false,
    val documentIndex: MobileIndexStatusDto? = null,
    val documentIndexChecking: Boolean = false,
    val documentIndexUnconfirmed: Boolean = false,
    val documentIndexRetryable: Boolean = false,
    val documentPickerAvailable: Boolean = false,
    val documentNotice: UiNotice? = null,
    val internetEnabled: Boolean = false,
    val memory: List<MemoryEntryDto> = emptyList(),
    val ragSources: List<RagSourceDto> = emptyList(),
    val ragSourceEpoch: Long = 0,
    val skills: List<SkillManifest> = emptyList(),
    val researchAnswer: ResearchResult? = null,
    val researchLoading: Boolean = false,
    val presentation: PresentationResponse? = null,
    val presentationLoading: Boolean = false,
    val speechEngine: SpeechEngineStatus = SpeechEngineStatus(),
    val ttsResult: String? = null,
    val ttsAudioBase64: String? = null,
    val sttResult: String? = null,
    val sttLoading: Boolean = false,
    val modelBudget: AiStorageBudgetStatus? = null,
    val modelResults: List<ModelSearchResult> = emptyList(),
    val modelSearchLoading: Boolean = false,
    val modelOffer: PairedGgufReviewedOffer? = null,
    val modelOfferBusy: Boolean = false,
    val modelCanCheckReceipt: Boolean = false,
    val modelNotice: UiNotice? = null,
    val avatarStatus: AvatarProviderStatus = AvatarProviderStatus(),
    val avatarLoading: Boolean = false,
    val threedEngine: ThreedEngineStatus = ThreedEngineStatus(),
    val threedGenerating: Boolean = false,
    val threedResultBase64: String? = null,
    val threedResultInfo: String? = null,
    val computerUseRunning: Boolean = false,
    val computerUseLog: List<String> = emptyList(),
    val computerUseSummary: String? = null,
    val agentTasks: List<com.parux.android.core.network.AgentTaskDto> = emptyList(),
    val automations: List<com.parux.android.core.network.AutomationDto> = emptyList(),
    val contextEntities: List<com.parux.android.core.network.ContextEntityDto> = emptyList(),
    val contextNeighborhood: com.parux.android.core.network.ContextNeighborhoodResponse? = null,
    val autopilotRun: com.parux.android.core.network.AutopilotRunDto? = null,
    val autopilotStatusMessage: String? = null,
    val stopAllMessage: String? = null,
    val errorMessage: String? = null
)

/**
 * Mobile Tools intentionally exposes only Core-owned, path-free control surfaces. Operations that
 * require a Windows filesystem path or install/modify a workstation runtime (manual benchmarks,
 * Training Lab job creation, engine installation) are configured from PaRuX Windows instead of
 * sending desktop paths through the paired-device API. Computer Use is also workstation-side:
 * Android creates/supervises a durable `computer-use` AgentTask and never gains phone Accessibility
 * or raw Windows input privileges.
 */

internal typealias DocumentChoice = DocumentUploadOwner.Selection<PaRuXHttpClient.AuthenticatedClient, EndpointRouter.Route?>
private typealias DocumentReceipt = DocumentUploadOwner.Receipt<PaRuXHttpClient.AuthenticatedClient, EndpointRouter.Route?>

class ToolsViewModel(private val container: AppContainer) : ViewModel() {
    private val _state = MutableStateFlow(ToolsUiState())
    val state: StateFlow<ToolsUiState> = _state.asStateFlow()

    private fun fail(e: Exception) {
        _state.value = _state.value.copy(errorMessage = e.message ?: container.appContext.getString(R.string.common_error_generic))
    }

    fun dismissError() { _state.value = _state.value.copy(errorMessage = null) }

    fun refreshAll() {
        refreshRuntime(); refreshInternet(); refreshMemory(); refreshRag(); refreshSkills()
        refreshSpeechEngine(); refreshModelBudget(); refreshAvatarStatus(); refreshThreedEngine()
    }

    // ---- Runtime: path-free status and an explicit "load the model now" action. ----
    fun refreshRuntime() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(runtime = client.api.getMobileRuntime()) } catch (_: Exception) {}
        }
    }
    fun loadRuntime() {
        val client = container.client.value ?: return
        if (_state.value.runtimeLoading) return
        _state.value = _state.value.copy(runtimeLoading = true, runtimeNotice = null)
        viewModelScope.launch {
            try {
                _state.value = _state.value.copy(runtime = client.api.loadMobileRuntime(), runtimeLoading = false)
            } catch (e: retrofit2.HttpException) {
                val gaming = e.response()?.errorBody()?.string()?.contains("gaming_active") == true
                _state.value = _state.value.copy(
                    runtimeLoading = false,
                    runtimeNotice = UiNotice(if (gaming) com.parux.android.R.string.runtime_load_gaming else com.parux.android.R.string.runtime_load_failed)
                )
            } catch (_: Exception) {
                _state.value = _state.value.copy(runtimeLoading = false, runtimeNotice = UiNotice(com.parux.android.R.string.runtime_load_failed))
            }
        }
    }

    fun unloadRuntime() {
        val client = container.client.value ?: return
        if (_state.value.runtimeLoading) return
        _state.value = _state.value.copy(runtimeLoading = true, runtimeNotice = null)
        viewModelScope.launch {
            try {
                _state.value = _state.value.copy(runtime = client.api.unloadMobileRuntime(), runtimeLoading = false)
            } catch (e: retrofit2.HttpException) {
                val gaming = e.response()?.errorBody()?.string()?.contains("gaming_active") == true
                _state.value = _state.value.copy(
                    runtimeLoading = false,
                    runtimeNotice = UiNotice(if (gaming) com.parux.android.R.string.runtime_unload_gaming else com.parux.android.R.string.runtime_unload_failed)
                )
            } catch (_: Exception) {
                _state.value = _state.value.copy(runtimeLoading = false, runtimeNotice = UiNotice(com.parux.android.R.string.runtime_unload_failed))
            }
        }
    }

    private val documentOwner = DocumentUploadOwner<PaRuXHttpClient.AuthenticatedClient, EndpointRouter.Route?>()
    private var indexPoll: Job? = null
    private var uploadJob: Job? = null
    private var latestReceipt: DocumentReceipt? = null
    private var documentStateClient: PaRuXHttpClient.AuthenticatedClient? = null
    private var documentStateRoute: EndpointRouter.Route? = null
    private var sourceListClient: PaRuXHttpClient.AuthenticatedClient? = null
    private var sourceListRoute: EndpointRouter.Route? = null
    private var sourceReadRevision = 0L

    private fun docOwnerSnapshot() = container.client.value.let { it to it?.router?.route?.value }

    private fun isConnection(client: PaRuXHttpClient.AuthenticatedClient, route: EndpointRouter.Route?): Boolean {
        val (now, currentRoute) = docOwnerSnapshot()
        return now === client && currentRoute == route
    }

    private var modelClient: PaRuXHttpClient.AuthenticatedClient? = null
    private var modelRoute: EndpointRouter.Route? = null
    private var modelScope = 0L
    private var modelSearchGeneration = 0L
    private var modelAction: Job? = null
    private var modelSearch: Job? = null
    private data class ApprovedGguf(val offer: PairedGgufReviewedOffer, val nonce: UUID)
    private var approvedGguf: ApprovedGguf? = null

    init {
        viewModelScope.launch {
            container.client.collectLatest { client ->
                fun observe() {
                    val (now, route) = docOwnerSnapshot()
                    val retired = documentOwner.retireUnless(now, route)
                    if (retired || (documentStateClient != null && (documentStateClient !== now || documentStateRoute != route))) {
                        documentStateClient = null
                        documentStateRoute = null
                        latestReceipt = null
                        indexPoll?.cancel()
                        uploadJob?.cancel()
                        _state.value = _state.value.copy(documentUploading = false, documentIndex = null,
                            documentIndexChecking = false, documentIndexUnconfirmed = false, documentIndexRetryable = false, documentNotice = null)
                    }
                    if (sourceListClient != null && (sourceListClient !== now || sourceListRoute != route)) {
                        sourceListClient = null
                        sourceListRoute = null
                        _state.value = _state.value.copy(ragSources = emptyList(), ragSourceEpoch = _state.value.ragSourceEpoch + 1)
                        refreshRag()
                    }
                    observeModelConnection(now, route)
                    _state.value = _state.value.copy(documentPickerAvailable = now != null)
                }
                observe()
                client?.router?.route?.collect { observe() }
            }
        }
    }

    internal fun beginDocumentPicker(): DocumentChoice? {
        val (client, route) = docOwnerSnapshot()
        return documentOwner.begin(client, route)?.also {
            documentStateClient = client
            documentStateRoute = route
        }
    }

    internal fun ownsDocumentPicker(choice: DocumentChoice): Boolean {
        val (client, route) = docOwnerSnapshot()
        return documentOwner.owns(choice, client, route)
    }

    internal fun abandonDocumentPicker(choice: DocumentChoice) = documentOwner.abandon(choice)

    internal fun rejectDocumentPicker(choice: DocumentChoice, failure: PickedDocumentBytes.Failure) {
        if (!ownsDocumentPicker(choice)) return
        documentOwner.abandon(choice)
        _state.value = _state.value.copy(documentNotice = UiNotice(when (failure) {
            PickedDocumentBytes.Failure.Empty -> R.string.docs_empty
            PickedDocumentBytes.Failure.TooLarge -> R.string.docs_too_big
            PickedDocumentBytes.Failure.Unreadable -> R.string.docs_unreadable
        }))
    }

    // A receipt confirms file delivery, not that this particular file was indexed.
    internal fun uploadDocument(choice: DocumentChoice, fileName: String, bytes: ByteArray) {
        if (!ownsDocumentPicker(choice) || _state.value.documentUploading) return
        if (bytes.isEmpty() || bytes.size > MAX_DOCUMENT_BYTES) {
            rejectDocumentPicker(choice, if (bytes.isEmpty()) PickedDocumentBytes.Failure.Empty
                else PickedDocumentBytes.Failure.TooLarge)
            return
        }
        _state.value = _state.value.copy(documentUploading = true, documentNotice = null)
        uploadJob = viewModelScope.launch {
            try {
                val encoded = withContext(Dispatchers.Default) {
                    android.util.Base64.encodeToString(bytes, android.util.Base64.NO_WRAP)
                }
                if (!ownsDocumentPicker(choice)) return@launch
                val response = withTimeoutOrNull(35_000) {
                    choice.client.api.uploadMobileDocument(com.parux.android.core.network.MobileDocumentUploadRequest(fileName, encoded))
                } ?: throw IOException("Document admission unconfirmed")
                currentCoroutineContext().ensureActive()
                val (client, route) = docOwnerSnapshot()
                if (!documentOwner.owns(choice, client, route)) return@launch
                if (response.fileName.isBlank()) throw IOException("Document admission unconfirmed")
                val receipt = documentOwner.accept(choice, client, route, response.sourceId)
                latestReceipt = receipt
                _state.value = _state.value.copy(documentUploading = false, documentIndex = null,
                    documentIndexChecking = false, documentIndexUnconfirmed = receipt == null,
                    documentIndexRetryable = receipt != null,
                    documentNotice = UiNotice(R.string.docs_upload_received, response.fileName))
                if (receipt == null) {
                    documentOwner.abandon(choice)
                    indexPoll?.cancel()
                } else watchDocumentIndexing(receipt)
            } catch (e: CancellationException) {
                throw e
            } catch (failure: Exception) {
                if (!ownsDocumentPicker(choice)) return@launch
                documentOwner.abandon(choice)
                val refused = (failure as? retrofit2.HttpException)?.code() in setOf(400, 401, 403, 413, 415)
                _state.value = _state.value.copy(documentUploading = false,
                    documentNotice = UiNotice(if (refused) R.string.docs_upload_rejected else R.string.docs_upload_unconfirmed))
            }
        }
    }

    fun retryDocumentIndexStatus() {
        val receipt = latestReceipt ?: return
        if (_state.value.documentIndexUnconfirmed && indexPoll?.isActive != true) watchDocumentIndexing(receipt)
    }

    private fun watchDocumentIndexing(receipt: DocumentReceipt) {
        fun current(): Boolean {
            val (client, route) = docOwnerSnapshot()
            return documentOwner.owns(receipt, client, route)
        }
        if (!current()) return
        indexPoll?.cancel()
        _state.value = _state.value.copy(documentIndex = null, documentIndexChecking = true, documentIndexUnconfirmed = false)
        indexPoll = viewModelScope.launch {
            val terminal = pollOwnedDocument(current = ::current, read = {
                receipt.selection.client.api.getMobileDocumentStatus(receipt.sourceId).also {
                    currentCoroutineContext().ensureActive()
                }
            }, status = { it.state }, publish = {
                _state.value = _state.value.copy(documentIndex = it, documentIndexChecking = false)
            })
            if (!current()) return@launch
            if (!terminal) {
                _state.value = _state.value.copy(documentIndex = null, documentIndexChecking = false, documentIndexUnconfirmed = true)
            } else if (_state.value.documentIndex?.state == "done") {
                readDocumentSources(receipt.selection.client, receipt.selection.route)
            }
        }
    }

    // ---- Internet ----
    fun refreshInternet() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(internetEnabled = client.api.getInternet().enabled) } catch (_: Exception) {}
        }
    }
    fun setInternet(enabled: Boolean) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(internetEnabled = client.api.setInternet(com.parux.android.core.network.InternetEnabledRequest(enabled)).enabled) }
            catch (e: Exception) { fail(e) }
        }
    }

    // ---- Memory ----
    fun refreshMemory() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(memory = client.api.listMemory()) } catch (e: Exception) { fail(e) }
        }
    }
    fun addMemory(content: String) {
        if (content.isBlank()) return
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { client.api.addMemory(MemoryAddRequest(content = content)); refreshMemory() } catch (e: Exception) { fail(e) }
        }
    }
    fun deleteMemory(id: String) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { client.api.deleteMemory(id); refreshMemory() } catch (e: Exception) { fail(e) }
        }
    }

    // ---- RAG: source paths are selected on Windows; Android only manages existing Core ids. ----
    fun refreshRag() {
        val (client, route) = docOwnerSnapshot()
        if (client != null) viewModelScope.launch { readDocumentSources(client, route) }
    }

    private suspend fun readDocumentSources(client: PaRuXHttpClient.AuthenticatedClient, route: EndpointRouter.Route?) {
        if (!isConnection(client, route)) return
        val revision = ++sourceReadRevision
        try {
            val sources = withTimeoutOrNull(8_000) { client.api.listRagSources() } ?: return
            currentCoroutineContext().ensureActive()
            if (revision == sourceReadRevision && isConnection(client, route)) {
                sourceListClient = client
                sourceListRoute = route
                _state.value = _state.value.copy(ragSources = sources, ragSourceEpoch = _state.value.ragSourceEpoch + 1)
            }
        } catch (e: CancellationException) { throw e }
        catch (_: Exception) { }
    }

    fun reindexRag(id: String, epoch: Long) = mutateKnownSource(id, epoch) { client -> client.api.reindexRagSource(id) }
    fun removeRag(id: String, epoch: Long) = mutateKnownSource(id, epoch) { client -> client.api.removeRagSource(id) }

    private fun mutateKnownSource(id: String, epoch: Long, mutate: suspend (PaRuXHttpClient.AuthenticatedClient) -> Unit) {
        val client = sourceListClient ?: return
        val route = sourceListRoute
        fun stillPresented() = isConnection(client, route) && _state.value.ragSourceEpoch == epoch &&
            _state.value.ragSources.any { it.id == id }
        if (!stillPresented()) return
        viewModelScope.launch {
            if (!stillPresented()) return@launch
            try {
                mutate(client)
                if (isConnection(client, route)) readDocumentSources(client, route)
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) {
                if (isConnection(client, route)) _state.value =
                    _state.value.copy(errorMessage = container.appContext.getString(R.string.common_error_generic))
            }
        }
    }

    // ---- Skills: mobile creation is sanitized again by Core; privileged authoring stays Windows. ----
    fun refreshSkills() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(skills = client.api.listSkills()) } catch (e: Exception) { fail(e) }
        }
    }
    fun setSkillEnabled(id: String, enabled: Boolean) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { client.api.setSkillEnabled(id, com.parux.android.core.network.SkillEnabledRequest(enabled)); refreshSkills() } catch (e: Exception) { fail(e) }
        }
    }
    fun createSkill(displayName: String, description: String, slashCommand: String, preferredModelRole: String, internetRequired: Boolean) {
        if (displayName.isBlank()) return
        val client = container.client.value ?: return
        val manifest = SkillManifest(
            displayName = displayName, name = displayName.lowercase().replace(' ', '-'),
            description = description, slashCommand = slashCommand, category = "Custom", source = "user",
            preferredModelRole = preferredModelRole, internetPolicy = if (internetRequired) "required" else "off"
        )
        viewModelScope.launch {
            try { client.api.createSkill(com.parux.android.core.network.SkillCreateRequest(manifest)); refreshSkills() } catch (e: Exception) { fail(e) }
        }
    }
    fun deleteSkill(id: String) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { client.api.deleteSkill(id); refreshSkills() } catch (e: Exception) { fail(e) }
        }
    }

    // ---- Research ----
    fun runResearch(question: String, mode: String) {
        if (question.isBlank()) return
        val client = container.client.value ?: return
        _state.value = _state.value.copy(researchLoading = true, researchAnswer = null)
        viewModelScope.launch {
            try {
                val result = client.api.research(ResearchRequest(question = question, mode = mode))
                _state.value = _state.value.copy(researchAnswer = result, researchLoading = false)
            } catch (e: Exception) {
                _state.value = _state.value.copy(researchLoading = false)
                fail(e)
            }
        }
    }

    // ---- Presentations ----
    fun generatePresentation(topic: String, slideCount: Int) {
        if (topic.isBlank()) return
        val client = container.client.value ?: return
        _state.value = _state.value.copy(presentationLoading = true, presentation = null)
        viewModelScope.launch {
            try {
                val result = client.api.generatePresentation(com.parux.android.core.network.PresentationRequest(topic = topic, slideCount = slideCount))
                _state.value = _state.value.copy(presentation = result, presentationLoading = false)
            } catch (e: Exception) {
                _state.value = _state.value.copy(presentationLoading = false)
                fail(e)
            }
        }
    }

    // ---- Speech ----
    fun refreshSpeechEngine() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(speechEngine = client.api.getSpeechEngineStatus()) } catch (_: Exception) {}
        }
    }
    fun speak(text: String) {
        if (text.isBlank()) return
        val client = container.client.value ?: return
        viewModelScope.launch {
            try {
                val result = client.api.synthesize(SynthesizeRequest(text = text))
                _state.value = _state.value.copy(ttsAudioBase64 = result.base64Data, ttsResult = container.appContext.getString(R.string.tools_spoken, "%.1f".format(result.durationSeconds)))
            } catch (e: Exception) { fail(e) }
        }
    }
    fun transcribe(audioBase64: String, fileName: String) {
        val client = container.client.value ?: return
        _state.value = _state.value.copy(sttLoading = true, sttResult = null)
        viewModelScope.launch {
            try {
                val result = client.api.transcribe(TranscribeRequest(audioBase64 = audioBase64, fileName = fileName))
                _state.value = _state.value.copy(sttLoading = false, sttResult = result.text)
            } catch (e: Exception) {
                _state.value = _state.value.copy(sttLoading = false)
                fail(e)
            }
        }
    }

    // ---- Model Manager: pinned, single-shot offer review on the current paired Core. ----
    private fun observeModelConnection(client: PaRuXHttpClient.AuthenticatedClient?, route: EndpointRouter.Route?) {
        if (modelClient === client && modelRoute == route) return
        modelClient = client
        modelRoute = route
        modelScope++
        modelSearchGeneration++
        modelSearch?.cancel()
        modelAction?.cancel()
        approvedGguf = null
        _state.value = _state.value.copy(modelBudget = null, modelResults = emptyList(), modelSearchLoading = false,
            modelOffer = null, modelOfferBusy = false, modelCanCheckReceipt = false, modelNotice = null)
    }

    private fun currentModelClient(): PaRuXHttpClient.AuthenticatedClient? {
        val (client, route) = docOwnerSnapshot()
        observeModelConnection(client, route)
        return client
    }

    private fun sameModelScope(owner: PaRuXHttpClient.AuthenticatedClient, scope: Long): Boolean =
        modelScope == scope && modelClient === owner && isConnection(owner, modelRoute)

    // Interceptors recheck these thread-safe StateFlow snapshots immediately before sending.
    private fun modelDispatch(owner: PaRuXHttpClient.AuthenticatedClient) = PairedGgufDispatch {
        container.client.value === owner && owner.router?.route?.value == EndpointRouter.Route.LAN
    }

    fun refreshModelBudget() {
        val client = currentModelClient() ?: return
        val scope = modelScope
        viewModelScope.launch {
            try {
                val budget = client.api.getModelBudget()
                if (sameModelScope(client, scope)) _state.value = _state.value.copy(modelBudget = budget)
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) { }
        }
    }

    fun searchModels(query: String) {
        if (query.isBlank() || _state.value.modelOfferBusy || approvedGguf != null) return
        val client = currentModelClient() ?: return
        val scope = modelScope
        val generation = ++modelSearchGeneration
        modelSearch?.cancel()
        _state.value = _state.value.copy(modelResults = emptyList(), modelSearchLoading = true,
            modelOffer = null, modelNotice = null)
        modelSearch = viewModelScope.launch {
            try {
                val results = withTimeoutOrNull(30_000L) { client.api.searchModels(query.take(240)) }
                if (!sameModelScope(client, scope) || generation != modelSearchGeneration) return@launch
                _state.value = _state.value.copy(modelResults = results.orEmpty().take(10), modelSearchLoading = false,
                    modelNotice = if (results == null) UiNotice(R.string.tools_model_review_unavailable) else null)
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) {
                if (sameModelScope(client, scope) && generation == modelSearchGeneration)
                    _state.value = _state.value.copy(modelSearchLoading = false,
                        modelNotice = UiNotice(R.string.tools_model_review_unavailable))
            }
        }
    }

    fun reviewModelFile(repo: ModelSearchResult, file: ModelFileOption) {
        val client = currentModelClient() ?: return
        if (_state.value.modelOfferBusy || _state.value.modelOffer != null || _state.value.modelSearchLoading
            || approvedGguf != null || _state.value.modelResults.none { it === repo }
            || repo.ggufFiles.none { it === file }) return
        val selected = PairedGgufCandidate.from(repo, file) ?: return
        val api = client.pairedGgufApi
        if (api == null || modelRoute != EndpointRouter.Route.LAN) {
            _state.value = _state.value.copy(modelNotice = UiNotice(R.string.tools_model_review_lan_only))
            return
        }
        val scope = modelScope
        val generation = modelSearchGeneration
        val nonce = UUID.randomUUID()
        _state.value = _state.value.copy(modelOfferBusy = true, modelNotice = null)
        modelAction = viewModelScope.launch {
            try {
                val result = api.review(PairedGgufSelectionRequest(nonce.toString(), selected.repoId,
                    selected.revision, selected.repositoryPath), modelDispatch(client))
                if (!sameModelScope(client, scope) || generation != modelSearchGeneration) return@launch
                val offer = PairedGgufReviewPolicy.reviewed(selected, nonce, result, System.currentTimeMillis())
                _state.value = _state.value.copy(modelOffer = offer, modelOfferBusy = false,
                    modelNotice = if (offer == null) UiNotice(R.string.tools_model_review_unavailable) else null)
            } catch (e: CancellationException) { throw e }
            catch (e: Exception) {
                if (!sameModelScope(client, scope) || generation != modelSearchGeneration) return@launch
                val notice = when ((e as? retrofit2.HttpException)?.code()) {
                    404, 405 -> R.string.tools_model_review_upgrade
                    403 -> R.string.tools_model_review_operator
                    409 -> R.string.tools_model_review_grant_or_unavailable
                    else -> R.string.tools_model_review_unavailable
                }
                _state.value = _state.value.copy(modelOfferBusy = false, modelNotice = UiNotice(notice))
            }
        }
    }

    fun dismissModelOffer(reviewed: PairedGgufReviewedOffer) {
        if (_state.value.modelOffer === reviewed && !_state.value.modelOfferBusy)
            _state.value = _state.value.copy(modelOffer = null)
    }

    fun approveModelOffer(reviewed: PairedGgufReviewedOffer) {
        val client = currentModelClient() ?: return
        if (_state.value.modelOffer !== reviewed || _state.value.modelOfferBusy || approvedGguf != null) return
        if (reviewed.expiresAtMillis <= System.currentTimeMillis()) {
            _state.value = _state.value.copy(modelOffer = null, modelNotice = UiNotice(R.string.tools_model_offer_expired))
            return
        }
        val api = client.pairedGgufApi ?: return
        if (modelRoute != EndpointRouter.Route.LAN) return
        val scope = modelScope
        val approved = ApprovedGguf(reviewed, UUID.randomUUID())
        approvedGguf = approved
        _state.value = _state.value.copy(modelOffer = null, modelOfferBusy = true, modelNotice = null)
        modelAction = viewModelScope.launch {
            // Exactly one approval request; an unknown outcome only permits a read-only receipt check.
            if (!sameModelScope(client, scope) || approvedGguf !== approved) return@launch
            val response = try {
                api.approve(reviewed.details.offerId, PairedGgufApprovalRequest(approved.nonce.toString(), confirm = true),
                    modelDispatch(client))
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) { null }
            if (!sameModelScope(client, scope) || approvedGguf !== approved) return@launch
            if (response != null && PairedGgufReviewPolicy.acceptedReceipt(approved.offer, approved.nonce, response)
                && showGgufReceipt(response)) return@launch
            pollGgufReceipt(client, scope, api, approved)
        }
    }

    fun checkModelReceipt() {
        val client = currentModelClient() ?: return
        val api = client.pairedGgufApi ?: return
        val approved = approvedGguf ?: return
        if (_state.value.modelOfferBusy || modelRoute != EndpointRouter.Route.LAN) return
        val scope = modelScope
        _state.value = _state.value.copy(modelOfferBusy = true, modelCanCheckReceipt = false)
        modelAction = viewModelScope.launch { pollGgufReceipt(client, scope, api, approved) }
    }

    private suspend fun pollGgufReceipt(owner: PaRuXHttpClient.AuthenticatedClient, scope: Long,
        api: PairedGgufApi, approved: ApprovedGguf) {
        repeat(12) {
            if (!sameModelScope(owner, scope) || approvedGguf !== approved) return
            val receipt = try { withTimeoutOrNull(3_000L) { api.receipt(approved.offer.details.offerId, modelDispatch(owner)) } }
            catch (e: CancellationException) { throw e }
            catch (_: Exception) { null }
            if (!sameModelScope(owner, scope) || approvedGguf !== approved) return
            if (receipt == null || !PairedGgufReviewPolicy.acceptedReceipt(approved.offer, approved.nonce, receipt)) {
                _state.value = _state.value.copy(modelOfferBusy = false, modelCanCheckReceipt = true,
                    modelNotice = UiNotice(R.string.tools_model_receipt_uncertain))
                return
            }
            if (showGgufReceipt(receipt)) return
            delay(1_500L)
        }
        if (sameModelScope(owner, scope) && approvedGguf === approved)
            _state.value = _state.value.copy(modelOfferBusy = false, modelCanCheckReceipt = true,
                modelNotice = _state.value.modelNotice ?: UiNotice(R.string.tools_model_receipt_uncertain))
    }

    private fun showGgufReceipt(receipt: PairedGgufReceiptDto): Boolean {
        val notice = when (receipt.state) {
            "AlreadyVerified" -> R.string.tools_model_already_verified
            "Refused" -> R.string.tools_model_approval_refused
            "Expired" -> R.string.tools_model_offer_expired
            "Claimed" -> R.string.tools_model_approval_checking
            "Queued" -> when (receipt.transferStatus) {
                "completed" -> R.string.tools_model_download_completed
                "paused" -> R.string.tools_model_download_paused
                "downloading" -> R.string.tools_model_downloading
                "failed", "cancelled" -> R.string.tools_model_download_stopped
                else -> R.string.tools_model_download_queued
            }
            else -> R.string.tools_model_receipt_uncertain
        }
        val terminal = PairedGgufReviewPolicy.terminal(receipt)
        if (terminal) approvedGguf = null
        _state.value = _state.value.copy(modelOfferBusy = !terminal, modelCanCheckReceipt = false, modelNotice = UiNotice(notice))
        if (terminal && receipt.state in setOf("Queued", "AlreadyVerified")) refreshModelBudget()
        return terminal
    }

    // ---- Avatar Studio ----
    fun refreshAvatarStatus() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(avatarStatus = client.api.getAvatarStatus()) } catch (_: Exception) {}
        }
    }
    fun generateAvatar(text: String) {
        if (text.isBlank()) return
        val client = container.client.value ?: return
        _state.value = _state.value.copy(avatarLoading = true)
        viewModelScope.launch {
            try {
                client.api.generateAvatar(AvatarGenerateRequest(text = text))
                _state.value = _state.value.copy(avatarLoading = false)
            } catch (e: Exception) {
                _state.value = _state.value.copy(avatarLoading = false)
                fail(e)
            }
        }
    }

    // ---- 3D Studio: engine installation stays desktop-only; generation is a safe Core action. ----
    fun refreshThreedEngine() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(threedEngine = client.api.getThreedEngineStatus()) } catch (_: Exception) {}
        }
    }
    fun generateThreed(sourceImageBase64: String, fileName: String) {
        val client = container.client.value ?: return
        _state.value = _state.value.copy(threedGenerating = true, threedResultBase64 = null, threedResultInfo = null)
        viewModelScope.launch {
            try {
                val result = client.api.generateThreed(ThreedGenerateRequest(sourceImageBase64 = sourceImageBase64, fileName = fileName))
                _state.value = _state.value.copy(
                    threedGenerating = false, threedResultBase64 = result.base64Data,
                    threedResultInfo = "${result.fileName} · ${"%.1f".format(result.durationSeconds)}s"
                )
            } catch (e: Exception) {
                _state.value = _state.value.copy(threedGenerating = false)
                fail(e)
            }
        }
    }

    // ---- Computer Use: durable Core/Windows task, never Android Accessibility. ----
    private var computerUseJob: Job? = null
    private var computerUseTaskId: String? = null

    fun runComputerUse(goal: String) {
        if (goal.isBlank()) return
        val client = container.client.value ?: run {
            _state.value = _state.value.copy(computerUseSummary = container.appContext.getString(R.string.tools_not_paired))
            return
        }
        if (computerUseJob?.isActive == true) return

        _state.value = _state.value.copy(
            computerUseRunning = true,
            computerUseLog = emptyList(),
            computerUseSummary = container.appContext.getString(R.string.tools_cu_creating)
        )

        computerUseJob = viewModelScope.launch {
            try {
                val created = client.api.createAgentTask(
                    CreateAgentTaskRequest(goal = goal.trim(), role = "computer-use", maxRepairAttempts = 0)
                )
                computerUseTaskId = created.id
                _state.value = _state.value.copy(
                    computerUseLog = listOf(container.appContext.getString(R.string.tools_cu_created, created.id.take(12))),
                    computerUseSummary = container.appContext.getString(R.string.tools_cu_windows_owns)
                )

                while (isActive) {
                    val current = client.api.getAgentTask(created.id)
                    val serverLogs = try {
                        client.api.getAgentTaskLogs(created.id).logs.map { it.message }.takeLast(20)
                    } catch (_: Exception) {
                        emptyList()
                    }
                    val stage = current.stage?.takeIf { it.isNotBlank() } ?: container.appContext.getString(R.string.tools_core_task)
                    val statusLine = "${current.status.uppercase()} · $stage · ${current.progressPercent}%"
                    val terminal = current.status in listOf("completed", "failed", "cancelled")
                    val approvalPending = current.status in listOf("waiting", "blocked") &&
                        (stage.contains("approval", ignoreCase = true) || stage.contains("computer", ignoreCase = true))
                    val summary = when (current.status) {
                        "completed" -> current.resultJson ?: container.appContext.getString(R.string.tools_cu_done)
                        "failed" -> current.error ?: container.appContext.getString(R.string.tools_cu_fail)
                        "cancelled" -> container.appContext.getString(R.string.tools_cu_cancelled)
                        else -> if (approvalPending)
                            container.appContext.getString(R.string.tools_cu_waiting)
                        else
                            container.appContext.getString(R.string.tools_cu_running)
                    }
                    _state.value = _state.value.copy(
                        computerUseRunning = !terminal,
                        computerUseLog = (serverLogs + statusLine).distinct().takeLast(24),
                        computerUseSummary = summary
                    )
                    if (terminal) break
                    delay(1000)
                }
            } catch (e: Exception) {
                if (isActive) {
                    _state.value = _state.value.copy(
                        computerUseRunning = false,
                        computerUseSummary = container.appContext.getString(R.string.tools_cu_failed, e.message ?: container.appContext.getString(R.string.tools_unknown_error))
                    )
                }
            } finally {
                computerUseTaskId = null
                computerUseJob = null
                if (_state.value.computerUseRunning)
                    _state.value = _state.value.copy(computerUseRunning = false)
            }
        }
    }

    fun stopComputerUse() {
        val client = container.client.value
        val taskId = computerUseTaskId
        computerUseJob?.cancel()
        computerUseJob = null
        computerUseTaskId = null
        _state.value = _state.value.copy(
            computerUseRunning = false,
            computerUseSummary = if (taskId == null) container.appContext.getString(R.string.tools_stopped) else container.appContext.getString(R.string.tools_cancel_requested)
        )
        if (client != null && taskId != null) {
            viewModelScope.launch {
                try { client.api.cancelAgentTask(taskId); refreshAgentTasks() }
                catch (e: Exception) { fail(e) }
            }
        }
    }

    // ---- Multi-Agent Orchestrator + Autopilot supervision ----
    fun refreshAgentTasks() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(agentTasks = client.api.listAgentTasks().tasks) } catch (e: Exception) { fail(e) }
        }
    }

    fun cancelAgentTask(id: String) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { client.api.cancelAgentTask(id); refreshAgentTasks() } catch (e: Exception) { fail(e) }
        }
    }

    fun startAutopilotRun(goal: String, permissionMode: String) {
        if (goal.isBlank()) return
        val client = container.client.value ?: return
        viewModelScope.launch {
            try {
                val run = client.api.startAutopilotRun(com.parux.android.core.network.StartAutopilotRunRequest(goal, permissionMode))
                _state.value = _state.value.copy(autopilotRun = run, autopilotStatusMessage = AutopilotRunText.statusMessage(run))
            } catch (e: Exception) { fail(e) }
        }
    }

    fun checkAutopilotRun(id: String) {
        if (id.isBlank()) return
        val client = container.client.value ?: return
        viewModelScope.launch {
            try {
                val run = client.api.getAutopilotRun(id)
                _state.value = _state.value.copy(autopilotRun = run, autopilotStatusMessage = AutopilotRunText.statusMessage(run))
            } catch (e: Exception) { fail(e) }
        }
    }

    fun cancelAutopilotRun(id: String) {
        if (id.isBlank()) return
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { client.api.cancelAutopilotRun(id); checkAutopilotRun(id) } catch (e: Exception) { fail(e) }
        }
    }

    fun stopAllAgents() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try {
                val result = client.api.stopAllAgents()
                _state.value = _state.value.copy(
                    stopAllMessage = container.appContext.getString(R.string.tools_stopped_all, result.tasksCancelled, result.autopilotRunsCancelled)
                )
                refreshAgentTasks()
            } catch (e: Exception) { fail(e) }
        }
    }

    fun resumeAutomations() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { client.api.resumeAutomations(); _state.value = _state.value.copy(stopAllMessage = container.appContext.getString(R.string.tools_resumed)) }
            catch (e: Exception) { fail(e) }
        }
    }

    // ---- Automation Engine supervision: authoring stays Windows-only. ----
    fun refreshAutomations() {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(automations = client.api.listAutomations().automations) } catch (e: Exception) { fail(e) }
        }
    }

    fun setAutomationEnabled(id: String, enabled: Boolean) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { client.api.setAutomationEnabled(id, com.parux.android.core.network.SetAutomationEnabledRequest(enabled)); refreshAutomations() }
            catch (e: Exception) { fail(e) }
        }
    }

    fun deleteAutomation(id: String) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { client.api.deleteAutomation(id); refreshAutomations() } catch (e: Exception) { fail(e) }
        }
    }

    // ---- Local Context Graph Inspector: read-only on Android. ----
    fun refreshContextEntities(type: String? = null) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(contextEntities = client.api.listContextEntities(type).entities) } catch (e: Exception) { fail(e) }
        }
    }

    fun viewContextNeighborhood(entityId: String) {
        val client = container.client.value ?: return
        viewModelScope.launch {
            try { _state.value = _state.value.copy(contextNeighborhood = client.api.getContextNeighborhood(entityId)) } catch (e: Exception) { fail(e) }
        }
    }
}
