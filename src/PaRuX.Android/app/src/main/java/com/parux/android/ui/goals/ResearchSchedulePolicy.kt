package com.parux.android.ui.goals

import com.parux.android.core.network.MobileResearchDetailsDto

/** Object identity, not endpoint equality: a re-pair may use the same address. */
internal class ResearchScheduleSession(private val owner: Any) {
    fun isCurrent(current: Any?): Boolean = owner === current

    fun canStop(current: Any?, reviewed: MobileResearchDetailsDto, selected: MobileResearchDetailsDto?): Boolean =
        isCurrent(current) && reviewed === selected && reviewed.overview.canChangeSchedule &&
            reviewed.overview.schedule.running && !reviewed.overview.schedule.stopRequested &&
            !reviewed.overview.schedule.activeRunId.isNullOrBlank()

    fun canApply(current: Any?, reviewed: MobileResearchDetailsDto, selected: MobileResearchDetailsDto?, enable: Boolean): Boolean =
        isCurrent(current) && reviewed === selected && reviewed.overview.canChangeSchedule &&
            enable != reviewed.overview.schedule.enabled
}

/** Never display draft data unless it is shared and cites the same saved collection. */
internal fun MobileResearchDetailsDto.sharedDraft() = lastDraft?.takeIf { draft ->
    val collection = lastCollection ?: return@takeIf false
    if (!overview.canReadDraft || !overview.schedule.localDraft || draft.runId.isBlank() || draft.runId != collection.runId)
        return@takeIf false
    val quotes = draft.evidence
    val ideas = draft.ideas
    when (draft.outcome) {
        "no_evidence", "model_unavailable", "rejected" -> quotes == null && ideas == null
        "ready" -> quotes != null && quotes.size in 1..12 && ideas != null && ideas.size in 1..10 &&
            quotes.all { quote ->
                val source = collection.result.pages.getOrNull(quote.sourceIndex - 1)
                quote.quote.length in 20..240 && source?.excerpt?.contains(quote.quote) == true
            } && ideas.all { idea ->
                idea.idea.isNotBlank() && idea.uncertainty.isNotBlank() && idea.evidenceIds.size in 1..4 &&
                    idea.evidenceIds.distinct().size == idea.evidenceIds.size && idea.evidenceIds.all { it in 1..quotes.size }
            }
        else -> false
    }
}
