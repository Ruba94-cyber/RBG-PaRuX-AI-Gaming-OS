package com.parux.android.ui.media

import com.parux.android.R
import androidx.compose.ui.res.stringResource
import android.content.ContentValues
import android.content.Context
import android.os.Build
import android.provider.MediaStore
import android.widget.Toast
import androidx.compose.foundation.gestures.rememberTransformableState
import androidx.compose.foundation.gestures.transformable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Download
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Share
import androidx.compose.material3.Card
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.referentialEqualityPolicy
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.core.content.FileProvider
import coil.compose.AsyncImage
import coil.request.CachePolicy
import coil.request.ImageRequest
import com.parux.android.core.AppContainer
import com.parux.android.core.network.MediaJobStatus
import com.parux.android.core.network.EndpointRouter
import com.parux.android.ui.jobs.JobsViewModel
import java.io.File
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import okhttp3.Request

private const val MAX_MEDIA_DOWNLOAD_BYTES = 512L * 1024L * 1024L

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun MediaScreen(viewModel: JobsViewModel, container: AppContainer) {
    val state by viewModel.state.collectAsState()
    val context = LocalContext.current
    val localCore by viewModel.localCoreConnection.collectAsState()
    DisposableEffect(viewModel) {
        val lease = viewModel.observeQueue(context.applicationContext)
        onDispose { viewModel.releaseQueue(lease) }
    }

    val currentSource = state.queueSource?.takeIf { it.isFor(localCore) }
    val transport = remember(currentSource, container) {
        localCore?.takeIf { currentSource != null }?.let { owner ->
            OwnedMediaTransport(owner.endpoint, owner.okHttp) { container.client.value === owner }
        }
    }
    val completed = remember(transport, state.jobs) {
        if (transport == null) emptyList() else galleryCompletedResults(state.jobs)
    }
    var viewingId by remember(transport) { mutableStateOf<String?>(null) }
    var viewingVideo by remember(transport) { mutableStateOf<GalleryVideoSelection?>(null) }
    var viewingStill by remember(transport) { mutableStateOf<GalleryStillResizeSelection?>(null) }
    fun closeViewer() { viewingId = null; viewingVideo = null; viewingStill = null }

    Scaffold(topBar = { TopAppBar(title = { Text(stringResource(R.string.media_title)) }) }) { padding ->
        if (completed.isEmpty()) {
            Column(
                Modifier.padding(padding).fillMaxSize().padding(32.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.Center
            ) {
                Text(
                    stringResource(if (localCore == null) R.string.media_transfer_disconnected else R.string.media_empty),
                    style = MaterialTheme.typography.titleMedium
                )
                Text(
                    stringResource(R.string.media_empty_hint),
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        } else {
            LazyVerticalGrid(
                columns = GridCells.Adaptive(minSize = 120.dp),
                modifier = Modifier.padding(padding).fillMaxSize(),
                contentPadding = androidx.compose.foundation.layout.PaddingValues(8.dp)
            ) {
                items(completed, key = { it.id }) { job ->
                    transport?.let { bound ->
                        MediaTile(job, bound) {
                            viewingVideo = null
                            viewingStill = null
                            val owner = localCore
                            val capturedSource = currentSource
                            val receipt = GalleryVideoReceipt.from(job)
                            val router = owner?.router
                            val route = router?.stopRoute()
                            if (owner != null && capturedSource != null && receipt != null && (router == null || route != null)) {
                                viewingVideo = GalleryVideoSelection(receipt) {
                                    val current = viewModel.state.value
                                    // This is observation of the original queue, not permission to
                                    // re-resolve against a replacement owner or routing epoch.
                                    val sameOwner = container.client.value === owner && current.queueSource === capturedSource &&
                                        capturedSource.isFor(owner, route?.selected)
                                    sameOwner && bound.stillCurrent() && (router == null || route != null && router.ownsStopRoute(route)) &&
                                        current.jobs.singleOrNull { it.id.equals(receipt.id, ignoreCase = true) }
                                            ?.let(GalleryVideoReceipt::from) == receipt
                                }
                            }
                            val still = GalleryStillResizeReceipt.from(job)
                            if (owner != null && capturedSource != null && router != null && still != null &&
                                route?.selected == EndpointRouter.Route.LAN && capturedSource.isFor(owner, route.selected)) {
                                viewingStill = GalleryStillResizeSelection(still) {
                                    val current = viewModel.state.value
                                    // Observes only the originally opened LAN row and route; no request, probe, or fallback.
                                    container.client.value === owner && container.ownsCurrentClient(owner) &&
                                        current.queueSource === capturedSource && bound.stillCurrent() && router.ownsStopRoute(route) &&
                                        current.jobs.singleOrNull { it.id.equals(still.id, ignoreCase = true) }
                                            ?.let(GalleryStillResizeReceipt::from) == still
                                }
                            }
                            viewingId = job.id
                        }
                    }
                }
            }
        }
    }

    if (transport != null) {
        viewingId?.let { id ->
            // Use the fresh exact-owner queue, not the status captured when the viewer opened.
            val job = completed.singleOrNull { it.id == id }
            if (job != null) MediaViewerDialog(job, transport, viewingVideo, viewingStill, onDismiss = ::closeViewer)
            else androidx.compose.material3.AlertDialog(
                onDismissRequest = ::closeViewer,
                text = { Text(stringResource(R.string.media_result_no_longer_available)) },
                confirmButton = {
                    androidx.compose.material3.TextButton(onClick = ::closeViewer) {
                        Text(stringResource(R.string.common_close))
                    }
                }
            )
        }
    }
}

private fun MediaJobStatus.availability(): MobileMediaAvailability =
    MobileMediaAvailability.forStatus(status, mobileContentAvailability)

@Composable
private fun MediaTile(job: MediaJobStatus, transport: OwnedMediaTransport, onClick: () -> Unit) {
    Card(onClick = onClick, modifier = Modifier.padding(4.dp).aspectRatio(1f)) {
        Box(Modifier.fillMaxSize()) {
            val format = GalleryMediaFormat.fromType(job.asset?.mediaType)
            val message = job.availability().message ?: R.string.media_preview_unsupported.takeIf { format == null }
            when {
                message != null -> Box(Modifier.fillMaxSize().padding(8.dp), contentAlignment = Alignment.Center) {
                    Text(stringResource(message), style = MaterialTheme.typography.bodySmall)
                }
                format?.isVideo == true -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                    Icon(Icons.Default.PlayArrow, contentDescription = stringResource(R.string.media_video), modifier = Modifier.padding(24.dp))
                }
                else -> AuthenticatedAsyncImage(url = transport.url(job.id), okHttp = transport.http)
            }
        }
    }
}

@Composable
private fun AuthenticatedAsyncImage(
    url: String,
    okHttp: okhttp3.OkHttpClient,
    contentScale: ContentScale = ContentScale.Crop,
    modifier: Modifier = Modifier,
    onImageDecoded: (Any, Size) -> Unit = { _, _ -> },
    onImageNotReady: () -> Unit = {},
    description: String? = null,
) {
    val context = LocalContext.current
    val imageLoader = remember(okHttp) {
        coil.ImageLoader.Builder(context)
            .okHttpClient { okHttp }
            .build()
    }
    val request = remember(context, url) {
        ImageRequest.Builder(context).data(url).crossfade(true)
            // A new pairing can reuse the same URL; never use a prior owner's cache entry.
            .diskCachePolicy(CachePolicy.DISABLED)
            .memoryCachePolicy(CachePolicy.DISABLED)
            .build()
    }
    AsyncImage(
        model = request,
        imageLoader = imageLoader,
        contentDescription = description,
        contentScale = contentScale,
        onLoading = { onImageNotReady() },
        onError = { onImageNotReady() },
        onSuccess = { onImageDecoded(it.painter, it.painter.intrinsicSize) },
        modifier = modifier.fillMaxSize()
    )
}

@Composable
private fun GalleryImageReview(url: String, transport: OwnedMediaTransport, resizeSelection: GalleryStillResizeSelection?) {
    val visit = remember { GalleryStillResizeVisit() }
    val owner by rememberUpdatedState(resizeSelection)
    DisposableEffect(visit) { onDispose { visit.retire() } }
    var pose by remember { mutableStateOf(GalleryImageViewport()) }
    var viewport by remember { mutableStateOf(IntSize.Zero) }
    var imageSize by remember { mutableStateOf(Size.Zero) }
    var decoded by remember { mutableStateOf<Any?>(null, referentialEqualityPolicy()) }
    // Changing custody resets only view geometry. It never replaces the image request or key.
    LaunchedEffect(resizeSelection) { pose = GalleryImageViewport() }
    fun adjust(zoom: Float, x: Float = 0f, y: Float = 0f) {
        if (!visit.isLive() || !transport.stillCurrent()) return
        pose = pose.transform(viewport.width, viewport.height, imageSize.width, imageSize.height, zoom, x, y)
    }
    val ready = imageSize.width > 0f && imageSize.height > 0f &&
        imageSize.width.isFinite() && imageSize.height.isFinite()
    val gestures = rememberTransformableState { zoom, pan, _ -> adjust(zoom, pan.x, pan.y) }

    Column(Modifier.fillMaxSize()) {
        Box(
            Modifier.fillMaxSize().weight(1f).clipToBounds()
                .onSizeChanged {
                    if (visit.isLive() && viewport != it) {
                        pose = visit.resize(owner, decoded, pose, viewport.width, viewport.height,
                            it.width, it.height, imageSize.width, imageSize.height)
                        viewport = it
                    }
                }
                .transformable(gestures, enabled = ready)
        ) {
            AuthenticatedAsyncImage(
                url, transport.http, ContentScale.Fit,
                modifier = Modifier.graphicsLayer {
                    scaleX = pose.scale
                    scaleY = pose.scale
                    translationX = pose.x
                    translationY = pose.y
                },
                onImageDecoded = { painter, size ->
                    if (visit.isLive() && transport.stillCurrent()) {
                        if (visit.decoded(painter) || imageSize != size)
                            pose = GalleryImageViewport()
                        decoded = painter
                        imageSize = size
                    }
                },
                onImageNotReady = {
                    if (visit.isLive()) {
                        visit.decoded(null)
                        decoded = null
                        imageSize = Size.Zero
                        pose = GalleryImageViewport()
                    }
                },
                description = stringResource(R.string.media_selected_image)
            )
        }
        if (ready) {
            Row(Modifier.align(Alignment.CenterHorizontally)) {
                TextButton(onClick = { adjust(2f) }, enabled = pose.scale < 4f) {
                    Text(stringResource(R.string.media_zoom_image))
                }
                TextButton(
                    onClick = { if (visit.isLive() && transport.stillCurrent()) pose = GalleryImageViewport() },
                    enabled = pose.scale > 1f
                ) { Text(stringResource(R.string.media_fit_image)) }
            }
        }
    }
}

@Composable
private fun MediaViewerDialog(job: MediaJobStatus, transport: OwnedMediaTransport,
    selectedVideo: GalleryVideoSelection?, selectedStill: GalleryStillResizeSelection?, onDismiss: () -> Unit) {
    val context = LocalContext.current
    val mediaUrl = transport.url(job.id)
    val scope = rememberCoroutineScope()

    androidx.compose.ui.window.Dialog(onDismissRequest = onDismiss) {
        val format = GalleryMediaFormat.fromType(job.asset?.mediaType)
        val message = job.availability().message ?: R.string.media_preview_unsupported.takeIf { format == null }
        val playbackMessage = if (format?.isVideo != true) null else when {
            selectedVideo == null -> R.string.media_preview_unsupported
            selectedVideo.receipt != GalleryVideoReceipt.from(job) || !selectedVideo.isCurrent() ->
                R.string.media_result_no_longer_available
            else -> null
        }
        val save: (() -> Unit)? = if (message == null) ({ scope.launch { saveToGallery(context, job, transport) }; Unit }) else null
        val share: (() -> Unit)? = if (message == null) ({ scope.launch { shareMedia(context, job, transport) }; Unit }) else null
        if (message == null && format?.isVideo == false) {
            Column(Modifier.fillMaxSize()) {
                Row(Modifier.align(Alignment.End).padding(8.dp)) { MediaViewerActions(onDismiss, save, share) }
                Box(Modifier.weight(1f).fillMaxSize()) {
                    key(transport, job.id, format.mime) {
                        val sameStill = selectedStill?.takeIf { it.isCurrent(GalleryStillResizeReceipt.from(job)) }
                        GalleryImageReview(mediaUrl, transport, sameStill)
                    }
                }
            }
        } else {
            Box(Modifier.fillMaxSize()) {
                val unavailable = message ?: playbackMessage
                if (unavailable != null)
                    Box(Modifier.fillMaxSize().padding(24.dp), contentAlignment = Alignment.Center) {
                        Text(stringResource(unavailable))
                    }
                else if (format?.isVideo == true && selectedVideo != null)
                    key(transport, selectedVideo) { GalleryVideoReview(selectedVideo, transport) }
                Column(Modifier.align(Alignment.TopEnd).padding(8.dp)) { MediaViewerActions(onDismiss, save, share) }
            }
        }
    }
}

@Composable
private fun MediaViewerActions(onDismiss: () -> Unit, save: (() -> Unit)?, share: (() -> Unit)?) {
    IconButton(onClick = onDismiss) { Icon(Icons.Default.Close, contentDescription = stringResource(R.string.common_close)) }
    if (save != null) {
        IconButton(onClick = save) { Icon(Icons.Default.Download, contentDescription = stringResource(R.string.common_save)) }
    }
    if (share != null) {
        IconButton(onClick = share) { Icon(Icons.Default.Share, contentDescription = stringResource(R.string.common_share)) }
    }
}

private suspend fun saveToGallery(context: Context, job: MediaJobStatus, transport: OwnedMediaTransport) {
    val asset = job.asset ?: return
    try {
        withContext(Dispatchers.IO) {
            transport.requireCurrent()
            val request = Request.Builder()
                .url(transport.url(job.id))
                .get()
                .build()
            transport.http.newCall(request).execute().use { response ->
                if (response.code == 404) throw MediaTransferFailure(R.string.media_result_no_longer_available)
                if (!response.isSuccessful) throw MediaTransferFailure(R.string.media_transfer_http, response.code)
                val body = response.body ?: throw MediaTransferFailure(R.string.media_transfer_empty)
                rejectOversizedDownload(body.contentLength())
                val format = GalleryMediaFormat.forDownload(asset.mediaType, response.headers.values("Content-Type"))
                    ?: throw MediaTransferFailure(R.string.media_transfer_type_mismatch)
                val isVideo = format.isVideo
                val values = ContentValues().apply {
                    put(MediaStore.MediaColumns.DISPLAY_NAME, format.matchingName(safeMediaName(asset.fileName, job.id)))
                    put(MediaStore.MediaColumns.MIME_TYPE, format.mime)
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        put(MediaStore.MediaColumns.RELATIVE_PATH, if (isVideo) "Movies/PaRuX" else "Pictures/PaRuX")
                        put(MediaStore.MediaColumns.IS_PENDING, 1)
                    }
                }
                val collection = if (isVideo) MediaStore.Video.Media.EXTERNAL_CONTENT_URI
                    else MediaStore.Images.Media.EXTERNAL_CONTENT_URI
                transport.requireCurrent()
                currentCoroutineContext().ensureActive()
                val uri = context.contentResolver.insert(collection, values)
                    ?: throw MediaTransferFailure(R.string.media_save_destination_create)
                try {
                    context.contentResolver.openOutputStream(uri)?.use { output ->
                        body.byteStream().use { input -> copyBounded(input, output, transport) }
                    } ?: throw MediaTransferFailure(R.string.media_save_destination_open)
                    currentCoroutineContext().ensureActive()
                    transport.requireCurrent()
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        val ready = ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }
                        if (context.contentResolver.update(uri, ready, null, null) != 1)
                            throw MediaTransferFailure(R.string.media_save_destination_open)
                    }
                } catch (e: Exception) {
                    try { context.contentResolver.delete(uri, null, null) } catch (_: Exception) { }
                    throw e
                }
            }
        }
        transport.requireCurrent()
        Toast.makeText(
            context,
            context.getString(R.string.media_save_success),
            Toast.LENGTH_SHORT
        ).show()
    } catch (e: CancellationException) {
        throw e
    } catch (_: StaleMediaOwner) {
        // A retired viewer must not publish media or errors into a replacement pairing.
    } catch (e: Exception) {
        if (!transport.stillCurrent()) return
        val detail = (e as? MediaTransferFailure)?.localized(context)
        val message = if (detail == null) context.getString(R.string.media_save_failed)
            else context.getString(R.string.media_save_failed_detail, detail)
        Toast.makeText(context, message, Toast.LENGTH_SHORT).show()
    }
}

