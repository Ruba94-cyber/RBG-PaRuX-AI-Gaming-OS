package com.parux.android.core.network

import kotlinx.serialization.Serializable

@Serializable
data class ResearchSourceScopeDto(val searchPhrase: String, val approvedHosts: List<String>, val maxPages: Int)

@Serializable
data class ResearchScopeApprovalDto(val revision: String, val scope: ResearchSourceScopeDto, val intervalMinutes: Int)

@Serializable
data class ResearchScheduleOverviewDto(
    val approval: ResearchScopeApprovalDto,
    val enabled: Boolean,
    val nextDueUtc: String? = null,
    val running: Boolean,
    val lastOutcome: String? = null,
    val activeRunId: String? = null,
    val stopRequested: Boolean = false,
    val lastSettledRunId: String? = null
)

@Serializable
data class MobileResearchScheduleDto(val schedule: ResearchScheduleOverviewDto, val canChangeSchedule: Boolean)

@Serializable
data class ResearchDeclaredPublicationDto(val value: String, val precision: String)

@Serializable
data class ResearchSchedulePageDto(
    val url: String,
    val title: String,
    val excerpt: String,
    val truncated: Boolean,
    val retrievedUtc: String,
    val declaredPublication: ResearchDeclaredPublicationDto? = null
)

@Serializable
data class ResearchScheduleBatchDto(
    val pages: List<ResearchSchedulePageDto>,
    val attemptedPages: Int,
    val duplicateExcerpts: Int,
    val unavailableHosts: Int,
    val unreadablePages: Int
)

@Serializable
data class ResearchScheduleCollectionDto(val runId: String, val savedUtc: String, val result: ResearchScheduleBatchDto)

@Serializable
data class MobileResearchDetailsDto(
    val overview: MobileResearchScheduleDto,
    val lastCollection: ResearchScheduleCollectionDto? = null
)

@Serializable
data class SetMobileResearchScheduleDto(val enabled: Boolean, val confirmEnable: Boolean)


@Serializable
data class StopMobileResearchRunDto(val runId: String)

@Serializable
data class StopMobileResearchRunReceiptDto(val runId: String, val status: String)
