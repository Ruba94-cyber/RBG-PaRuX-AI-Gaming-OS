package com.parux.android.ui.tools

import android.content.ContentResolver
import android.content.Context
import android.net.Uri
import android.util.Base64
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.annotation.StringRes
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import com.parux.android.R
import com.parux.android.core.network.MobileRuntimeStatusDto
import androidx.compose.ui.unit.dp
import com.parux.android.core.network.MemoryEntryDto
import com.parux.android.core.network.RagSourceDto
import com.parux.android.core.network.SkillManifest
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/**
 * Mobile control plane for Core-owned capabilities. Workstation runtime installation, raw Windows
 * paths, manual model benchmarks, Training Lab job authoring and GUI input execution remain on the
 * paired Windows workstation. Android only requests/supervises durable Core-owned work.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ToolsScreen(viewModel: ToolsViewModel) {
    val state by viewModel.state.collectAsState()
    LaunchedEffect(Unit) { viewModel.refreshAll() }

    Scaffold(topBar = {
        Column {
            TopAppBar(title = { Text(stringResource(R.string.tab_tools)) })
            state.errorMessage?.let { message -> ToolsErrorBanner(message, viewModel::dismissError) }
        }
    }) { padding ->
        LazyColumn(Modifier.padding(padding).fillMaxSize(), contentPadding = PaddingValues(12.dp)) {
            item { RuntimeSection(state.runtime, state.runtimeLoading, state.runtimeNotice, viewModel::loadRuntime, viewModel::unloadRuntime, viewModel::refreshRuntime) }
            item { InternetSection(state.internetEnabled, viewModel::setInternet) }
            item { MemorySection(state.memory, viewModel::addMemory, viewModel::deleteMemory) }
            item {
                val displayedSourceEpoch = state.ragSourceEpoch
                RagSection(
                    sources = state.ragSources, uploading = state.documentUploading, notice = state.documentNotice,
                    index = state.documentIndex, checking = state.documentIndexChecking,
                    unconfirmed = state.documentIndexUnconfirmed, retryable = state.documentIndexRetryable,
                    pickerAvailable = state.documentPickerAvailable, beginPicker = viewModel::beginDocumentPicker,
                    ownsPicker = viewModel::ownsDocumentPicker, abandonPicker = viewModel::abandonDocumentPicker,
                    rejectPicker = viewModel::rejectDocumentPicker,
                    onReindex = { id -> viewModel.reindexRag(id, displayedSourceEpoch) },
                    onRemove = { id -> viewModel.removeRag(id, displayedSourceEpoch) },
                    onUpload = viewModel::uploadDocument, retryIndexStatus = viewModel::retryDocumentIndexStatus,
                )
            }
            item { SkillsSection(state.skills, viewModel::setSkillEnabled, viewModel::deleteSkill, viewModel::createSkill) }
            item {
                ResearchSection(
                    loading = state.researchLoading,
                    result = state.researchAnswer,
                    internetEnabled = state.internetEnabled,
                    onAsk = viewModel::runResearch
                )
            }
            item {
                PresentationSection(
                    loading = state.presentationLoading,
                    result = state.presentation,
                    onGenerate = viewModel::generatePresentation
                )
            }
            item {
                SpeechSection(
                    engineStatus = state.speechEngine,
                    ttsResult = state.ttsResult,
                    ttsAudioBase64 = state.ttsAudioBase64,
                    sttResult = state.sttResult,
                    sttLoading = state.sttLoading,
                    onSpeak = viewModel::speak,
                    onTranscribe = viewModel::transcribe
                )
            }
            item {
                ModelManagerSection(
                    budget = state.modelBudget,
                    results = state.modelResults,
                    loading = state.modelSearchLoading,
                    offer = state.modelOffer,
                    offerBusy = state.modelOfferBusy,
                    canCheckReceipt = state.modelCanCheckReceipt,
                    notice = state.modelNotice,
                    onSearch = viewModel::searchModels,
                    onReview = viewModel::reviewModelFile,
                    onApprove = viewModel::approveModelOffer,
                    onDismiss = viewModel::dismissModelOffer,
                    onCheck = viewModel::checkModelReceipt
                )
            }
            item { TrainingLabSection() }
            item { AvatarSection(status = state.avatarStatus, loading = state.avatarLoading, onGenerate = viewModel::generateAvatar) }
            item {
                ComputerUseSection(
                    running = state.computerUseRunning,
                    log = state.computerUseLog,
                    summary = state.computerUseSummary,
                    onRun = viewModel::runComputerUse,
                    onStop = viewModel::stopComputerUse
                )
            }
            item {
                ThreedSection(
                    engine = state.threedEngine,
                    generating = state.threedGenerating,
                    resultBase64 = state.threedResultBase64,
                    resultInfo = state.threedResultInfo,
                    onGenerate = viewModel::generateThreed
                )
            }
            item {
                AgentsSection(
                    tasks = state.agentTasks,
                    autopilotRun = state.autopilotRun,
                    autopilotStatusMessage = state.autopilotStatusMessage,
                    universalStop = viewModel.universalStop,
                    onRefreshTasks = viewModel::refreshAgentTasks,
                    onCancelTask = viewModel::cancelAgentTask,
                    onStartAutopilotRun = viewModel::startAutopilotRun,
                    onCheckAutopilotRun = viewModel::checkAutopilotRun,
                    onCancelAutopilotRun = viewModel::cancelAutopilotRun
                )
            }
            item {
                AutomationsSection(
                    automations = state.automations,
                    onRefresh = viewModel::refreshAutomations,
                    onSetEnabled = viewModel::setAutomationEnabled,
                    onDelete = viewModel::deleteAutomation
                )
            }
            item {
                ContextGraphSection(
                    entities = state.contextEntities,
                    neighborhood = state.contextNeighborhood,
                    onRefresh = viewModel::refreshContextEntities,
                    onViewNeighborhood = viewModel::viewContextNeighborhood
                )
            }
        }
    }
}

@Composable
private fun ToolsErrorBanner(message: String, onDismiss: () -> Unit) {
    Surface(color = MaterialTheme.colorScheme.errorContainer, modifier = Modifier.fillMaxWidth()) {
        Row(Modifier.padding(12.dp), verticalAlignment = Alignment.CenterVertically) {
            Text(
                message,
                color = MaterialTheme.colorScheme.onErrorContainer,
                modifier = Modifier.weight(1f).semantics { liveRegion = LiveRegionMode.Polite }
            )
            TextButton(onClick = onDismiss) { Text(stringResource(R.string.common_dismiss)) }
        }
    }
}

@Composable
private fun SectionCard(title: String, caption: String? = null, initiallyExpanded: Boolean = false, content: @Composable () -> Unit) {
    var expanded by remember { mutableStateOf(initiallyExpanded) }
    Card(Modifier.fillMaxWidth().padding(vertical = 6.dp)) {
        Column(Modifier.padding(16.dp)) {
            Row(
                Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(title, style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f).semantics { heading() })
                IconButton(onClick = { expanded = !expanded }) {
                    Icon(
                        if (expanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore,
                        contentDescription = stringResource(
                            if (expanded) R.string.tools_collapse_section else R.string.tools_expand_section, title
                        )
                    )
                }
            }
            caption?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            if (expanded) Column(Modifier.padding(top = 8.dp)) { content() }
        }
    }
}

@Composable
private fun ToolsNotice(@StringRes label: Int, isError: Boolean = false) {
    Text(
        stringResource(label),
        style = MaterialTheme.typography.bodySmall,
        color = if (isError) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
        modifier = Modifier.padding(top = 8.dp).semantics { liveRegion = LiveRegionMode.Polite }
    )
}

@Composable
private fun ToolsBusy(@StringRes label: Int) {
    Row(Modifier.padding(top = 8.dp), verticalAlignment = Alignment.CenterVertically) {
        CircularProgressIndicator(Modifier.size(20.dp))
        Text(
            stringResource(label), style = MaterialTheme.typography.bodySmall,
            modifier = Modifier.padding(start = 8.dp).semantics { liveRegion = LiveRegionMode.Polite }
        )
    }
}

@Composable
private fun InternetSection(enabled: Boolean, onToggle: (Boolean) -> Unit) {
    SectionCard(stringResource(R.string.tools_internet), stringResource(R.string.tools_internet_hint)) {
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
            Text(stringResource(if (enabled) R.string.tools_internet_on else R.string.settings_off))
            val label = stringResource(R.string.tools_internet_control)
            Switch(checked = enabled, onCheckedChange = onToggle,
                modifier = Modifier.semantics { contentDescription = label })
        }
    }
}

@Composable
private fun MemorySection(memory: List<MemoryEntryDto>, onAdd: (String) -> Unit, onDelete: (String) -> Unit) {
    var text by remember { mutableStateOf("") }
    SectionCard(stringResource(R.string.tools_memory), stringResource(R.string.tools_memory_caption, memory.size)) {
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
            OutlinedTextField(value = text, onValueChange = { text = it }, modifier = Modifier.weight(1f), placeholder = { Text(stringResource(R.string.tools_add_memory)) })
            TextButton(onClick = { onAdd(text); text = "" }, enabled = text.isNotBlank()) { Text(stringResource(R.string.common_add)) }
        }
        if (memory.isEmpty()) ToolsNotice(R.string.tools_memory_empty)
        memory.forEach { entry ->
            Row(Modifier.fillMaxWidth().padding(vertical = 4.dp), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                Text(entry.content, modifier = Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
                TextButton(onClick = { onDelete(entry.id) }) { Text(stringResource(R.string.chat_delete)) }
            }
        }
    }
}

@Composable
private fun RuntimeSection(
    runtime: MobileRuntimeStatusDto?,
    loading: Boolean,
    notice: UiNotice?,
    onLoad: () -> Unit,
    onUnload: () -> Unit,
    onRefresh: () -> Unit
) {
    SectionCard(stringResource(R.string.runtime_title), initiallyExpanded = true) {
        if (runtime == null) {
            if (loading) ToolsBusy(R.string.settings_checking)
            else ToolsNotice(R.string.tools_runtime_no_status)
        } else {
            val headline = when {
                runtime.gamingActive || runtime.textUnloadedForGaming -> R.string.runtime_gaming
                runtime.textLoaded -> R.string.runtime_loaded
                else -> R.string.runtime_not_loaded
            }
            Text(stringResource(headline), style = MaterialTheme.typography.bodyMedium)
            runtime.activeModelName?.takeIf { runtime.textLoaded }?.let {
                Text(stringResource(R.string.runtime_model, it), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            if (runtime.textLoaded && runtime.hasVision) {
                Text(stringResource(R.string.runtime_vision), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            runtime.vramFreeMib?.takeIf { runtime.gpuDetected }?.let {
                Text(stringResource(R.string.runtime_vram, it, runtime.vramTotalMib), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            runtime.ramAvailableBytes?.let {
                val gib = 1073741824.0
                Text(
                    stringResource(R.string.runtime_ram, "%.1f".format(it / gib), "%.1f".format(runtime.ramTotalBytes / gib)),
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        }
        notice?.let { Text(stringResource(it.res), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error, modifier = Modifier.padding(top = 4.dp)) }
        Row(Modifier.padding(top = 4.dp)) {
            Button(onClick = onLoad, enabled = !loading && runtime?.gamingActive != true) {
                Text(stringResource(if (loading) R.string.runtime_loading else R.string.runtime_load))
            }
            TextButton(onClick = onUnload, enabled = !loading && runtime?.textLoaded == true && runtime.gamingActive != true, modifier = Modifier.padding(start = 8.dp)) {
                Text(stringResource(R.string.runtime_unload))
            }
            TextButton(onClick = onRefresh) { Text(stringResource(R.string.runtime_refresh)) }
        }
    }
}

/** Reads content on the IO dispatcher; picker errors are not sent as empty uploads. */
private fun readPickedDocument(
    resolver: ContentResolver,
    uri: Uri,
    ensureActive: () -> Unit,
): Pair<String, PickedDocumentBytes> = try {
    ensureActive()
    val name = resolver.query(uri, arrayOf(android.provider.OpenableColumns.DISPLAY_NAME), null, null, null)?.use { c ->
        if (c.moveToFirst()) c.getString(0) else null
    } ?: uri.lastPathSegment ?: "document"
    name to readBoundedPickedDocument({ resolver.openInputStream(uri) }, ensureActive = ensureActive)
} catch (cancel: CancellationException) {
    throw cancel
} catch (_: Exception) {
    "document" to PickedDocumentBytes.Failure.Unreadable
}

