package com.parux.android.ui.jobs

import com.parux.android.R
import androidx.compose.ui.res.stringResource
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import android.net.Uri
import android.util.Base64
import java.io.ByteArrayOutputStream
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Add
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Card
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.FloatingActionButton
import androidx.compose.material3.Icon
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import com.parux.android.core.network.MediaJobStatus
import com.parux.android.core.network.MediaJobModelOption
import kotlinx.coroutines.CancellationException

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun JobsScreen(viewModel: JobsViewModel) {
    val state by viewModel.state.collectAsState()
    val localCore = viewModel.localCoreConnection.collectAsState().value
    val route = localCore?.router?.route?.collectAsState()?.value
    val ownsSubmission = state.submissionSource?.isFor(localCore, route) == true
    val submitting = ownsSubmission && state.isSubmitting
    val rowOwner = localCore?.takeIf { state.queueSource?.isFor(it, route) == true }
    val visibleRows = if (rowOwner == null) emptyList() else state.jobs
    val readError = state.errorMessage.takeIf { state.queueSource?.isFor(localCore) == true }
    val context = LocalContext.current
    var showCreateDialog by remember { mutableStateOf(false) }
    // Stop HTTP polling when leaving this tab, including Gaming/TV mode.
    // Compose disposal is separate from ViewModel lifetime and must own it.
    DisposableEffect(viewModel) {
        val lease = viewModel.observeQueue(context.applicationContext)
        onDispose { viewModel.releaseQueue(lease) }
    }

    Scaffold(
        topBar = { TopAppBar(title = { Text(stringResource(R.string.jobs_title)) }) },
        floatingActionButton = {
            if (localCore != null) {
                FloatingActionButton(onClick = { showCreateDialog = true }) {
                    Icon(Icons.Default.Add, contentDescription = stringResource(R.string.jobs_new))
                }
            }
        }
    ) { padding ->
        Column(Modifier.padding(padding).fillMaxSize()) {
            if (localCore == null) {
                Text(stringResource(R.string.jobs_disconnected),
                    modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
                    color = MaterialTheme.colorScheme.error,
                    style = MaterialTheme.typography.bodySmall)
            } else if (readError != null) {
                Text(readError,
                    modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp),
                    color = MaterialTheme.colorScheme.error,
                    style = MaterialTheme.typography.bodySmall)
            }
            if (visibleRows.isEmpty()) {
                Column(
                    Modifier.fillMaxSize().padding(32.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.Center
                ) {
                    Text(if (localCore == null) stringResource(R.string.jobs_connect) else
                        if (readError != null) stringResource(R.string.jobs_unavailable)
                        else if (rowOwner == null || state.isLoading) stringResource(R.string.jobs_loading)
                        else stringResource(R.string.jobs_none),
                        style = MaterialTheme.typography.titleMedium)
                    Text(
                        if (localCore == null) stringResource(R.string.jobs_pair_hint)
                        else stringResource(R.string.jobs_tap_hint),
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            } else {
                LazyColumn(Modifier.fillMaxSize().padding(12.dp)) {
                    items(visibleRows, key = { it.id }) { job ->
                        JobRow(job, state.cancellation[job.id], state.cancellationAtLimit,
                            onCancel = { rowOwner?.let { viewModel.cancelJob(job.id, it, route) } })
                    }
                }
            }
        }
    }

    if (showCreateDialog) {
        CreateJobDialog(
            onDismiss = { if (!submitting) showCreateDialog = false },
            isSubmitting = submitting,
            submissionError = if (localCore == null) stringResource(R.string.jobs_err_submit)
                else state.submissionError.takeIf { ownsSubmission },
            connectionKey = localCore,
            loadModels = viewModel::listMediaModels,
            onCreate = { type, prompt, sourceImageBase64, options ->
                viewModel.createJob(type, prompt, sourceImageBase64, options, localCore, route,
                    onAccepted = { showCreateDialog = false })
            }
        )
    }
}

private const val MAX_JOB_SOURCE_IMAGE_BYTES = 8 * 1024 * 1024

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun CreateJobDialog(
    onDismiss: () -> Unit,
    onCreate: (String, String, String?, MediaAdvancedOptions) -> Unit,
    isSubmitting: Boolean,
    submissionError: String?,
    connectionKey: Any?,
    loadModels: suspend (String) -> List<MediaJobModelOption>,
    initialPrompt: String = "",
    initialImageBase64: String? = null,
    submissionHint: String? = null
) {
    // Snapshot the composer draft once. Editing this dialog never mutates
    // the original chat draft, and no image is put into savedInstanceState.
    var type by remember { mutableStateOf(if (initialImageBase64 != null) "edit" else "image") }
    var prompt by remember { mutableStateOf(initialPrompt) }
    var sourceImageBase64 by remember { mutableStateOf(initialImageBase64) }
    var imageError by remember { mutableStateOf<String?>(null) }
    var showAdvanced by remember { mutableStateOf(false) }
    var advanced by remember { mutableStateOf(MediaAdvancedOptions()) }
    var models by remember(type, connectionKey) { mutableStateOf(emptyList<MediaJobModelOption>()) }
    var modelsLoading by remember(type, connectionKey) { mutableStateOf(false) }
    var modelsUnavailable by remember(type, connectionKey) { mutableStateOf(false) }
    var refreshModels by remember { mutableStateOf(0) }
    var modelMenu by remember(type, connectionKey) { mutableStateOf(false) }
    var chosenConnection by remember { mutableStateOf<Any?>(null) }
    val selectionValid = advanced.mediaModelId == null ||
        (chosenConnection === connectionKey && !modelsLoading && !modelsUnavailable &&
            models.any { it.id == advanced.mediaModelId })

    // Fetch on dialog entry/type or connection change and explicit refresh;
    // never poll the installed-model catalogue in the background.
    LaunchedEffect(type, connectionKey, refreshModels) {
        modelsLoading = true
        modelsUnavailable = false
        models = emptyList()
        try {
            if (connectionKey == null) modelsUnavailable = true
            else models = loadModels(type)
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            modelsUnavailable = true
        } finally {
            modelsLoading = false
        }
    }

    fun changeType(next: String) {
        if (next != type && !isSubmitting) {
            type = next
            advanced = advanced.copy(mediaModelId = null)
            chosenConnection = null
        }
    }

    val context = LocalContext.current
    val imagePicker = rememberLauncherForActivityResult(ActivityResultContracts.GetContent()) { uri: Uri? ->
        if (uri != null) {
            // An arbitrary ContentProvider can stream a huge payload even
            // when it reports a tiny size. Cap bytes while reading, *before*
            // converting to a much larger base64 string in phone RAM.
            sourceImageBase64 = null
            imageError = null
            try {
                val bytes = context.contentResolver.openInputStream(uri)?.use { input ->
                    val out = ByteArrayOutputStream()
                    val buffer = ByteArray(8192)
                    var total = 0
                    while (true) {
                        val count = input.read(buffer)
                        if (count < 0) break
                        total += count
                        if (total > MAX_JOB_SOURCE_IMAGE_BYTES)
                            throw IllegalArgumentException(context.getString(R.string.jobs_img_big))
                        out.write(buffer, 0, count)
                    }
                    out.toByteArray()
                } ?: throw IllegalArgumentException(context.getString(R.string.jobs_img_unreadable))
                if (bytes.isEmpty()) throw IllegalArgumentException(context.getString(R.string.jobs_img_empty))
                sourceImageBase64 = Base64.encodeToString(bytes, Base64.NO_WRAP)
            } catch (e: Exception) {
                imageError = e.message ?: context.getString(R.string.jobs_img_other)
            }
        }
    }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(stringResource(R.string.jobs_generate)) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState())) {
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    FilterChip(selected = type == "image", onClick = { changeType("image") }, enabled = !isSubmitting, label = { Text(stringResource(R.string.jobs_image)) })
                    FilterChip(selected = type == "video", onClick = { changeType("video") }, enabled = !isSubmitting, label = { Text(stringResource(R.string.jobs_video)) })
                    FilterChip(selected = type == "edit", onClick = { changeType("edit") }, enabled = !isSubmitting, label = { Text(stringResource(R.string.jobs_edit)) })
                }
                if (type == "edit" || type == "video") {
                    if (type == "video") Text(stringResource(R.string.jobs_video_start_hint),
                        style = MaterialTheme.typography.bodySmall, modifier = Modifier.padding(top = 8.dp))
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        TextButton(onClick = { imagePicker.launch("image/*") }, enabled = !isSubmitting, modifier = Modifier.weight(1f)) {
                            Text(stringResource(if (sourceImageBase64 != null) R.string.jobs_image_attached else R.string.jobs_pick_image))
                        }
                        if (sourceImageBase64 != null) TextButton(
                            onClick = {
                                sourceImageBase64 = null
                                imageError = null
                            },
                            enabled = !isSubmitting
                        ) { Text(stringResource(R.string.common_remove)) }
                    }
                    imageError?.let { issue ->
                        Text(issue, color = MaterialTheme.colorScheme.error,
                            style = MaterialTheme.typography.bodySmall)
                    }
                }
                submissionHint?.let { hint ->
                    Text(hint, style = MaterialTheme.typography.bodySmall,
                        modifier = Modifier.padding(top = 8.dp))
                }
                submissionError?.let { issue ->
                    Text(issue, color = MaterialTheme.colorScheme.error,
                        style = MaterialTheme.typography.bodySmall)
                }
                OutlinedTextField(
                    value = prompt,
                    onValueChange = { prompt = it },
                    enabled = !isSubmitting,
                    label = { Text(stringResource(if (type == "edit") R.string.jobs_edit_instruction else R.string.jobs_prompt)) },
                    modifier = Modifier.fillMaxWidth().padding(top = 12.dp)
                )
                Text(stringResource(R.string.jobs_model_label),
                    style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(top = 12.dp))
                val selected = models.firstOrNull { it.id == advanced.mediaModelId }
                Box {
                    TextButton(onClick = { modelMenu = true }, enabled = !isSubmitting) {
                        Text(if (advanced.mediaModelId == null) stringResource(R.string.jobs_model_pc_default)
                            else if (selectionValid) selected?.title.orEmpty()
                            else stringResource(R.string.jobs_model_stale))
                    }
                    DropdownMenu(expanded = modelMenu, onDismissRequest = { modelMenu = false },
                        modifier = Modifier.heightIn(max = 300.dp)) {
                        DropdownMenuItem(
                            text = { Text(stringResource(R.string.jobs_model_pc_default)) },
                            onClick = {
                                advanced = advanced.copy(mediaModelId = null)
                                chosenConnection = null
                                modelMenu = false
                            })
                        models.forEach { model ->
                            DropdownMenuItem(
                                text = {
                                    Column {
                                        Text(model.title)
                                        Text(stringResource(R.string.jobs_model_details, model.family, model.precision),
                                            style = MaterialTheme.typography.bodySmall)
                                    }
                                },
                                onClick = {
                                    advanced = advanced.copy(mediaModelId = model.id)
                                    chosenConnection = connectionKey
                                    modelMenu = false
                                })
                        }
                    }
                }
                TextButton(onClick = { refreshModels++ }, enabled = !isSubmitting && !modelsLoading) {
                    Text(stringResource(R.string.jobs_model_refresh))
                }
                Text(stringResource(when {
                    modelsLoading -> R.string.jobs_model_loading
                    !selectionValid -> R.string.jobs_model_stale_hint
                    modelsUnavailable -> R.string.jobs_model_unavailable
                    models.isEmpty() -> R.string.jobs_model_empty
                    else -> R.string.jobs_model_hint
                }), style = MaterialTheme.typography.bodySmall)
                TextButton(onClick = { showAdvanced = !showAdvanced }, modifier = Modifier.padding(top = 4.dp)) {
                    Text(stringResource(if (showAdvanced) R.string.media_adv_hide else R.string.media_adv_show))
                }
                if (showAdvanced && !isSubmitting) AdvancedOptionsSection(type, advanced) { advanced = it }
            }
        },
        confirmButton = {
            TextButton(
                onClick = { onCreate(type, prompt, if (type == "edit" || type == "video") sourceImageBase64 else null, advanced) },
                enabled = !isSubmitting && connectionKey != null && selectionValid && prompt.isNotBlank() && advanced.seedIsValid
                    && (type != "image" || advanced.negativePromptIsValid)
                    && (type != "edit" || sourceImageBase64 != null)
            ) { Text(stringResource(if (isSubmitting) R.string.jobs_submitting else R.string.jobs_generate)) }
        },
        dismissButton = { TextButton(onClick = onDismiss, enabled = !isSubmitting) { Text(stringResource(R.string.common_cancel)) } }
    )
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun AdvancedOptionsSection(type: String, options: MediaAdvancedOptions, onChange: (MediaAdvancedOptions) -> Unit) {
    Column(Modifier.fillMaxWidth()) {
        if (type != "edit") {
            Text(stringResource(R.string.media_aspect), style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(top = 4.dp))
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                MediaAspect.values().forEach { aspect ->
                    FilterChip(
                        selected = options.aspect == aspect,
                        onClick = { onChange(options.copy(aspect = aspect)) },
                        label = {
                            Text(stringResource(when (aspect) {
                                MediaAspect.Default -> R.string.media_aspect_default
                                MediaAspect.Square -> R.string.media_aspect_square
                                MediaAspect.Wide -> R.string.media_aspect_wide
                                MediaAspect.Tall -> R.string.media_aspect_tall
                            }))
                        }
                    )
                }
            }
        }
        if (type == "image") {
            OutlinedTextField(
                value = options.negativePromptText,
                onValueChange = { onChange(options.copy(negativePromptText = it.take(MediaAdvancedOptions.MAX_NEGATIVE_PROMPT))) },
                label = { Text(stringResource(R.string.media_negative_prompt)) },
                isError = !options.negativePromptIsValid,
                minLines = 2,
                maxLines = 4,
                modifier = Modifier.fillMaxWidth().padding(top = 8.dp)
            )
            Text(stringResource(R.string.media_negative_prompt_hint),
                style = MaterialTheme.typography.bodySmall)
        }
        // Image steps are set by the selected checkpoint's sampler contract,
        // not by the video quality preset. Do not promise an ignored setting.
        if (type == "video") {
            Text(stringResource(R.string.media_quality), style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(top = 8.dp))
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                MediaQuality.values().forEach { quality ->
                    FilterChip(
                        selected = options.quality == quality,
                        onClick = { onChange(options.copy(quality = quality)) },
                        label = {
                            Text(stringResource(when (quality) {
                                MediaQuality.Fast -> R.string.media_q_fast
                                MediaQuality.Balanced -> R.string.media_q_balanced
                                MediaQuality.Best -> R.string.media_q_best
                            }))
                        }
                    )
                }
            }
            Text(stringResource(R.string.media_duration), style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(top = 8.dp))
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                listOf(3, 5, 8).forEach { seconds ->
                    FilterChip(
                        selected = options.videoSeconds == seconds,
                        onClick = { onChange(options.copy(videoSeconds = seconds)) },
                        label = { Text(stringResource(R.string.media_seconds, seconds)) }
                    )
                }
            }
        }
        OutlinedTextField(
            value = options.seedText,
            onValueChange = { onChange(options.copy(seedText = it.filter { c -> c.isDigit() || c == '-' }.take(19))) },
            label = { Text(stringResource(R.string.media_seed)) },
            isError = !options.seedIsValid,
            singleLine = true,
            modifier = Modifier.fillMaxWidth().padding(top = 8.dp)
        )
    }
}

