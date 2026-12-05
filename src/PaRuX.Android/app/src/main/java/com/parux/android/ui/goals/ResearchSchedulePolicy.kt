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