@Composable
private fun IndexProgressBlock(index: com.parux.android.core.network.MobileIndexStatusDto) {
    Column(Modifier.fillMaxWidth().padding(top = 8.dp)) {
        when (index.state) {
            "done" -> Text(stringResource(R.string.docs_inbox_index_done, index.chunks), style = MaterialTheme.typography.bodySmall)
            "failed" -> Text(stringResource(R.string.docs_inbox_index_failed), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
            "cancelled" -> Text(stringResource(R.string.docs_inbox_index_cancelled), style = MaterialTheme.typography.bodySmall)
            "paused", "deferred" -> Text(stringResource(R.string.docs_inbox_index_paused), style = MaterialTheme.typography.bodySmall)
            "running" -> {
                Text(stringResource(R.string.docs_inbox_index_running), style = MaterialTheme.typography.bodySmall)
                val pages = index.totalPages
                val page = index.currentPage
                if (pages != null && pages > 0 && page != null) {
                    LinearProgressIndicator(progress = { (page.toFloat() / pages).coerceIn(0f, 1f) }, modifier = Modifier.fillMaxWidth().padding(top = 4.dp))
                    Text(stringResource(R.string.docs_index_pages, page, pages), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                } else {
                    LinearProgressIndicator(modifier = Modifier.fillMaxWidth().padding(top = 4.dp))
                }
            }
        }
    }
}

@Composable
private fun RagSection(
    sources: List<RagSourceDto>,
    uploading: Boolean,
    notice: UiNotice?,
    index: com.parux.android.core.network.MobileIndexStatusDto?,
    checking: Boolean, unconfirmed: Boolean, retryable: Boolean, pickerAvailable: Boolean,
    beginPicker: () -> DocumentChoice?,
    ownsPicker: (DocumentChoice) -> Boolean,
    abandonPicker: (DocumentChoice) -> Unit,
    rejectPicker: (DocumentChoice, PickedDocumentBytes.Failure) -> Unit,
    onReindex: (String) -> Unit,
    onRemove: (String) -> Unit,
    onUpload: (DocumentChoice, String, ByteArray) -> Unit,
    retryIndexStatus: () -> Unit,
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var pending by remember { mutableStateOf<DocumentChoice?>(null) }
    var reading by remember { mutableStateOf(false) }
    DisposableEffect(Unit) {
        onDispose { pending?.let(abandonPicker) }
    }
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri: Uri? ->
        val choice = pending ?: return@rememberLauncherForActivityResult
        if (uri == null || !ownsPicker(choice)) {
            pending = null
            abandonPicker(choice)
            return@rememberLauncherForActivityResult
        }
        reading = true
        scope.launch {
            var handedOff = false
            try {
                val (name, read) = withContext(Dispatchers.IO) {
                    val readContext = currentCoroutineContext()
                    readPickedDocument(context.contentResolver, uri) { readContext.ensureActive() }
                }
                if (ownsPicker(choice)) when (read) {
                    is PickedDocumentBytes.Ready -> {
                        onUpload(choice, name, read.bytes)
                        handedOff = true
                    }
                    is PickedDocumentBytes.Failure -> rejectPicker(choice, read)
                }
            } finally {
                if (!handedOff) abandonPicker(choice)
                reading = false
                if (pending === choice) pending = null
            }
        }
    }
    SectionCard(stringResource(R.string.docs_title), stringResource(R.string.docs_hint)) {
        Button(onClick = {
            beginPicker()?.let { choice ->
                pending = choice
                try { picker.launch(arrayOf("*/*")) }
                catch (cancel: CancellationException) {
                    pending = null
                    abandonPicker(choice)
                    throw cancel
                } catch (_: Exception) {
                    pending = null
                    rejectPicker(choice, PickedDocumentBytes.Failure.Unreadable)
                }
            }
        }, enabled = pickerAvailable && !uploading && !reading && pending == null) {
            val label = when {
                uploading -> R.string.docs_adding
                reading -> R.string.docs_reading
                else -> R.string.docs_add
            }
            Text(stringResource(label))
        }
        if (!pickerAvailable) Text(stringResource(R.string.docs_pair_to_add), style = MaterialTheme.typography.bodySmall)
        notice?.let {
            val text = if (it.arg != null) stringResource(it.res, it.arg) else stringResource(it.res)
            Text(text, style = MaterialTheme.typography.bodySmall, modifier = Modifier.padding(top = 4.dp).semantics { liveRegion = LiveRegionMode.Polite })
        }
        if (unconfirmed) {
            Text(stringResource(R.string.docs_index_unconfirmed), style = MaterialTheme.typography.bodySmall,
                modifier = Modifier.semantics { liveRegion = LiveRegionMode.Polite })
            if (retryable) TextButton(onClick = retryIndexStatus) { Text(stringResource(R.string.docs_index_retry)) }
        } else if (checking) ToolsBusy(R.string.docs_index_checking)
        else if (index != null) IndexProgressBlock(index)
        if (sources.isEmpty()) Text(stringResource(R.string.docs_none), style = MaterialTheme.typography.bodySmall, modifier = Modifier.padding(top = 4.dp))
        sources.forEach { source ->
            Column(Modifier.fillMaxWidth().padding(vertical = 6.dp)) {
                Text(source.folderPath.trimEnd('\\', '/').substringAfterLast('\\').substringAfterLast('/'), style = MaterialTheme.typography.bodyMedium)
                Text(stringResource(R.string.docs_counts, source.documentCount, source.chunkCount), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                Row {
                    TextButton(onClick = { onReindex(source.id) }) { Text(stringResource(R.string.docs_reindex)) }
                    TextButton(onClick = { onRemove(source.id) }) { Text(stringResource(R.string.common_remove)) }
                }
            }
        }
    }
}

@Composable
private fun SkillsSection(
    skills: List<SkillManifest>,
    onSetEnabled: (String, Boolean) -> Unit,
    onDelete: (String) -> Unit,
    onCreate: (String, String, String, String, Boolean) -> Unit
) {
    var showCreate by remember { mutableStateOf(false) }
    SectionCard(stringResource(R.string.tools_skills), stringResource(R.string.tools_skills_caption, skills.size)) {
        TextButton(onClick = { showCreate = !showCreate }) { Text(if (showCreate) stringResource(R.string.common_cancel) else stringResource(R.string.tools_skill_new)) }
        if (showCreate) {
            var name by remember { mutableStateOf("") }
            var description by remember { mutableStateOf("") }
            var slash by remember { mutableStateOf("") }
            var internetRequired by remember { mutableStateOf(false) }
            OutlinedTextField(value = name, onValueChange = { name = it }, label = { Text(stringResource(R.string.tools_display_name)) }, modifier = Modifier.fillMaxWidth())
            OutlinedTextField(value = description, onValueChange = { description = it }, label = { Text(stringResource(R.string.tools_description)) }, modifier = Modifier.fillMaxWidth())
            OutlinedTextField(value = slash, onValueChange = { slash = it }, label = { Text(stringResource(R.string.tools_slash)) }, modifier = Modifier.fillMaxWidth())
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                Text(stringResource(R.string.tools_requires_internet))
                val label = stringResource(R.string.tools_requires_internet)
                Switch(checked = internetRequired, onCheckedChange = { internetRequired = it },
                    modifier = Modifier.semantics { contentDescription = label })
            }
            Text(stringResource(R.string.tools_skill_privileged_note), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Button(onClick = {
                onCreate(name, description, slash, "MAIN_LLM", internetRequired)
                showCreate = false; name = ""; description = ""; slash = ""; internetRequired = false
            }, enabled = name.isNotBlank()) { Text(stringResource(R.string.common_create)) }
        }
        if (skills.isEmpty()) ToolsNotice(R.string.tools_skills_empty)
        skills.sortedBy { it.displayName }.forEach { skill ->
            var expanded by remember(skill.id) { mutableStateOf(false) }
            Column(Modifier.fillMaxWidth().padding(vertical = 6.dp)) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                    Column(Modifier.weight(1f).padding(end = 8.dp)) {
                        Text(skill.displayName + if (skill.slashCommand.isNotEmpty()) "  ${skill.slashCommand}" else "", style = MaterialTheme.typography.bodyMedium)
                        Text(skill.description, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    val label = stringResource(R.string.tools_skill_toggle, skill.displayName)
                    Switch(checked = skill.enabled, onCheckedChange = { onSetEnabled(skill.id, it) },
                        modifier = Modifier.semantics { contentDescription = label })
                }
                Row {
                    TextButton(onClick = { expanded = !expanded }) { Text(if (expanded) stringResource(R.string.tools_hide) else stringResource(R.string.tools_details)) }
                    if (skill.source == "user" || skill.source == "imported") TextButton(onClick = { onDelete(skill.id) }) { Text(stringResource(R.string.chat_delete)) }
                }
                if (expanded) {
                    Column {
                        Text(stringResource(R.string.tools_skill_source, skill.source) + if (skill.license.isNotEmpty()) " · ${skill.license}" else "", style = MaterialTheme.typography.bodySmall)
                        Text(stringResource(R.string.tools_skill_platforms, skill.platforms.joinToString(", ")), style = MaterialTheme.typography.bodySmall)
                        Text(stringResource(R.string.tools_skill_role, skill.preferredModelRole), style = MaterialTheme.typography.bodySmall)
                        Text(stringResource(R.string.tools_skill_tools, if (skill.allowedTools.isEmpty()) stringResource(R.string.common_none) else skill.allowedTools.joinToString(", ")), style = MaterialTheme.typography.bodySmall)
                        Text(stringResource(R.string.tools_skill_policies, skill.internetPolicy, skill.memoryPolicy, skill.ragPolicy), style = MaterialTheme.typography.bodySmall)
                        Text(
                            stringResource(R.string.tools_skill_permissions, skill.permissions.readFiles, skill.permissions.writeFiles, skill.permissions.shell, skill.permissions.computerUse),
                            style = MaterialTheme.typography.bodySmall
                        )
                        if (skill.workflow.isNotEmpty()) Text(stringResource(R.string.tools_skill_workflow, skill.workflow.joinToString(" → ")), style = MaterialTheme.typography.bodySmall)
                    }
                }
            }
        }
    }
}

// Labels follow the phone locale; wire IDs remain exactly what the paired Core expects.
internal enum class ToolsResearchMode(val wireId: String, @StringRes val label: Int) {
    Fast("fast", R.string.tools_research_fast),
    Balanced("balanced", R.string.tools_research_balanced),
    Deep("deep", R.string.tools_research_deep),
}

internal enum class ToolsAutopilotMode(val wireId: String, @StringRes val label: Int) {
    Supervised("supervised", R.string.tools_autopilot_supervised),
    Balanced("balanced", R.string.tools_autopilot_balanced),
    Autonomous("autonomous", R.string.tools_autopilot_autonomous),
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun ResearchSection(loading: Boolean, result: com.parux.android.core.network.ResearchResult?, internetEnabled: Boolean, onAsk: (String, String) -> Unit) {
    var question by remember { mutableStateOf("") }
    var mode by remember { mutableStateOf(ToolsResearchMode.Balanced) }
    var modeMenu by remember { mutableStateOf(false) }
    SectionCard(stringResource(R.string.tools_research), stringResource(R.string.tools_research_caption) + if (!internetEnabled) stringResource(R.string.tools_research_enable) else "") {
        Row(verticalAlignment = Alignment.CenterVertically) {
            TextButton(onClick = { modeMenu = true }) { Text(stringResource(R.string.tools_mode, stringResource(mode.label))) }
            DropdownMenu(expanded = modeMenu, onDismissRequest = { modeMenu = false }) {
                ToolsResearchMode.entries.forEach { choice ->
                    DropdownMenuItem(text = { Text(stringResource(choice.label)) }, onClick = { mode = choice; modeMenu = false })
                }
            }
        }
        OutlinedTextField(value = question, onValueChange = { question = it }, modifier = Modifier.fillMaxWidth(), placeholder = { Text(stringResource(R.string.tools_ask_hint)) })
        Button(onClick = { onAsk(question, mode.wireId) }, enabled = internetEnabled && question.isNotBlank() && !loading) { Text(stringResource(R.string.tools_ask)) }
        if (loading) ToolsBusy(R.string.tools_research_busy)
        result?.let { r ->
            Text(r.answer, Modifier.padding(top = 8.dp), style = MaterialTheme.typography.bodyMedium)
            r.sources.forEach { source -> Text("• ${source.title} (${source.domain})", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.primary) }
        }
    }
}

@Composable
private fun PresentationSection(loading: Boolean, result: com.parux.android.core.network.PresentationResponse?, onGenerate: (String, Int) -> Unit) {
    var topic by remember { mutableStateOf("") }
    var slideCount by remember { mutableStateOf("6") }
    SectionCard(stringResource(R.string.tools_presentations), stringResource(R.string.tools_presentations_caption)) {
        OutlinedTextField(value = topic, onValueChange = { topic = it }, modifier = Modifier.fillMaxWidth(), placeholder = { Text(stringResource(R.string.tools_topic)) })
        OutlinedTextField(value = slideCount, onValueChange = { slideCount = it.filter(Char::isDigit) }, label = { Text(stringResource(R.string.tools_slides)) })
        Button(onClick = { onGenerate(topic, slideCount.toIntOrNull() ?: 6) }, enabled = topic.isNotBlank() && !loading) { Text(stringResource(R.string.jobs_generate)) }
        if (loading) ToolsBusy(R.string.tools_presentation_busy)
        result?.let { r ->
            Text(stringResource(R.string.tools_pres_result, r.fileName, r.slides.size), Modifier.padding(top = 8.dp), style = MaterialTheme.typography.bodySmall)
            r.slides.forEach { slide ->
                Text(slide.title, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.padding(top = 4.dp))
                slide.bullets.forEach { Text("• $it", style = MaterialTheme.typography.bodySmall) }
            }
        }
    }
}

@Composable
private fun SpeechSection(
    engineStatus: com.parux.android.core.network.SpeechEngineStatus,
    ttsResult: String?,
    ttsAudioBase64: String?,
    sttResult: String?,
    sttLoading: Boolean,
    onSpeak: (String) -> Unit,
    onTranscribe: (String, String) -> Unit
) {
    var text by remember { mutableStateOf("") }
    val context = LocalContext.current
    var audioPickFailed by remember { mutableStateOf(false) }
    val audioPicker = rememberLauncherForActivityResult(ActivityResultContracts.GetContent()) { uri: Uri? ->
        if (uri != null) {
            val audio = uriToBase64(context.contentResolver, uri)
            audioPickFailed = audio == null
            audio?.let { (base64, name) -> onTranscribe(base64, name) }
        }
    }
    LaunchedEffect(ttsAudioBase64) {
        val base64 = ttsAudioBase64 ?: return@LaunchedEffect
        try {
            val bytes = Base64.decode(base64, Base64.NO_WRAP)
            val file = java.io.File.createTempFile("parux-tts-", ".wav", context.cacheDir)
            file.writeBytes(bytes)
            android.media.MediaPlayer().apply {
                setDataSource(file.absolutePath)
                setOnCompletionListener { release(); file.delete() }
                prepare()
                start()
            }
        } catch (_: Exception) { }
    }
    SectionCard(stringResource(R.string.tools_speech), stringResource(R.string.tools_speech_caption, stringResource(if (engineStatus.sttInstalled) R.string.tools_installed else R.string.tools_not_installed), stringResource(if (engineStatus.ttsInstalled) R.string.tools_installed else R.string.tools_not_installed))) {
        Text(stringResource(R.string.tools_tts), style = MaterialTheme.typography.titleSmall)
        OutlinedTextField(value = text, onValueChange = { text = it }, modifier = Modifier.fillMaxWidth(), placeholder = { Text(stringResource(R.string.tools_tts_hint)) })
        Button(onClick = { onSpeak(text) }, enabled = text.isNotBlank()) { Text(stringResource(R.string.tools_speak)) }
        ttsResult?.let { Text(it, style = MaterialTheme.typography.bodySmall) }

        Text(stringResource(R.string.tools_stt), style = MaterialTheme.typography.titleSmall, modifier = Modifier.padding(top = 12.dp))
        Button(onClick = { audioPicker.launch("audio/*") }, enabled = !sttLoading) { Text(stringResource(R.string.tools_stt_pick)) }
        if (sttLoading) ToolsBusy(R.string.tools_transcription_busy)
        if (audioPickFailed) ToolsNotice(R.string.tools_audio_file_unreadable, isError = true)
        sttResult?.let { Text(it, Modifier.padding(top = 8.dp), style = MaterialTheme.typography.bodyMedium) }
    }
}

@Composable
private fun ModelManagerSection(
    budget: com.parux.android.core.network.AiStorageBudgetStatus?,
    results: List<com.parux.android.core.network.ModelSearchResult>,
    loading: Boolean,
    offer: PairedGgufReviewedOffer?,
    offerBusy: Boolean,
    canCheckReceipt: Boolean,
    notice: UiNotice?,
    onSearch: (String) -> Unit,
    onReview: (com.parux.android.core.network.ModelSearchResult, com.parux.android.core.network.ModelFileOption) -> Unit,
    onApprove: (PairedGgufReviewedOffer) -> Unit,
    onDismiss: (PairedGgufReviewedOffer) -> Unit,
    onCheck: () -> Unit
) {
    var query by remember { mutableStateOf("") }
    SectionCard(stringResource(R.string.tools_models), budget?.let { stringResource(R.string.tools_models_downloaded, formatBytes(it.usedBytes), formatBytes(it.limitBytes)) } ?: stringResource(R.string.tools_models_caption)) {
        Text(stringResource(R.string.tools_models_note), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Row(verticalAlignment = Alignment.CenterVertically) {
            OutlinedTextField(value = query, onValueChange = { query = it }, modifier = Modifier.weight(1f), placeholder = { Text(stringResource(R.string.tools_models_search)) })
            TextButton(onClick = { onSearch(query) }, enabled = query.isNotBlank() && !loading && !offerBusy && !canCheckReceipt) { Text(stringResource(R.string.common_search)) }
        }
        if (loading) ToolsBusy(R.string.tools_model_search_busy)
        if (!loading && results.isEmpty()) ToolsNotice(R.string.tools_model_results_empty)
        notice?.let { ToolsNotice(it.res) }
        if (offerBusy) ToolsBusy(R.string.tools_model_review_busy)
        if (canCheckReceipt) TextButton(onClick = onCheck) { Text(stringResource(R.string.tools_model_check_receipt)) }
        results.forEach { repo ->
            Text(repo.repoId, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.padding(top = 8.dp))
            repo.ggufFiles.take(30).forEach { file ->
                val candidate = PairedGgufCandidate.from(repo, file)
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                    Text(if (candidate != null) candidate.repositoryPath else file.fileName,
                        style = MaterialTheme.typography.bodySmall, modifier = Modifier.weight(1f))
                    if (candidate == null) {
                        Text(stringResource(R.string.tools_model_file_not_pinned), style = MaterialTheme.typography.bodySmall)
                    } else {
                        TextButton(onClick = { onReview(repo, file) },
                            enabled = !offerBusy && !loading && !canCheckReceipt && offer == null) {
                            Text(stringResource(R.string.tools_model_review_button))
                        }
                    }
                }
            }
        }
        if (offer != null) {
            androidx.compose.material3.AlertDialog(
                onDismissRequest = { onDismiss(offer) },
                title = { Text(stringResource(R.string.tools_model_review_title)) },
                text = {
                    val pin = offer.details.selection
                    Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Text(stringResource(R.string.tools_model_review_exact))
                        Text(stringResource(R.string.tools_model_review_repo, pin.repoId))
                        Text(stringResource(R.string.tools_model_review_revision, pin.revision))
                        Text(stringResource(R.string.tools_model_review_path, pin.repositoryPath))
                        Text(stringResource(R.string.tools_model_review_size, pin.sizeBytes.toString()))
                        Text(stringResource(R.string.tools_model_review_sha, pin.sha256))
                        Text(stringResource(R.string.tools_model_review_license, pin.publisherLicense))
                        Text(stringResource(R.string.tools_model_review_expiry, offer.details.expiresUtc))
                    }
                },
                confirmButton = {
                    TextButton(onClick = { onApprove(offer) }) { Text(stringResource(R.string.tools_model_approve_offer)) }
                },
                dismissButton = {
                    TextButton(onClick = { onDismiss(offer) }) { Text(stringResource(R.string.common_cancel)) }
                }
            )
        }
    }
}

@Composable
private fun TrainingLabSection() {
    SectionCard(
        stringResource(R.string.tools_training),
        stringResource(R.string.tools_training_caption)
    ) {
        Text(
            stringResource(R.string.tools_training_body),
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )
    }
}

@Composable
private fun AvatarSection(status: com.parux.android.core.network.AvatarProviderStatus, loading: Boolean, onGenerate: (String) -> Unit) {
    var text by remember { mutableStateOf("") }
    SectionCard(
        stringResource(R.string.tools_avatar),
        if (status.configured && status.reachable) stringResource(R.string.tools_avatar_ok, status.providerName ?: "")
        else if (status.configured) stringResource(R.string.tools_avatar_down, status.providerName ?: "")
        else stringResource(R.string.tools_avatar_none)
    ) {
        OutlinedTextField(value = text, onValueChange = { text = it }, modifier = Modifier.fillMaxWidth(), placeholder = { Text(stringResource(R.string.tools_avatar_hint)) }, enabled = status.configured)
        Button(onClick = { onGenerate(text) }, enabled = status.configured && text.isNotBlank() && !loading) { Text(stringResource(R.string.jobs_generate)) }
        if (loading) ToolsBusy(R.string.tools_avatar_busy)
    }
}

@Composable
private fun ComputerUseSection(
    running: Boolean,
    log: List<String>,
    summary: String?,
    onRun: (String) -> Unit,
    onStop: () -> Unit
) {
    var goal by remember { mutableStateOf("") }
    SectionCard(
        stringResource(R.string.tools_cu),
        stringResource(R.string.tools_cu_caption)
    ) {
        OutlinedTextField(
            value = goal,
            onValueChange = { goal = it },
            modifier = Modifier.fillMaxWidth(),
            placeholder = { Text(stringResource(R.string.tools_cu_hint)) },
            enabled = !running
        )
        Row(Modifier.padding(top = 8.dp)) {
            if (running) Button(onClick = onStop) { Text(stringResource(R.string.tools_cancel_task)) }
            else Button(onClick = { onRun(goal) }, enabled = goal.isNotBlank()) { Text(stringResource(R.string.tools_request_pc)) }
        }
        if (running) ToolsBusy(R.string.tools_cu_running)
        summary?.let {
            Text(it, modifier = Modifier.padding(top = 8.dp), style = MaterialTheme.typography.bodyMedium)
        }
        log.takeLast(6).forEach { line ->
            Text("• $line", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

@Composable
private fun ThreedSection(
    engine: com.parux.android.core.network.ThreedEngineStatus,
    generating: Boolean,
    resultBase64: String?,
    resultInfo: String?,
    onGenerate: (String, String) -> Unit
) {
    val context = LocalContext.current
    var fileNotice by remember { mutableStateOf<Int?>(null) }
    val imagePicker = rememberLauncherForActivityResult(ActivityResultContracts.GetContent()) { uri: Uri? ->
        if (uri != null) {
            val image = uriToBase64(context.contentResolver, uri)
            fileNotice = if (image == null) R.string.tools_image_file_unreadable else null
            image?.let { (base64, _) -> onGenerate(base64, "source.png") }
        }
    }
    val saveModel = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("model/gltf-binary")) { uri: Uri? ->
        if (uri != null && resultBase64 != null) fileNotice =
            if (saveGlb(context, uri, resultBase64)) R.string.tools_3d_saved else R.string.tools_3d_save_failed_safe
    }
    SectionCard(
        stringResource(R.string.tools_3d),
        (if (engine.installed) stringResource(R.string.tools_3d_engine_ok) + (engine.torchVersion?.let { stringResource(R.string.tools_3d_torch, it) } ?: "")
        else engine.lastError?.let { stringResource(R.string.tools_3d_engine_err, it) } ?: stringResource(R.string.tools_3d_engine_missing)) +
            "\n" + stringResource(R.string.tools_3d_desktop_only)
    ) {
        if (!engine.installed) {
            Text(stringResource(R.string.tools_3d_install), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        } else {
            Button(onClick = { imagePicker.launch("image/*") }, enabled = !generating) { Text(stringResource(R.string.tools_3d_pick)) }
            if (generating) ToolsBusy(R.string.tools_3d_busy)
            fileNotice?.let { ToolsNotice(it, isError = it != R.string.tools_3d_saved) }
            resultInfo?.let { Text(it, Modifier.padding(top = 8.dp), style = MaterialTheme.typography.bodySmall) }
            resultBase64?.let {
                Text(stringResource(R.string.tools_3d_done), Modifier.padding(top = 8.dp), style = MaterialTheme.typography.bodySmall)
                Button(
                    onClick = { saveModel.launch("parux-model-${System.currentTimeMillis()}.glb") },
                    modifier = Modifier.padding(top = 8.dp)
                ) { Text(stringResource(R.string.tools_3d_save)) }
            }
        }
    }
}

@Composable
private fun AgentsSection(
    tasks: List<com.parux.android.core.network.AgentTaskDto>,
    autopilotRun: com.parux.android.core.network.AutopilotRunDto?,
    autopilotStatusMessage: String?,
    universalStop: UniversalStopController,
    onRefreshTasks: () -> Unit,
    onCancelTask: (String) -> Unit,
    onStartAutopilotRun: (String, String) -> Unit,
    onCheckAutopilotRun: (String) -> Unit,
    onCancelAutopilotRun: (String) -> Unit
) {
    var autopilotGoal by remember { mutableStateOf("") }
    var permissionMode by remember { mutableStateOf(ToolsAutopilotMode.Supervised) }
    var runIdInput by remember { mutableStateOf("") }
    var modeMenuExpanded by remember { mutableStateOf(false) }
    LaunchedEffect(Unit) { onRefreshTasks() }

    SectionCard(
        stringResource(R.string.tools_agents),
        stringResource(R.string.tools_agents_caption)
    ) {
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
            Text(stringResource(R.string.tools_tasks_count, tasks.size), style = MaterialTheme.typography.bodyMedium)
            TextButton(onClick = onRefreshTasks) { Text(stringResource(R.string.common_refresh)) }
        }
        if (tasks.isEmpty()) ToolsNotice(R.string.tools_tasks_empty)
        tasks.take(8).forEach { task ->
            Row(Modifier.fillMaxWidth().padding(vertical = 4.dp), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(task.goal, style = MaterialTheme.typography.bodySmall, maxLines = 2)
                    Text((task.role ?: stringResource(R.string.tools_no_role)) + " · " + task.status, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                if (task.status !in listOf("completed", "failed", "cancelled")) TextButton(onClick = { onCancelTask(task.id) }) { Text(stringResource(R.string.common_cancel)) }
            }
        }

        Text(stringResource(R.string.tools_autopilot), style = MaterialTheme.typography.titleSmall, modifier = Modifier.padding(top = 12.dp))
        OutlinedTextField(value = autopilotGoal, onValueChange = { autopilotGoal = it }, modifier = Modifier.fillMaxWidth(), placeholder = { Text(stringResource(R.string.tools_autopilot_goal)) })
        Row(Modifier.padding(top = 4.dp), verticalAlignment = Alignment.CenterVertically) {
            Box {
                TextButton(onClick = { modeMenuExpanded = true }) { Text(stringResource(R.string.tools_mode, stringResource(permissionMode.label))) }
                DropdownMenu(expanded = modeMenuExpanded, onDismissRequest = { modeMenuExpanded = false }) {
                    ToolsAutopilotMode.entries.forEach { choice ->
                        DropdownMenuItem(text = { Text(stringResource(choice.label)) }, onClick = { permissionMode = choice; modeMenuExpanded = false })
                    }
                }
            }
            Button(onClick = { onStartAutopilotRun(autopilotGoal, permissionMode.wireId) }, enabled = autopilotGoal.isNotBlank(), modifier = Modifier.padding(start = 8.dp)) { Text(stringResource(R.string.tools_start_run)) }
        }
        OutlinedTextField(value = runIdInput, onValueChange = { runIdInput = it }, modifier = Modifier.fillMaxWidth().padding(top = 8.dp), placeholder = { Text(stringResource(R.string.tools_run_id)) })
        Row(Modifier.padding(top = 4.dp)) {
            TextButton(onClick = { onCheckAutopilotRun(runIdInput) }, enabled = runIdInput.isNotBlank()) { Text(stringResource(R.string.tools_check_status)) }
            // A held run is approved on the PaRuX desktop; the phone can only cancel the run it started.
            TextButton(
                onClick = { onCancelAutopilotRun(runIdInput) },
                enabled = runIdInput.isNotBlank() && autopilotRun?.id == runIdInput && AutopilotRunText.canCancel(autopilotRun)
            ) { Text(stringResource(R.string.tools_cancel_run)) }
        }
        autopilotStatusMessage?.let { Text(it, Modifier.padding(top = 4.dp), style = MaterialTheme.typography.bodySmall) }
        autopilotRun?.finalReportJson?.let { Text(stringResource(R.string.tools_report, it), Modifier.padding(top = 4.dp), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }

        Text(stringResource(R.string.tools_stop_title), style = MaterialTheme.typography.titleSmall, modifier = Modifier.padding(top = 12.dp))
        Text(stringResource(R.string.tools_stop_caption), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        UniversalStopActions(universalStop)
    }
}

@Composable
internal fun UniversalStopActions(controller: UniversalStopController) {
    val control by controller.view.collectAsState()
    val selection = control.selection
    Row(Modifier.padding(top = 4.dp)) {
        Button(
            onClick = { controller.run(selection, UniversalStopAction.STOP) },
            enabled = control.paired && (control.busy == null || control.busy == UniversalStopAction.CHECK),
            colors = androidx.compose.material3.ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.errorContainer)
        ) {
            Text(stringResource(R.string.tools_stop_all), color = MaterialTheme.colorScheme.onErrorContainer)
        }
        TextButton(
            onClick = { controller.run(selection, UniversalStopAction.RESUME) },
            enabled = control.paired && control.busy == null,
            modifier = Modifier.padding(start = 8.dp)
        ) { Text(stringResource(R.string.tools_resume)) }
    }
    TextButton(
        onClick = { controller.run(selection, UniversalStopAction.CHECK) },
        enabled = control.paired && control.busy == null
    ) { Text(stringResource(R.string.tools_automation_check)) }
    if (control.busy != null) Text(stringResource(R.string.tools_automation_checking), style = MaterialTheme.typography.bodySmall)
    val counts = control.counts
    control.notice?.let {
        Text(
            if (counts == null) stringResource(it) else stringResource(it, counts.first, counts.second),
            Modifier.padding(top = 4.dp), style = MaterialTheme.typography.bodySmall
        )
    }
}

@Composable
private fun AutomationsSection(
    automations: List<com.parux.android.core.network.AutomationDto>,
    onRefresh: () -> Unit,
    onSetEnabled: (String, Boolean) -> Unit,
    onDelete: (String) -> Unit
) {
    LaunchedEffect(Unit) { onRefresh() }
    SectionCard(stringResource(R.string.tools_automations), stringResource(R.string.tools_automations_caption)) {
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
            Text(stringResource(R.string.tools_automations_count, automations.size), style = MaterialTheme.typography.bodyMedium)
            TextButton(onClick = onRefresh) { Text(stringResource(R.string.common_refresh)) }
        }
        if (automations.isEmpty()) ToolsNotice(R.string.tools_automations_empty)
        automations.forEach { automation ->
            Row(Modifier.fillMaxWidth().padding(vertical = 4.dp), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(automation.name, style = MaterialTheme.typography.bodySmall)
                    Text(automation.triggerType + " → " + automation.actionType + (automation.lastResult?.let { " · $it" } ?: ""), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2)
                }
                val label = stringResource(R.string.tools_automation_toggle, automation.name)
                Switch(checked = automation.enabled, onCheckedChange = { onSetEnabled(automation.id, it) },
                    modifier = Modifier.semantics { contentDescription = label })
                TextButton(onClick = { onDelete(automation.id) }) { Text(stringResource(R.string.chat_delete)) }
            }
        }
    }
}

@Composable
private fun ContextGraphSection(
    entities: List<com.parux.android.core.network.ContextEntityDto>,
    neighborhood: com.parux.android.core.network.ContextNeighborhoodResponse?,
    onRefresh: (String?) -> Unit,
    onViewNeighborhood: (String) -> Unit
) {
    var typeFilter by remember { mutableStateOf("") }
    LaunchedEffect(Unit) { onRefresh(null) }
    SectionCard(stringResource(R.string.tools_graph), stringResource(R.string.tools_graph_caption)) {
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
            OutlinedTextField(value = typeFilter, onValueChange = { typeFilter = it }, modifier = Modifier.weight(1f), placeholder = { Text(stringResource(R.string.tools_graph_filter)) })
            TextButton(onClick = { onRefresh(typeFilter.ifBlank { null }) }, modifier = Modifier.padding(start = 8.dp)) { Text(stringResource(R.string.common_refresh)) }
        }
        Text(stringResource(R.string.tools_graph_count, entities.size), style = MaterialTheme.typography.bodyMedium, modifier = Modifier.padding(top = 4.dp))
        if (entities.isEmpty()) ToolsNotice(R.string.tools_graph_empty)
        entities.take(15).forEach { entity ->
            Row(Modifier.fillMaxWidth().padding(vertical = 4.dp), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(entity.name, style = MaterialTheme.typography.bodySmall)
                    Text(entity.entityType, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                TextButton(onClick = { onViewNeighborhood(entity.id) }) { Text(stringResource(R.string.tools_neighborhood)) }
            }
        }
        neighborhood?.let { n ->
            Text(stringResource(R.string.tools_neighborhood), style = MaterialTheme.typography.titleSmall, modifier = Modifier.padding(top = 8.dp))
            Text(stringResource(R.string.tools_neighborhood_line, n.center.name, n.center.entityType, n.outgoingRelations.size, n.incomingRelations.size, n.neighborEntities.size), style = MaterialTheme.typography.bodySmall)
            n.outgoingRelations.forEach { Text("  → ${it.relationType} → ${it.toEntityId}", style = MaterialTheme.typography.labelSmall) }
            n.incomingRelations.forEach { Text("  ← ${it.relationType} ← ${it.fromEntityId}", style = MaterialTheme.typography.labelSmall) }
        }
    }
}

private fun saveGlb(context: Context, uri: Uri, glbBase64: String): Boolean = try {
    val bytes = Base64.decode(glbBase64, Base64.NO_WRAP)
    val output = context.contentResolver.openOutputStream(uri)
    if (output == null) false
    else {
        output.use { it.write(bytes) }
        true
    }
} catch (_: Exception) {
    false
}

private fun uriToBase64(resolver: ContentResolver, uri: Uri): Pair<String, String>? = try {
    val bytes = resolver.openInputStream(uri)?.use { it.readBytes() } ?: return null
    val mimeType = resolver.getType(uri) ?: "audio/wav"
    Base64.encodeToString(bytes, Base64.NO_WRAP) to "audio.${mimeType.substringAfterLast('/')}"
} catch (_: Exception) {
    null
}

private fun formatBytes(bytes: Long): String {
    val gb = bytes / 1024.0 / 1024.0 / 1024.0
    return if (gb >= 1) "%.1f GB".format(gb) else "%.0f MB".format(bytes / 1024.0 / 1024.0)
}
