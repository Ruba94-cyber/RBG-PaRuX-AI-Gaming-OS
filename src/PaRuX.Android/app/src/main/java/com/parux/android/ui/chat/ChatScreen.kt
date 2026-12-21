package com.parux.android.ui.chat

import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.VisibilityOff
import androidx.compose.material.icons.filled.Visibility
import com.parux.android.R
import androidx.compose.ui.res.stringResource
import android.Manifest
import android.content.ContentResolver
import android.content.pm.PackageManager
import android.net.Uri
import android.util.Base64
import java.io.ByteArrayOutputStream
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.AttachFile
import androidx.compose.material.icons.filled.History
import androidx.compose.material.icons.filled.Mic
import androidx.compose.material.icons.filled.MicOff
import androidx.compose.material.icons.automirrored.filled.Send
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material3.Card
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.key
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import com.parux.android.core.network.ChatRoutingPreference
import com.parux.android.core.network.RetainedHistoryRow
import com.parux.android.core.network.ManagedChatModelInfo
import com.parux.android.core.network.ProjectDto
import com.parux.android.ui.jobs.CreateJobDialog

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun ChatScreen(viewModel: ChatViewModel, privateChatWindow: AndroidPrivateChatWindow) {
    val state by viewModel.state.collectAsState()
    val localCore by viewModel.localCoreConnection.collectAsState()
    val regenerateVisit = remember(viewModel) { ChatRegenerateVisit() }
    DisposableEffect(regenerateVisit) { onDispose(regenerateVisit::retire) }
    val stopVisit = remember(viewModel) { ChatStopVisit() }
    DisposableEffect(stopVisit) { onDispose(stopVisit::retire) }
    val stopScope = ChatStopScope.capture(state, localCore, stopVisit)
    val currentCoreStatus = localCore != null && state.coreStatusClient?.get() === localCore
    val ordinaryChatVisible = localCore != null && state.ordinaryDisplayClient?.get() === localCore
    val privateDisplayVisit = state.privateDisplayVisit
    val privateView = LocalView.current
    val windowLease = privateChatWindow.lease
    val privateLaneCurrent = state.incognito && privateDisplayVisit?.allows(localCore) == true
    val windowVisit = remember(privateView, windowLease, localCore, privateLaneCurrent,
        privateDisplayVisit, state.attachmentComposerVisit) { Any() }
    var windowAdmitted by remember(windowVisit, privateLaneCurrent) { mutableStateOf<Boolean?>(null) }
    DisposableEffect(windowLease, windowVisit, privateLaneCurrent) {
        if (privateLaneCurrent) {
            if (windowLease.acquire(windowVisit, privateView))
                windowLease.confirmAfterProtectedFrame(windowVisit, privateView) { windowAdmitted = it }
            else windowAdmitted = false
        }
        onDispose { windowLease.retire(windowVisit) }
    }
    val privateChatVisible = privateLaneCurrent && windowAdmitted == true && windowLease.permits(windowVisit, privateView)
    val visibleMessages = when {
        state.incognito && privateChatVisible -> state.current.messages
        !state.incognito && ordinaryChatVisible -> state.current.messages
        else -> emptyList()
    }
    var showHistory by remember(localCore, state.sharedRoutingVisit) { mutableStateOf(false) }
    // A private draft is kept in memory only, separately from saved composer state.
    val privateComposerVisit = remember(viewModel) { ChatPrivateComposerVisit() }
    DisposableEffect(privateComposerVisit) { onDispose(privateComposerVisit::retire) }
    val composerChatId = state.current.id
    val composerVisit = state.attachmentComposerVisit
    val composerIncognito = state.incognito
    val savedComposer = rememberSaveable { mutableStateOf("") }
    val privateComposer = remember(composerChatId, privateDisplayVisit, privateChatVisible) { mutableStateOf("") }
    var composerText by (if (composerIncognito) privateComposer else savedComposer)
    fun isPrivateComposerCurrent(): Boolean {
        val latest = viewModel.state.value
        return privateComposerVisit.admits() && latest.incognito && latest.current.id == composerChatId &&
            latest.attachmentComposerVisit === composerVisit && latest.privateDisplayVisit === privateDisplayVisit &&
            privateDisplayVisit?.allows(viewModel.localCoreConnection.value) == true &&
            windowAdmitted == true && windowLease.permits(windowVisit, privateView)
    }
    val attachmentPicker = remember(viewModel) { ChatAttachmentPickerVisit() }
    DisposableEffect(attachmentPicker) { onDispose(attachmentPicker::retire) }
    var pendingImage by remember(state.sharedRoutingVisit, state.attachmentComposerVisit, localCore) {
        mutableStateOf<ScopedPendingChatImage?>(null)
    }
    var attachmentError by remember(state.sharedRoutingVisit, state.attachmentComposerVisit, localCore) {
        mutableStateOf<String?>(null)
    }
    // A changed chat/privacy mode or paired PC invalidates the media dialog.
    // The ordinary composer remains untouched even if submission is uncertain.
    var mediaDialog by remember(state.current.id, state.incognito, state.sharedRoutingVisit, state.attachmentComposerVisit, localCore) {
        mutableStateOf<ChatMediaDialogScope?>(null)
    }
    val context = LocalContext.current
    val ordinaryListState = rememberLazyListState()
    // Scroll position is transcript metadata too. Never pass a private viewport
    // through the saveable ordinary list or retain it after its display visit.
    val privateListState = remember(composerChatId, privateDisplayVisit, privateChatVisible) { LazyListState() }
    val listState = if (composerIncognito) privateListState else ordinaryListState
    val receiptVisit = state.mediaReceiptVisit
    val receiptComposer = state.attachmentComposerVisit
    val receiptClient = localCore?.takeIf { viewModel.receiptMatchesConnection(receiptVisit, receiptComposer, it) }
    val visibleReceipt = state.mediaReceipt?.takeIf {
        receiptClient != null && ordinaryChatVisible && !state.incognito && state.mediaReceiptConversation == state.current.id
    }
    var mediaRefresh by remember(receiptVisit, receiptClient) { mutableStateOf(0) }
    // A visible chat owns this polling job. Navigation, privacy mode and
    // pairing changes cancel it automatically; no media payload is polled.
    LaunchedEffect(receiptVisit, receiptComposer, receiptClient, mediaRefresh) {
        val id = visibleReceipt?.id ?: return@LaunchedEffect
        val client = receiptClient ?: return@LaunchedEffect
        val visit = receiptVisit ?: return@LaunchedEffect
        val conversation = state.current.id
        while (viewModel.refreshMediaReceipt(id, conversation, client, visit, receiptComposer)) {
            kotlinx.coroutines.delay(3000)
        }
    }

    // Owned by the visible screen: refresh on entry and every connection replacement.
    LaunchedEffect(localCore, state.sharedRoutingVisit) {
        viewModel.refreshHealthAndProfile(localCore)
    }

    val sharedRoutingScope = if (!state.incognito) {
        state.sharedRoutingVisit?.let { visit -> localCore?.let { ChatSharedRoutingScope(it, visit) } }
    } else null
    LaunchedEffect(localCore, state.sharedRoutingVisit) {
        sharedRoutingScope?.let {
            viewModel.refreshModelRouting(it)
            viewModel.refreshSkills()
            viewModel.refreshProjects()
        }
    }
    LaunchedEffect(listState, composerChatId, visibleMessages.size) {
        if (composerIncognito && !isPrivateComposerCurrent()) return@LaunchedEffect
        if (visibleMessages.isNotEmpty()) listState.animateScrollToItem(visibleMessages.size - 1)
    }

    val imagePicker = rememberLauncherForActivityResult(ActivityResultContracts.GetContent()) { uri: Uri? ->
        val result = attachmentPicker.consume(viewModel::ownsAttachmentPickerScope,
            uri?.let { selected -> { uriToPendingImage(context.contentResolver, selected) } })
        if (result != null) {
            val image = result.value
            if (image == null) {
                attachmentError = context.getString(R.string.chat_attach_failed)
            } else {
                pendingImage = ScopedPendingChatImage(image, result.scope)
                attachmentError = null
            }
        }
    }
    val voicePermissionRequest = remember(viewModel) { ChatVoicePermissionRequest() }
    DisposableEffect(voicePermissionRequest) {
        onDispose {
            voicePermissionRequest.retire()
            viewModel.retireVoiceScreen(voicePermissionRequest)
        }
    }
    val microphonePermission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        val intent = voicePermissionRequest.consume(viewModel::ownsVoicePermission)
        if (intent != null) {
            if (granted) viewModel.startVoiceMode(intent)
            else viewModel.microphonePermissionDenied()
        }
    }

    fun toggleVoice() {
        if (state.voiceModeEnabled) {
            if (state.voicePhase == LiveVoicePhase.Speaking) viewModel.interruptVoicePlayback()
            else viewModel.stopVoiceMode()
            return
        }
        val intent = viewModel.captureVoicePermission(voicePermissionRequest, state, localCore) ?: return
        if (ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
            viewModel.startVoiceMode(intent)
        } else if (voicePermissionRequest.start(intent)) {
            try {
                microphonePermission.launch(Manifest.permission.RECORD_AUDIO)
            } catch (_: IllegalStateException) {
                voicePermissionRequest.discard(intent)
            } catch (_: android.content.ActivityNotFoundException) {
                voicePermissionRequest.discard(intent)
            }
        }
    }

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(androidx.compose.ui.res.stringResource(com.parux.android.R.string.app_display_name)) },
                actions = {
                    IconButton(onClick = { viewModel.setIncognito(!state.incognito) }) {
                        Icon(
                            if (state.incognito) Icons.Default.VisibilityOff else Icons.Default.Visibility,
                            contentDescription = stringResource(if (state.incognito) R.string.chat_incognito_on else R.string.chat_incognito_off),
                            tint = if (state.incognito) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }
                    IconButton(
                        onClick = {
                            viewModel.refreshConversationList()
                            showHistory = true
                        },
                        enabled = localCore != null && !state.incognito && !state.isStreaming && !state.mediaSubmitting && !state.isMutatingHistory
                    ) { Icon(Icons.Default.History, contentDescription = stringResource(R.string.chat_history)) }
                    IconButton(onClick = viewModel::newConversation, enabled = !state.isStreaming && !state.mediaSubmitting) {
                        Icon(Icons.Default.Add, contentDescription = stringResource(R.string.chat_new))
                    }
                }
            )
        }
    ) { padding ->
        Column(Modifier.padding(padding).fillMaxSize().imePadding()) {
            if (localCore != null && state.gamingMode)
                GamingBanner(confirmed = currentCoreStatus && state.coreHealthKnown)
            if (state.incognito) {
                Surface(color = MaterialTheme.colorScheme.secondaryContainer, modifier = Modifier.fillMaxWidth()) {
                    Text(stringResource(R.string.chat_incognito_banner),
                        modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSecondaryContainer)
                }
                if (privateChatVisible && state.privateContextOmitted)
                    Text(stringResource(R.string.chat_incognito_context_omitted),
                        modifier = Modifier.padding(horizontal = 12.dp, vertical = 4.dp),
                        style = MaterialTheme.typography.bodySmall)
                if (privateLaneCurrent && windowAdmitted == false)
                    Text(stringResource(R.string.chat_incognito_window_unavailable),
                        modifier = Modifier.padding(horizontal = 12.dp, vertical = 4.dp),
                        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
            }
            if (localCore == null) {
                Surface(color = MaterialTheme.colorScheme.surfaceVariant,
                    modifier = Modifier.fillMaxWidth()) {
                    Text(stringResource(R.string.chat_not_connected),
                        modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
            if (sharedRoutingScope != null) {
                key(localCore, state.sharedRoutingVisit) {
                    ProfileRow(current = state.aiProfile.takeIf { currentCoreStatus },
                        enabled = true, onChange = { viewModel.setAiProfile(it, sharedRoutingScope) })
                    if (state.modelRoutingClient?.get() === localCore) {
                        ModelSelectorRow(
                            preference = state.modelRouting,
                            models = state.managedModels,
                            onAuto = { viewModel.setAutoModelRouting(it, sharedRoutingScope) },
                            onManual = { viewModel.setManualModelRouting(it, sharedRoutingScope) }
                        )
                    }
                }
            }
            if (!state.incognito && ordinaryChatVisible) {
                ProjectSelectorRow(state.projects, state.selectedProjectId) { id ->
                    sharedRoutingScope?.let { viewModel.setProject(id, it) }
                }
                SkillSelectorRow(state.skills, state.forcedSkillLabel) { id, label ->
                    sharedRoutingScope?.let { viewModel.setForcedSkill(id, label, it) }
                }
            }
            if (!state.incognito && state.voiceModeEnabled) {
                LiveVoiceStatusBar(state.voicePhase, state.voiceLastTranscript, viewModel::interruptVoicePlayback, viewModel::stopVoiceMode)
            }

            if (visibleMessages.isEmpty()) {
                EmptyState(Modifier.weight(1f), !state.incognito && ordinaryChatVisible && state.selectedProjectId != null)
            } else {
                LazyColumn(Modifier.weight(1f).fillMaxWidth(), state = listState, contentPadding = PaddingValues(12.dp)) {
                    items(visibleMessages, key = { it.id }) { message ->
                        val copyScope = ChatReplyCopyScope.capture(state, localCore, message)
                        val regenerate = ChatRegenerateScope.capture(state, localCore, message, regenerateVisit)
                        MessageBubble(
                            message,
                            onCopy = copyScope?.let { scope ->
                                { write -> scope.copyIfCurrent(
                                    viewModel.state.value, viewModel.localCoreConnection.value, write
                                ) }
                            },
                            onRegenerate = regenerate?.let { scope -> { viewModel.regenerateLast(scope); Unit } }
                        )
                    }
                }
            }

            state.errorMessage?.takeIf { !state.incognito || privateChatVisible }?.let { message ->
                Surface(color = MaterialTheme.colorScheme.errorContainer, modifier = Modifier.fillMaxWidth()) {
                    Row(Modifier.padding(12.dp), verticalAlignment = Alignment.CenterVertically) {
                        Text(message, color = MaterialTheme.colorScheme.onErrorContainer, modifier = Modifier.weight(1f))
                        TextButton(onClick = viewModel::dismissError) { Text(stringResource(R.string.common_dismiss)) }
                    }
                }
            }

            attachmentError?.let { problem ->
                Text(problem, modifier = Modifier.padding(horizontal = 12.dp, vertical = 4.dp),
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
            }

            pendingImage?.let { image ->
                Row(Modifier.padding(horizontal = 12.dp, vertical = 4.dp), verticalAlignment = Alignment.CenterVertically) {
                    Text(stringResource(R.string.chat_attached, image.value.fileName), style = MaterialTheme.typography.labelMedium, modifier = Modifier.weight(1f))
                    TextButton(onClick = { pendingImage = null }) { Text(stringResource(R.string.common_remove)) }
                }
            }

            if (!state.incognito) {
                val historySelection = if (ordinaryChatVisible) viewModel.captureSavedMediaSelection(state, localCore) else null
                if (historySelection != null && state.mediaHistoryReferences.size > 1) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        TextButton(onClick = { viewModel.browseHistoryMedia(historySelection, -1) },
                            enabled = state.mediaHistoryIndex > 0) {
                            Text(stringResource(R.string.chat_media_history_newer))
                        }
                        Text(stringResource(R.string.chat_media_history_position,
                            state.mediaHistoryIndex + 1, state.mediaHistoryReferences.size))
                        TextButton(onClick = { viewModel.browseHistoryMedia(historySelection, 1) },
                            enabled = state.mediaHistoryIndex < state.mediaHistoryReferences.lastIndex) {
                            Text(stringResource(R.string.chat_media_history_older))
                        }
                    }
                }
                val savedMediaRetry = state.mediaHistoryRetry
                if (savedMediaRetry != null && viewModel.canRetrySavedMedia(savedMediaRetry)) {
                    TextButton(onClick = { viewModel.retrySavedMedia(savedMediaRetry) }) {
                        Text(stringResource(R.string.chat_media_history_retry))
                    }
                }
                visibleReceipt?.let { receipt ->
                    // A newly published receipt must not inherit preview consent
                    // even if an intermediate cleared state was not composed.
                    key(receiptVisit, receiptComposer, receiptClient) {
                        ChatMediaResultCard(receipt, state.mediaReceiptStale, receiptClient,
                            onRefresh = { mediaRefresh++ },
                            onDismiss = { viewModel.dismissMediaReceipt(receiptVisit, receiptComposer, receiptClient) })
                    }
                }
                TextButton(
                    onClick = {
                        val exact = ChatMediaDialogScope.capture(state, localCore)
                        if (exact?.isCurrent(viewModel.state.value, viewModel.localCoreConnection.value) == true &&
                            mediaDialog?.isCurrent(viewModel.state.value, viewModel.localCoreConnection.value) != true && viewModel.canCreateMedia()) {
                            viewModel.clearMediaError()
                            mediaDialog?.retire()
                            mediaDialog = exact
                        }
                    },
                    enabled = localCore != null && !state.gamingMode && !state.isStreaming &&
                        !state.voiceModeEnabled && !state.mediaSubmitting && !state.isMutatingHistory,
                    modifier = Modifier.padding(horizontal = 8.dp)
                ) { Text(stringResource(if (state.mediaSubmitting) R.string.jobs_submitting else R.string.chat_media_create)) }
                if (mediaDialog?.isCurrent(state, localCore) != true) state.mediaError?.let { problem ->
                    Text(problem, modifier = Modifier.padding(horizontal = 12.dp),
                        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                }
            }

            if (!composerIncognito || privateChatVisible) Composer(
                text = composerText,
                incognito = composerIncognito,
                onTextChange = { if (!composerIncognito || isPrivateComposerCurrent()) composerText = it },
                isStreaming = state.isStreaming,
                isMutatingHistory = state.isMutatingHistory,
                hasAttachment = pendingImage != null,
                voiceModeEnabled = state.voiceModeEnabled,
                voicePhase = state.voicePhase,
                onVoiceClick = ::toggleVoice,
                onAttachClick = {
                    val scope = viewModel.captureAttachmentPickerScope(attachmentPicker, state, localCore)
                    if (scope != null && attachmentPicker.start(scope)) {
                        try {
                            imagePicker.launch("image/*")
                        } catch (_: android.content.ActivityNotFoundException) {
                            attachmentPicker.discard(scope)
                            if (viewModel.ownsAttachmentPickerScope(scope))
                                attachmentError = context.getString(R.string.chat_attach_failed)
                        } catch (_: IllegalStateException) {
                            attachmentPicker.discard(scope)
                            if (viewModel.ownsAttachmentPickerScope(scope))
                                attachmentError = context.getString(R.string.chat_attach_failed)
                        }
                    }
                },
                onSend = send@{
                    if (composerIncognito && !isPrivateComposerCurrent()) return@send
                    val toSend = composerText
                    val image = pendingImage
                    val (skillId, stripped) = if (composerIncognito) null to toSend else viewModel.parseSlashCommand(toSend.trimStart())
                    val text = if (skillId != null) stripped else toSend
                    val accepted = if (image == null)
                        viewModel.sendMessage(text, oneShotSkillId = skillId,
                            expectedChatId = composerChatId, expectedIncognito = composerIncognito,
                            expectedSharedVisit = state.sharedRoutingVisit)
                    else viewModel.sendPickedAttachmentMessage(text, image, skillId)
                    if (accepted) {
                        composerText = ""
                        pendingImage = null
                        attachmentError = null
                    }
                },
                onStop = stopScope?.let { scope -> { viewModel.stopVisibleGeneration(scope) } }
            )
        }
    }

    val mediaScope = mediaDialog
    if (mediaScope != null && mediaScope.isCurrent(state, localCore)) {
        DisposableEffect(mediaScope) { onDispose { mediaScope.retire() } }
        val openingImage = remember(mediaScope) {
            pendingImage?.takeIf { viewModel.ownsAttachmentPickerScope(it.scope) }
        }
        CreateJobDialog(
            onDismiss = {
                if (mediaDialog === mediaScope && !viewModel.state.value.mediaSubmitting) {
                    mediaScope.retire()
                    mediaDialog = null
                }
            },
            onCreate = { type, prompt, sourceImage, options ->
                if (mediaDialog === mediaScope && (openingImage == null || viewModel.ownsAttachmentPickerScope(openingImage.scope))) {
                    viewModel.submitMedia(type, prompt, sourceImage, options, mediaScope, onAccepted = {
                        if (mediaDialog === mediaScope &&
                            mediaScope.isCurrent(viewModel.state.value, viewModel.localCoreConnection.value)) {
                            mediaScope.retire()
                            mediaDialog = null
                        }
                    })
                }
            },
            isSubmitting = state.mediaSubmitting,
            submissionError = state.mediaError,
            connectionKey = mediaScope,
            loadModels = { type -> viewModel.listMediaModels(type, mediaScope) },
            initialPrompt = composerText,
            initialImageBase64 = openingImage?.value?.base64Data,
            submissionHint = stringResource(R.string.chat_media_separate_job)
        )
    }

    if (showHistory && sharedRoutingScope != null) {
        HistorySheet(if (ordinaryChatVisible) state.conversations else emptyList(), { showHistory = false },
            { target -> viewModel.deleteConversation(target, sharedRoutingScope) },
            { target, title -> viewModel.renameConversation(target, title, sharedRoutingScope) }) { target ->
            viewModel.openConversation(target, sharedRoutingScope)
            showHistory = false
        }
    }
}

@Composable
private fun ModelSelectorRow(
    preference: ChatRoutingPreference,
    models: List<ManagedChatModelInfo>,
    onAuto: (String) -> Unit,
    onManual: (String) -> Unit
) {
    var expanded by remember { mutableStateOf(false) }
    var filter by remember { mutableStateOf("") }
    var sort by remember { mutableStateOf(MobileModelSort.Name) }
    val current = if (preference.mode == "manual") {
        val file = preference.manualModelFileName ?: stringResource(R.string.chat_model_missing)
        val alias = models.firstOrNull { it.fileName.equals(file, ignoreCase = true) }?.alias
        stringResource(R.string.chat_model_manual, alias?.takeIf { it.isNotBlank() } ?: file)
    } else {
        stringResource(R.string.chat_model_auto, when (preference.autoProfile) {
            "max_intelligence" -> stringResource(R.string.chat_auto_max)
            "responsive" -> stringResource(R.string.chat_auto_responsive)
            "custom" -> stringResource(R.string.chat_auto_custom)
            else -> stringResource(R.string.chat_auto_balanced)
        })
    }

    // One pure bounded policy for selection, search and order. No GPU load or
    // routing change occurs until the user taps an actual installed model.
    val modelPage = MobileModelBrowsePolicy.browse(
        models, filter, sort,
        preference.manualModelFileName.takeIf { preference.mode == "manual" })
    val visible = modelPage.visible
    val matchingCount = modelPage.totalMatches

    Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 2.dp)) {
        Box {
            TextButton(onClick = { filter = ""; expanded = true }) { Text(stringResource(R.string.chat_model_label, current)) }
            DropdownMenu(expanded = expanded, onDismissRequest = { expanded = false }) {
                listOf(
                    "balanced" to stringResource(R.string.chat_model_auto, stringResource(R.string.chat_auto_balanced)),
                    "max_intelligence" to stringResource(R.string.chat_model_auto, stringResource(R.string.chat_auto_max)),
                    "responsive" to stringResource(R.string.chat_model_auto, stringResource(R.string.chat_auto_responsive)),
                    "custom" to stringResource(R.string.chat_model_auto, stringResource(R.string.chat_auto_custom_pc))
                ).forEach { (profile, label) ->
                    DropdownMenuItem(text = { Text(label) }, onClick = {
                        onAuto(profile)
                        expanded = false
                    })
                }
                if (models.size > 10) {
                    OutlinedTextField(
                        value = filter,
                        onValueChange = { filter = it },
                        placeholder = { Text(stringResource(R.string.chat_search_models)) },
                        singleLine = true,
                        modifier = Modifier.width(280.dp).padding(horizontal = 8.dp)
                    )
                }
                if (models.size > 1) {
                    Row(
                        Modifier.padding(horizontal = 8.dp),
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        FilterChip(
                            selected = sort == MobileModelSort.Name,
                            onClick = { sort = MobileModelSort.Name },
                            label = { Text(stringResource(R.string.chat_sort_name)) }
                        )
                        FilterChip(
                            selected = sort == MobileModelSort.SmallestFile,
                            onClick = { sort = MobileModelSort.SmallestFile },
                            label = { Text(stringResource(R.string.chat_sort_small)) }
                        )
                        FilterChip(
                            selected = sort == MobileModelSort.MeasuredSpeed,
                            onClick = { sort = MobileModelSort.MeasuredSpeed },
                            label = { Text(stringResource(R.string.chat_sort_speed)) }
                        )
                    }
                }
                if (matchingCount == 0) {
                    DropdownMenuItem(
                        text = { Text(stringResource(R.string.chat_no_models_match)) },
                        onClick = {}, enabled = false
                    )
                }
                visible.forEach { model ->
                    val display = model.alias?.takeIf { it.isNotBlank() }?.let { "$it · ${model.fileName}" } ?: model.fileName
                    val size = model.sizeBytes.takeIf { it > 0 }?.let {
                        " · ${"%.1f".format(it / 1073741824.0)} GiB"
                    } ?: ""
                    val speed = model.lastBenchmarkTokensPerSecond?.takeIf { it.isFinite() && it > 0 }?.let {
                        " · " + androidx.compose.ui.platform.LocalContext.current.getString(R.string.chat_tok_s, "%.1f".format(it))
                    } ?: ""
                    DropdownMenuItem(text = { Text(stringResource(R.string.chat_model_manual, "$display$size$speed")) }, onClick = {
                        onManual(model.fileName)
                        expanded = false
                    })
                }
                if (matchingCount > visible.size) {
                    DropdownMenuItem(
                        text = { Text(stringResource(R.string.chat_showing_of, visible.size, matchingCount)) },
                        onClick = {}, enabled = false
                    )
                }
            }
        }
    }
}

@Composable
private fun LiveVoiceStatusBar(phase: LiveVoicePhase, transcript: String?, onInterrupt: () -> Unit, onStop: () -> Unit) {
    Surface(tonalElevation = 2.dp, modifier = Modifier.fillMaxWidth()) {
        Row(
            Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Icon(Icons.Default.Mic, contentDescription = null)
            Column(Modifier.weight(1f)) {
                Text(stringResource(R.string.chat_live_voice, voicePhaseLabel(phase)), style = MaterialTheme.typography.labelLarge)
                transcript?.takeIf { it.isNotBlank() }?.let {
                    Text(stringResource(R.string.chat_heard, it.take(90) + (if (it.length > 90) "…" else "")), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
            if (phase == LiveVoicePhase.Speaking) TextButton(onClick = onInterrupt) { Text(stringResource(R.string.chat_interrupt)) }
            TextButton(onClick = onStop) { Text(stringResource(R.string.common_stop)) }
        }
    }
}

@Composable
private fun voicePhaseLabel(phase: LiveVoicePhase): String = stringResource(when (phase) {
    LiveVoicePhase.Off -> R.string.chat_voice_off
    LiveVoicePhase.Checking -> R.string.chat_voice_checking
    LiveVoicePhase.Listening -> R.string.chat_voice_listening
    LiveVoicePhase.Transcribing -> R.string.chat_voice_transcribing
    LiveVoicePhase.Thinking -> R.string.chat_voice_thinking
    LiveVoicePhase.Speaking -> R.string.chat_voice_speaking
})

@Composable
private fun ProfileRow(current: String?, enabled: Boolean, onChange: (String) -> Unit) {
    Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 6.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        listOf("STANDARD", "UNCENSORED").forEach { option ->
            FilterChip(selected = current == option, enabled = enabled, onClick = { onChange(option) }, label = { Text(stringResource(if (option == "UNCENSORED") R.string.chat_profile_uncensored else R.string.chat_profile_standard)) })
        }
    }
}

@Composable
private fun ProjectSelectorRow(projects: List<ProjectDto>, selectedProjectId: String?, onSelect: (String?) -> Unit) {
    var expanded by remember { mutableStateOf(false) }
    val selected = projects.firstOrNull { it.id == selectedProjectId }
    val label = selected?.goal?.take(36) ?: stringResource(R.string.chat_project_none_short)
    Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 2.dp)) {
        Box {
            TextButton(onClick = { expanded = true }) { Text(stringResource(R.string.chat_project, label)) }
            DropdownMenu(expanded = expanded, onDismissRequest = { expanded = false }) {
                DropdownMenuItem(text = { Text(stringResource(R.string.chat_project_none)) }, onClick = { onSelect(null); expanded = false })
                projects.forEach { project ->
                    DropdownMenuItem(text = { Text(project.goal) }, onClick = { onSelect(project.id); expanded = false })
                }
            }
        }
    }
}

@Composable
private fun SkillSelectorRow(
    skills: List<com.parux.android.core.network.SkillManifest>,
    selectedLabel: String,
    onSelect: (String?, String) -> Unit
) {
    var expanded by remember { mutableStateOf(false) }
    Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 2.dp)) {
        Box {
            TextButton(onClick = { expanded = true }) { Text(stringResource(R.string.chat_skill, selectedLabel)) }
            DropdownMenu(expanded = expanded, onDismissRequest = { expanded = false }) {
                val autoLabel = stringResource(R.string.settings_auto)
                DropdownMenuItem(text = { Text(autoLabel) }, onClick = { onSelect(null, autoLabel); expanded = false })
                skills.sortedBy { it.displayName }.forEach { skill ->
                    DropdownMenuItem(text = { Text(skill.displayName) }, onClick = { onSelect(skill.id, skill.displayName); expanded = false })
                }
            }
        }
    }
}