@Composable
private fun JobRow(job: MediaJobStatus, cancelPhase: JobsCancelPhase?, cancelAtLimit: Boolean, onCancel: () -> Unit) {
    Card(Modifier.fillMaxWidth().padding(vertical = 6.dp)) {
        Column(Modifier.padding(12.dp)) {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                Text("${job.type.replaceFirstChar { it.uppercase() }} · ${job.stage}", style = MaterialTheme.typography.titleSmall)
                Text(job.status, style = MaterialTheme.typography.labelMedium)
            }
            if (job.status == "running" || job.status == "cancelling") {
                LinearProgressIndicator(
                    progress = { (job.progressPercent / 100f).coerceIn(0f, 1f) },
                    modifier = Modifier.fillMaxWidth().padding(top = 8.dp)
                )
                if (job.status == "running") job.etaSeconds?.takeIf { it in 1..86400 }?.let {
                    Text(stringResource(R.string.jobs_eta, it / 60, it % 60),
                        style = MaterialTheme.typography.labelSmall)
                }
            }
            // The Core's job error can quote absolute PC paths (e.g. a missing model file); show the cause on the phone
            // without the local directory layout.
            job.error?.let { Text(com.parux.android.ui.chat.ChatErrors.sanitize(it), color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall) }
            if (job.status == "failed" && job.error.isNullOrBlank())
                Text(stringResource(R.string.jobs_failure_check_pc), style = MaterialTheme.typography.bodySmall)
            val canRequest = job.status == "queued" || job.status == "running"
            val cancelFeedback = when (cancelPhase) {
                JobsCancelPhase.Requesting -> R.string.jobs_cancel_requesting
                JobsCancelPhase.AcceptedAwaitingTerminal -> R.string.jobs_cancel_accepted
                JobsCancelPhase.Unconfirmed -> R.string.jobs_err_cancel
                null -> R.string.jobs_cancel_limit.takeIf { canRequest && cancelAtLimit }
            }
            if (cancelFeedback != null)
                Text(stringResource(cancelFeedback), style = MaterialTheme.typography.bodySmall)
            if (canRequest) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                    TextButton(onClick = onCancel, enabled = cancelPhase == null && !cancelAtLimit) {
                        Text(stringResource(R.string.common_cancel))
                    }
                }
            }
        }
    }
}
