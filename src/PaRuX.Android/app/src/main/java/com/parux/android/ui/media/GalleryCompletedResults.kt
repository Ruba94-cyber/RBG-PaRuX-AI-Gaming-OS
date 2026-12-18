package com.parux.android.ui.media

import com.parux.android.core.network.MediaJobStatus

/** Don't choose one receipt when the same job has duplicate or contradictory entries. */
internal fun galleryCompletedResults(jobs: List<MediaJobStatus>): List<MediaJobStatus> {
    val observed = HashSet<String>()
    val ambiguous = HashSet<String>()
    for (job in jobs) {
        // Core assigns GUIDs today, but its journal still hydrates older nonblank IDs.
        if (job.id.isBlank()) continue
        val identity = job.id.lowercase()
        if (!observed.add(identity)) ambiguous.add(identity)
    }

    return jobs.filter {
        it.status == "completed" && it.id.isNotBlank() &&
            it.id.lowercase() !in ambiguous &&
            (it.asset != null || MobileMediaAvailability.forStatus(it.status, it.mobileContentAvailability).message != null)
    }
}
