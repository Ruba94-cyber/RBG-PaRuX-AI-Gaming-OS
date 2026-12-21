package com.parux.android.ui.media

import com.parux.android.core.network.MediaJobStatus
import java.util.concurrent.atomic.AtomicBoolean

/** Exact visible metadata, not proof of the encoded bytes or publisher. */
@ConsistentCopyVisibility
internal data class GalleryVideoReceipt private constructor(
    val id: String,
    val format: GalleryMediaFormat,
    private val jobType: String,
    private val availabilityHint: String?,
    private val created: String,
    private val updated: String,
    private val fileName: String,
    private val width: Int,
    private val height: Int,
    private val duration: Double,
    private val fps: Int,
    private val seed: Long,
    private val steps: Int
) {
    companion object {
        private val idPattern = Regex("[0-9a-f]{32}")

        fun from(job: MediaJobStatus): GalleryVideoReceipt? {
            val asset = job.asset ?: return null
            val format = GalleryMediaFormat.fromType(asset.mediaType)?.takeIf { it.isVideo } ?: return null
            if (job.status != "completed" || !idPattern.matches(job.id) || job.id.all { it == '0' } ||
                MobileMediaAvailability.forStatus(job.status, job.mobileContentAvailability) != MobileMediaAvailability.TRY_ON_DEMAND ||
                (job.mobileContentAvailability?.length ?: 0) > 48 || job.type.length !in 1..48 || job.createdUtc.length !in 1..64 || job.updatedUtc.length !in 1..64 ||
                asset.fileName.length !in 1..256 || !asset.durationSeconds.isFinite() || asset.durationSeconds < 0 ||
                asset.width < 0 || asset.height < 0 || asset.fps < 0
            ) return null
            return GalleryVideoReceipt(job.id, format, job.type, job.mobileContentAvailability, job.createdUtc, job.updatedUtc, asset.fileName,
                asset.width, asset.height, asset.durationSeconds, asset.fps, asset.seed, asset.steps)
        }
    }
}

/** Main-thread state for one open ordinary Gallery viewer. Only Attempt.mayTransfer()
 * is used by worker threads, through atomic retirement and thread-safe owner checks. */
internal class GalleryVideoVisit(private val ownsReceipt: () -> Boolean) {
    internal enum class Phase { OPEN, PLAYING, PAUSED, FAILED, RETIRED }

    @ConsistentCopyVisibility
    internal data class Position private constructor(val offsetMs: Long, val durationMs: Long) {
        companion object {
            private const val MAX_DURATION_MS = 2L * 60L * 60L * 1_000L
            fun capture(offsetMs: Long, durationMs: Long): Position? =
                if (durationMs in 1..MAX_DURATION_MS && offsetMs in 1 until durationMs)
                    Position(offsetMs, durationMs) else null
        }
    }

    internal class Attempt internal constructor(val resume: Position?, private val owns: () -> Boolean) {
        private val live = AtomicBoolean(true)
        fun mayTransfer(): Boolean = live.get() && owns() && live.get()
        fun verifiedResumeOffset(decodedDurationMs: Long): Long? =
            resume?.takeIf { mayTransfer() && decodedDurationMs == it.durationMs }?.offsetMs
        internal fun retire() { live.set(false) }
    }

    internal data class Snapshot(val phase: Phase, val foreground: Boolean, val attempt: Attempt?, val hasPosition: Boolean)

    private var foreground = false
    private var phase = Phase.OPEN
    private var mark: Position? = null
    private var attempt: Attempt? = null

    fun snapshot() = Snapshot(phase, foreground, attempt, mark != null)

    /** Called only for a newly opened, explicitly selected visible item, once. */
    fun open(isForeground: Boolean) {
        if (phase != Phase.OPEN) return
        foreground = isForeground
        if (!ownsReceipt()) { retire(); return }
        if (foreground) begin() else phase = Phase.PAUSED
    }

    fun foregroundChanged(isForeground: Boolean, lastPosition: Position? = null) {
        if (phase == Phase.RETIRED) return
        if (!ownsReceipt()) { retire(); return }
        if (foreground == isForeground) return
        foreground = isForeground
        if (foreground || phase != Phase.PLAYING) return
        // Fence the network and all pending callbacks before releasing the player.
        attempt?.retire()
        attempt = null
        mark = lastPosition
        phase = Phase.PAUSED
    }

    /** Retry after an error and Resume after background are always explicit. */
    fun resumeOrRetry(): Boolean {
        if (!ownsReceipt()) { retire(); return false }
        if (!foreground || phase !in setOf(Phase.PAUSED, Phase.FAILED)) return false
        begin()
        return true
    }

    private fun begin() {
        attempt = Attempt(mark, ownsReceipt)
        phase = Phase.PLAYING
    }

    fun owns(expected: Attempt): Boolean = foreground && phase == Phase.PLAYING &&
        attempt === expected && expected.mayTransfer()

    fun failed(expected: Attempt): Boolean {
        if (!owns(expected)) return false
        expected.retire()
        attempt = null
        // A possibly failed seek is never carried into the explicit retry.
        mark = null
        phase = Phase.FAILED
        return true
    }

    fun retire() {
        attempt?.retire()
        attempt = null
        mark = null
        foreground = false
        phase = Phase.RETIRED
    }
}
