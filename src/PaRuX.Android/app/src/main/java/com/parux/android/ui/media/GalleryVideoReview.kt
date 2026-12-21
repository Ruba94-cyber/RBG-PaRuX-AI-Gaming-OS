package com.parux.android.ui.media

import androidx.annotation.OptIn
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.Button
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.okhttp.OkHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.ui.PlayerView
import com.parux.android.R

/** One explicitly opened item. No persisted history, credentials or position. */
internal class GalleryVideoSelection(
    val receipt: GalleryVideoReceipt,
    private val owns: () -> Boolean
) {
    fun isCurrent() = owns()
}

@OptIn(UnstableApi::class)
private class GalleryPlayer(
    val attempt: GalleryVideoVisit.Attempt,
    val engine: ExoPlayer,
    private val listener: Player.Listener,
    private val transfer: GalleryVideoTransfer
) {
    private var released = false
    private var confirmedRelease = false

    fun mark(): GalleryVideoVisit.Position? {
        if (released || !attempt.mayTransfer()) return null
        return try { GalleryVideoVisit.Position.capture(engine.currentPosition, engine.duration) }
        catch (_: RuntimeException) { null }
    }

    fun close(): Boolean {
        if (released) return confirmedRelease
        released = true
        // This retires only this attempt's active reads, not Gallery,
        // Chat or any other paired-client requests.
        transfer.retire()
        try {
            engine.removeListener(listener)
            engine.playWhenReady = false
        } catch (_: RuntimeException) { }
        confirmedRelease = try { engine.release(); true }
        catch (_: RuntimeException) { false }
        return confirmedRelease
    }
}

@Composable
@OptIn(UnstableApi::class)
internal fun GalleryVideoReview(selection: GalleryVideoSelection, transport: OwnedMediaTransport) {
    val context = LocalContext.current.applicationContext
    val owner = LocalLifecycleOwner.current
    val visit = remember(selection, transport, owner) {
        GalleryVideoVisit { transport.stillCurrent() && selection.isCurrent() }
    }
    var state by remember(visit) { mutableStateOf(visit.snapshot()) }
    var running by remember(visit) { mutableStateOf<GalleryPlayer?>(null) }

    fun closeRunning() {
        val old = running ?: return
        running = null
        if (!old.close()) visit.retire()
    }

    DisposableEffect(visit, owner) {
        fun foregroundChanged() {
            val foreground = owner.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)
            val mark = if (!foreground) running?.mark() else null
            visit.foregroundChanged(foreground, mark)
            if (visit.snapshot().attempt == null) closeRunning()
            state = visit.snapshot()
        }
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_DESTROY) {
                visit.retire()
                closeRunning()
                state = visit.snapshot()
            } else foregroundChanged()
        }
        visit.open(owner.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED))
        state = visit.snapshot()
        owner.lifecycle.addObserver(observer)
        onDispose {
            owner.lifecycle.removeObserver(observer)
            visit.retire()
            closeRunning()
        }
    }

    val attempt = state.attempt
    if (attempt != null) {
        DisposableEffect(visit, attempt) {
            var held: GalleryPlayer? = null
            fun fail() {
                if (!visit.failed(attempt)) return
                closeRunning()
                state = visit.snapshot()
            }
            if (visit.owns(attempt)) {
                try {
                    val transfer = GalleryVideoTransfer(transport, attempt)
                    val engine = ExoPlayer.Builder(context)
                        .setMediaSourceFactory(DefaultMediaSourceFactory(OkHttpDataSource.Factory(transfer.http)))
                        .build()
                    var bookmark = attempt.resume
                    val listener = object : Player.Listener {
                        override fun onPlayerError(error: PlaybackException) { fail() }

                        override fun onPlaybackStateChanged(playbackState: Int) {
                            if (playbackState != Player.STATE_READY || !visit.owns(attempt)) return
                            if (bookmark == null) return
                            // An old duration is not proof of the current timeline.
                            // Refuse rather than silently seeking or starting from zero.
                            val offset = attempt.verifiedResumeOffset(engine.duration) ?: run { fail(); return }
                            bookmark = null
                            engine.seekTo(offset)
                            if (visit.owns(attempt)) engine.playWhenReady = true
                        }
                    }
                    val player = GalleryPlayer(attempt, engine, listener, transfer)
                    held = player
                    if (!visit.owns(attempt)) player.close()
                    else {
                        running = player
                        engine.addListener(listener)
                        engine.setMediaItem(MediaItem.Builder().setUri(transport.url(selection.receipt.id))
                            .setMimeType(selection.receipt.format.mime).build())
                        engine.playWhenReady = bookmark == null
                        if (visit.owns(attempt)) engine.prepare() else closeRunning()
                    }
                } catch (_: RuntimeException) { fail(); held?.close() }
            }
            onDispose {
                attempt.retire()
                if (running === held) closeRunning() else held?.close()
            }
        }
    }

    val current = running?.takeIf { visit.owns(it.attempt) }
    if (current != null) {
        AndroidView(
            factory = { PlayerView(it) },
            update = { it.player = current.engine },
            modifier = Modifier.fillMaxSize()
        )
    } else {
        Column(
            modifier = Modifier.fillMaxSize().padding(24.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.Center
        ) {
            val message = when (state.phase) {
                GalleryVideoVisit.Phase.FAILED -> R.string.media_video_playback_failed
                GalleryVideoVisit.Phase.PAUSED -> R.string.media_video_playback_paused
                GalleryVideoVisit.Phase.RETIRED -> R.string.media_result_no_longer_available
                else -> R.string.media_video_preparing
            }
            Text(stringResource(message))
            if (state.foreground && selection.isCurrent() &&
                (state.phase == GalleryVideoVisit.Phase.PAUSED || state.phase == GalleryVideoVisit.Phase.FAILED)) {
                Button(onClick = {
                    visit.resumeOrRetry()
                    state = visit.snapshot()
                }) {
                    Text(stringResource(when {
                        state.phase == GalleryVideoVisit.Phase.FAILED -> R.string.media_video_retry_start
                        state.hasPosition -> R.string.media_video_resume
                        else -> R.string.media_video_play_start
                    }))
                }
            }
        }
    }
}