private suspend fun shareMedia(context: Context, job: MediaJobStatus, transport: OwnedMediaTransport) {
    val asset = job.asset ?: return
    try {
        withContext(Dispatchers.IO) {
            transport.requireCurrent()
            val request = Request.Builder().url(transport.url(job.id)).get().build()
            var transferDir: File? = null
            var cacheFile: File? = null
            var handedOff = false
            try {
                val format = transport.http.newCall(request).execute().use { response ->
                    if (response.code == 404) throw MediaTransferFailure(R.string.media_result_no_longer_available)
                    if (!response.isSuccessful) throw MediaTransferFailure(R.string.media_transfer_http, response.code)
                    val body = response.body ?: throw MediaTransferFailure(R.string.media_transfer_empty)
                    rejectOversizedDownload(body.contentLength())
                    val verified = GalleryMediaFormat.forDownload(asset.mediaType, response.headers.values("Content-Type"))
                        ?: throw MediaTransferFailure(R.string.media_transfer_type_mismatch)
                    currentCoroutineContext().ensureActive()
                    transport.requireCurrent()
                    val shareRoot = File(context.cacheDir, "shared-media")
                    if (!shareRoot.isDirectory && !shareRoot.mkdirs() && !shareRoot.isDirectory)
                        throw MediaTransferFailure(R.string.media_save_destination_create)
                    val directory = java.nio.file.Files.createTempDirectory(shareRoot.toPath(), "asset-").toFile()
                    transferDir = directory
                    val file = File(directory, verified.matchingName(safeMediaName(asset.fileName, job.id)))
                    cacheFile = file
                    file.outputStream().use { output ->
                        body.byteStream().use { input -> copyBounded(input, output, transport) }
                    }
                    verified
                }
                val file = checkNotNull(cacheFile)
                withContext(Dispatchers.Main.immediate) {
                    currentCoroutineContext().ensureActive()
                    transport.requireCurrent()
                    val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", file)
                    val intent = android.content.Intent(android.content.Intent.ACTION_SEND).apply {
                        type = format.mime
                        putExtra(android.content.Intent.EXTRA_STREAM, uri)
                        addFlags(android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    }
                    context.startActivity(android.content.Intent.createChooser(intent, context.getString(R.string.media_share_chooser)))
                    handedOff = true
                }
            } finally {
                if (!handedOff) {
                    cacheFile?.delete()
                    transferDir?.delete()
                }
            }
        }
    } catch (e: CancellationException) {
        throw e
    } catch (_: StaleMediaOwner) {
        // A retired viewer must not publish media or errors into a replacement pairing.
    } catch (e: Exception) {
        if (!transport.stillCurrent()) return
        val detail = (e as? MediaTransferFailure)?.localized(context)
        val message = if (detail == null) context.getString(R.string.media_share_failed)
            else context.getString(R.string.media_share_failed_detail, detail)
        Toast.makeText(context, message, Toast.LENGTH_SHORT).show()
    }
}

private fun safeMediaName(fileName: String, jobId: String): String =
    File(fileName.ifBlank { "parux-$jobId" }).name
        .takeIf { it.isNotBlank() && it !in setOf(".", "..") }
        ?: "parux-$jobId"

/** Only known, safe details reach the UI; arbitrary exceptions may contain paths or URLs. */
private class MediaTransferFailure(
    @androidx.annotation.StringRes private val detailResource: Int,
    private vararg val detailArguments: Any,
) : Exception() {
    fun localized(context: Context): String = context.getString(detailResource, *detailArguments)
}

private fun mediaTooLarge() = MediaTransferFailure(R.string.media_transfer_too_large, MAX_MEDIA_DOWNLOAD_BYTES / (1024 * 1024))

private fun rejectOversizedDownload(contentLength: Long) {
    if (contentLength > MAX_MEDIA_DOWNLOAD_BYTES) {
        throw mediaTooLarge()
    }
}

private suspend fun copyBounded(input: java.io.InputStream, output: java.io.OutputStream, transport: OwnedMediaTransport) {
    val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
    var total = 0L
    while (true) {
        currentCoroutineContext().ensureActive()
        transport.requireCurrent()
        val read = input.read(buffer)
        if (read < 0) return
        total += read
        if (total > MAX_MEDIA_DOWNLOAD_BYTES) throw mediaTooLarge()
        output.write(buffer, 0, read)
    }
}