@Composable
private fun GamingBanner(confirmed: Boolean) {
    Surface(color = MaterialTheme.colorScheme.tertiaryContainer, modifier = Modifier.fillMaxWidth()) {
        Column(Modifier.padding(12.dp)) {
            if (confirmed)
                Text(stringResource(R.string.settings_gaming_mode), style = MaterialTheme.typography.titleSmall)
            Text(stringResource(if (confirmed) R.string.chat_gaming_body else R.string.chatvm_core_status_unconfirmed),
                style = MaterialTheme.typography.bodySmall)
        }
    }
}

@Composable
private fun EmptyState(modifier: Modifier = Modifier, projectScoped: Boolean = false) {
    Column(modifier.fillMaxWidth().padding(32.dp), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center) {
        Text(stringResource(if (projectScoped) R.string.chat_empty_title_project else R.string.chat_empty_title), style = MaterialTheme.typography.titleMedium)
        Text(
            stringResource(if (projectScoped) R.string.chat_empty_body_project else R.string.chat_empty_body),
            style = MaterialTheme.typography.bodyMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
    }
}

@Composable
private fun MessageBubble(
    message: UiMessage,
    onCopy: (((String) -> Unit) -> Boolean)?,
    onRegenerate: (() -> Unit)? = null,
) {
    val isUser = message.role == "user"
    Row(Modifier.fillMaxWidth().padding(vertical = 4.dp), horizontalArrangement = if (isUser) Arrangement.End else Arrangement.Start) {
        Column(horizontalAlignment = if (isUser) Alignment.End else Alignment.Start) {
            if (message.switchedToUncensored) {
                Text(stringResource(R.string.chat_switched_uncensored), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.tertiary, modifier = Modifier.padding(bottom = 2.dp))
            }
            message.modelRouteLabel?.let {
                Text(stringResource(R.string.chat_model_prefix, it), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.primary, modifier = Modifier.padding(bottom = 2.dp))
            }
            // Above the bubble, not below it: the user should know the turn left their PC before
            // they read the answer, not after.
            message.cloudFallbackNotice?.let {
                Text(it, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.error, modifier = Modifier.padding(bottom = 2.dp))
            }
            Card(
                colors = androidx.compose.material3.CardDefaults.cardColors(
                    containerColor = when {
                        message.isError -> MaterialTheme.colorScheme.errorContainer
                        isUser -> MaterialTheme.colorScheme.primaryContainer
                        else -> MaterialTheme.colorScheme.surfaceVariant
                    }
                )
            ) {
                Box(Modifier.padding(12.dp)) {
                    if (message.content.isEmpty() && message.isStreaming) CircularProgressIndicator(Modifier.height(16.dp).width(16.dp), strokeWidth = 2.dp)
                    else MarkdownText(message.content)
                }
            }
            if (!isUser && !message.isStreaming && message.content.isNotBlank()) {
                Row {
                    if (onCopy != null) {
                        val clipboard = androidx.compose.ui.platform.LocalClipboardManager.current
                        var copied by remember(message.id) { mutableStateOf(false) }
                        TextButton(onClick = {
                            if (onCopy { text ->
                                clipboard.setText(androidx.compose.ui.text.AnnotatedString(text))
                            }) copied = true
                        }) { Text(stringResource(if (copied) R.string.chat_copied else R.string.common_copy),
                            style = MaterialTheme.typography.labelSmall) }
                    }
                    if (onRegenerate != null) TextButton(onClick = onRegenerate) {
                        Text(stringResource(R.string.chat_regenerate), style = MaterialTheme.typography.labelSmall)
                    }
                }
            }
            message.route?.let { Text(it, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            message.modelRouteReason?.takeIf { it.isNotBlank() }?.let {
                Text(stringResource(R.string.chat_why, it.take(180) + (if (it.length > 180) "…" else "")), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(top = 2.dp))
            }
            if (message.skillUsed != null || message.ragSources.isNotEmpty()) {
                val skillPart = message.skillUsed?.let { stringResource(R.string.chat_skill, it) }
                val sourcesPart = if (message.ragSources.isNotEmpty()) stringResource(R.string.chat_skill_sources, message.ragSources.joinToString(", ")) else null
                Text(listOfNotNull(skillPart, sourcesPart).joinToString("  ·  "), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(top = 2.dp))
            }
        }
    }
}

@Composable
private fun Composer(
    text: String,
    incognito: Boolean,
    onTextChange: (String) -> Unit,
    isStreaming: Boolean,
    isMutatingHistory: Boolean,
    hasAttachment: Boolean,
    voiceModeEnabled: Boolean,
    voicePhase: LiveVoicePhase,
    onVoiceClick: () -> Unit,
    onAttachClick: () -> Unit,
    onSend: () -> Unit,
    onStop: (() -> Unit)?
) {
    Row(Modifier.fillMaxWidth().padding(8.dp), verticalAlignment = Alignment.Bottom, horizontalArrangement = Arrangement.spacedBy(4.dp)) {
        if (!incognito) IconButton(onClick = onAttachClick) { Icon(Icons.Default.AttachFile, contentDescription = stringResource(R.string.chat_attach_image)) }
        if (!incognito) IconButton(onClick = onVoiceClick, enabled = !isMutatingHistory || voiceModeEnabled) {
            Icon(
                if (voiceModeEnabled && voicePhase != LiveVoicePhase.Speaking) Icons.Default.MicOff else Icons.Default.Mic,
                contentDescription = when {
                    !voiceModeEnabled -> stringResource(R.string.chat_voice_start)
                    voicePhase == LiveVoicePhase.Speaking -> stringResource(R.string.chat_voice_interrupt)
                    else -> stringResource(R.string.chat_voice_stop)
                }
            )
        }
        val field: @Composable (Modifier) -> Unit = { clipboardProtection ->
            OutlinedTextField(
                value = text,
                onValueChange = onTextChange,
                modifier = Modifier.weight(1f).then(clipboardProtection),
                placeholder = { Text(stringResource(if (voiceModeEnabled) R.string.chat_voice_active_hint else R.string.chat_message_hint)) },
                maxLines = 6
            )
        }
        // Scope both protections to the private field. IME privacy is a
        // request to the keyboard, not a guarantee about its own retention.
        if (incognito) PrivateComposerIme {
            PrivateComposerClipboard(field)
        } else field(Modifier)
        Spacer(Modifier.width(4.dp))
        if (isStreaming) IconButton(onClick = { onStop?.invoke() }, enabled = onStop != null) { Icon(Icons.Default.Stop, contentDescription = stringResource(R.string.common_stop)) }
        else IconButton(onClick = onSend, enabled = !isMutatingHistory && (text.isNotBlank() || hasAttachment)) { Icon(Icons.AutoMirrored.Filled.Send, contentDescription = stringResource(R.string.common_send)) }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun HistorySheet(
    conversations: List<RetainedHistoryRow>,
    onDismiss: () -> Unit,
    onDelete: (RetainedHistoryRow) -> Unit,
    onRename: (RetainedHistoryRow, String) -> Unit,
    onSelect: (RetainedHistoryRow) -> Unit
) {
    val sheetState = rememberModalBottomSheetState()
    var pendingDelete by remember { mutableStateOf<RetainedHistoryRow?>(null) }
    var pendingRename by remember { mutableStateOf<RetainedHistoryRow?>(null) }
    pendingRename?.takeIf { old -> conversations.any { it === old } }?.let { target ->
        var draft by remember(target) { mutableStateOf(target.title) }
        androidx.compose.material3.AlertDialog(
            onDismissRequest = { pendingRename = null },
            title = { Text(stringResource(R.string.chat_rename_title)) },
            text = { OutlinedTextField(value = draft, onValueChange = { draft = it }, singleLine = true, label = { Text(stringResource(R.string.chat_rename_hint)) }) },
            confirmButton = { TextButton(onClick = { onRename(target, draft); pendingRename = null }, enabled = draft.isNotBlank()) { Text(stringResource(R.string.common_save)) } },
            dismissButton = { TextButton(onClick = { pendingRename = null }) { Text(stringResource(R.string.common_cancel)) } }
        )
    }
    pendingDelete?.takeIf { old -> conversations.any { it === old } }?.let { target ->
        androidx.compose.material3.AlertDialog(
            onDismissRequest = { pendingDelete = null },
            title = { Text(stringResource(R.string.chat_delete_confirm_title)) },
            text = { Text(stringResource(R.string.chat_delete_confirm_body)) },
            confirmButton = { TextButton(onClick = { onDelete(target); pendingDelete = null }) { Text(stringResource(R.string.chat_delete)) } },
            dismissButton = { TextButton(onClick = { pendingDelete = null }) { Text(stringResource(R.string.common_cancel)) } }
        )
    }
    ModalBottomSheet(onDismissRequest = onDismiss, sheetState = sheetState) {
        Column(Modifier.padding(16.dp)) {
            Text(stringResource(R.string.chat_conversations), style = MaterialTheme.typography.titleMedium, modifier = Modifier.padding(bottom = 8.dp))
            if (conversations.isEmpty()) Text(stringResource(R.string.chat_no_conversations), color = MaterialTheme.colorScheme.onSurfaceVariant)
            LazyColumn {
                items(conversations, key = { it.id }) { conversation ->
                    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        Surface(onClick = { onSelect(conversation) }, modifier = Modifier.weight(1f)) {
                            Text(conversation.title, Modifier.padding(vertical = 12.dp))
                        }
                        IconButton(onClick = { pendingRename = conversation }) {
                            Icon(Icons.Default.Edit, contentDescription = stringResource(R.string.chat_rename))
                        }
                        IconButton(onClick = { pendingDelete = conversation }) {
                            Icon(Icons.Default.Delete, contentDescription = stringResource(R.string.chat_delete_conversation))
                        }
                    }
                }
            }
        }
    }
}

private const val MAX_CHAT_IMAGE_BYTES = 8 * 1024 * 1024

private fun uriToPendingImage(resolver: ContentResolver, uri: Uri): PendingImage? {
    return try {
    val mimeType = resolver.getType(uri) ?: return null
    if (!mimeType.startsWith("image/")) return null
    // Content providers may not supply a trustworthy length. Bound the
    // streamed bytes before base64 expansion to protect low-memory phones.
    val bytes = resolver.openInputStream(uri)?.use { input ->
        val output = ByteArrayOutputStream()
        val buffer = ByteArray(8192)
        var size = 0
        while (true) {
            val n = input.read(buffer)
            if (n < 0) break
            size += n
            if (size > MAX_CHAT_IMAGE_BYTES) return null
            output.write(buffer, 0, n)
        }
        output.toByteArray()
    } ?: return null
    if (bytes.isEmpty()) return null
    PendingImage(
        fileName = "attachment.${mimeType.substringAfterLast('/')}",
        mediaType = mimeType,
        base64Data = Base64.encodeToString(bytes, Base64.NO_WRAP)
    )
    } catch (_: Exception) {
        null
    }
}
