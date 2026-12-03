package com.parux.android.ui.chat

import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.media3.common.MediaItem
import androidx.media3.common.Player
import androidx.media3.common.PlaybackException
import androidx.media3.datasource.okhttp.OkHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.ui.PlayerView
import coil.compose.AsyncImage
import coil.request.CachePolicy
import coil.request.ImageRequest
import com.parux.android.R
import com.parux.android.core.network.MediaJobStatus
import com.parux.android.core.network.PaRuXHttpClient
import com.parux.android.ui.media.MobileMediaAvailability

/** Session receipt, not a persisted chat message. Payload is requested only
 * after the user opens a completed result, on the same authenticated client. */
@Composable
internal fun ChatMediaResultCard(job: MediaJobStatus, stale: Boolean,
    client: PaRuXHttpClient.AuthenticatedClient?, onRefresh: () -> Unit, onDismiss: () -> Unit) {
    var preview by remember(job.id, client) { mutableStateOf(false) }
    val kind = ChatMediaResultPolicy.previewKind(job.id, job.status, job.asset?.mediaType, job.mobileContentAvailability)
    val unavailable = MobileMediaAvailability.forStatus(job.status, job.mobileContentAvailability).message
    val statusText = stringResource(when (job.status) {
        "queued" -> R.string.chat_media_status_queued
        "running" -> R.string.chat_media_status_running
        "cancelling" -> R.string.chat_media_status_cancelling
        "completed" -> R.string.chat_media_status_completed
        "failed" -> R.string.chat_media_status_failed
        "cancelled" -> R.string.chat_media_status_cancelled
        else -> R.string.chat_media_status_unknown
    })
    Card(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 4.dp)) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Text(stringResource(R.string.chat_media_result_title), style = MaterialTheme.typography.titleSmall)
            Text(if (client == null) stringResource(R.string.chat_media_receipt_other_pc)
                else statusText, style = MaterialTheme.typography.bodyMedium)
            if (client != null) {
                if (stale) Text(stringResource(R.string.chat_media_status_stale),
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                if (!ChatMediaResultPolicy.isTerminal(job.status)) {
                    LinearProgressIndicator(progress = { (job.progressPercent / 100f).coerceIn(0f, 1f) },
                        modifier = Modifier.fillMaxWidth())
                    Text(stringResource(R.string.chat_media_progress, job.progressPercent.coerceIn(0, 100)),
                        style = MaterialTheme.typography.labelSmall)
                }
                if (job.status == "failed") Text(stringResource(R.string.chat_media_failed_hint),
                    style = MaterialTheme.typography.bodySmall)
                if (!stale && unavailable != null) Text(stringResource(unavailable), style = MaterialTheme.typography.bodySmall)
            }
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                if (client != null && kind != null && !stale) TextButton(onClick = { preview = true }) {
                    Text(stringResource(R.string.chat_media_open_result))
                }
                if (client != null && (stale || !ChatMediaResultPolicy.isTerminal(job.status))) {
                    TextButton(onClick = onRefresh) { Text(stringResource(R.string.chat_media_refresh)) }
                }
                TextButton(onClick = onDismiss) { Text(stringResource(R.string.common_dismiss)) }
            }
        }
    }
    if (preview && client != null && kind != null && !stale) {
        val url = ChatMediaResultPolicy.mediaUrl(client.endpoint, job.id)
        if (url != null) ChatMediaPreview(url, kind, client, onDismiss = { preview = false })
    }
}

@Composable
private fun ChatMediaPreview(url: String, kind: String, client: PaRuXHttpClient.AuthenticatedClient,
    onDismiss: () -> Unit) {
    val context = LocalContext.current
    var error by remember(url, client) { mutableStateOf(false) }
    Dialog(onDismissRequest = onDismiss, properties = DialogProperties(usePlatformDefaultWidth = false)) {
        Surface(Modifier.fillMaxWidth().padding(12.dp), shape = MaterialTheme.shapes.large) {
            Column(Modifier.padding(12.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically) {
                    Text(stringResource(R.string.chat_media_result_title), style = MaterialTheme.typography.titleMedium)
                    TextButton(onClick = onDismiss) { Text(stringResource(R.string.common_close)) }
                }
                if (error) {
                    Text(stringResource(R.string.chat_media_preview_failed), color = MaterialTheme.colorScheme.error)
                } else if (kind == "video") {
                    ChatVideoPreview(url, client, Modifier.fillMaxWidth().aspectRatio(16f / 9f), onError = { error = true })
                } else {
                    val loader = remember(client) { coil.ImageLoader.Builder(context.applicationContext)
                        .okHttpClient { client.okHttp }.build() }
                    DisposableEffect(loader) { onDispose { loader.shutdown() } }
                    AsyncImage(
                        model = remember(url, client) { ImageRequest.Builder(context).data(url)
                            .diskCachePolicy(CachePolicy.DISABLED).memoryCachePolicy(CachePolicy.DISABLED)
                            .size(1280).build() },
                        imageLoader = loader,
                        contentDescription = stringResource(R.string.chat_media_result_title),
                        contentScale = ContentScale.Fit,
                        onError = { error = true },
                        modifier = Modifier.fillMaxWidth().aspectRatio(1f)
                    )
                }
            }
        }
    }
}

@Composable
@androidx.annotation.OptIn(androidx.media3.common.util.UnstableApi::class)
private fun ChatVideoPreview(url: String, client: PaRuXHttpClient.AuthenticatedClient,
    modifier: Modifier, onError: () -> Unit) {
    val context = LocalContext.current
    val errorCallback by rememberUpdatedState(onError)
    val player = remember(url, client) {
        ExoPlayer.Builder(context.applicationContext)
            .setMediaSourceFactory(DefaultMediaSourceFactory(OkHttpDataSource.Factory(client.okHttp)))
            .build().apply {
                setMediaItem(MediaItem.fromUri(url))
                playWhenReady = false
            }
    }
    DisposableEffect(player) {
        val listener = object : Player.Listener {
            override fun onPlayerError(error: PlaybackException) { errorCallback() }
        }
        player.addListener(listener)
        player.prepare()
        onDispose { player.removeListener(listener); player.release() }
    }
    AndroidView(factory = { PlayerView(it).apply { this.player = player } },
        update = { it.player = player }, modifier = modifier)
}
