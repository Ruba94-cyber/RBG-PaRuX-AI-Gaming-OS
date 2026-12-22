package com.parux.android.core.network

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import okhttp3.MediaType
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.RequestBody
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.ResponseBody
import okio.BufferedSink
import java.util.concurrent.TimeUnit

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
    val lastSettledRunId: String? = null,
    val localDraft: Boolean = false,
    val waitingToResume: Boolean = false
)

@Serializable
data class MobileResearchScheduleDto(
    val schedule: ResearchScheduleOverviewDto,
    val canChangeSchedule: Boolean,
    val canReadDraft: Boolean = false
)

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
    val lastCollection: ResearchScheduleCollectionDto? = null,
    val lastDraft: ResearchSavedDraftDto? = null,
    val reviewedPolicyVersion: Int? = null,
    val policyRevision: Long? = null
)

@Serializable
data class ResearchDraftQuoteDto(val sourceIndex: Int, val quote: String)

@Serializable
data class ResearchDraftIdeaDto(
    val idea: String, val uncertainty: String, val evidenceIds: List<Int>,
    val design: ResearchDesignObservationDto? = null, val printablePairRecorded: Boolean = false, val citedHostCount: Int? = null
)

@Serializable
data class ResearchDesignObservationDto(
    val kind: String, val modelFile: String? = null, val usedStandardFallback: Boolean = false,
    val route: ResearchStageRouteDto? = null
) {
    fun isDisplayable(): Boolean = when (kind) {
        "reference_template" -> modelFile == null && route == null && !usedStandardFallback
        "local_model" -> modelFile != null && modelFile.length in 6..255 &&
            modelFile.endsWith(".gguf", ignoreCase = true) &&
            modelFile.none { it in "/\\:" || it.isISOControl() || it.category == CharCategory.FORMAT } &&
            route?.requestedRole == "coding" && route.resolvedRole in setOf("standard", "reasoning", "coding", "fast") &&
            route.runtimeBackend in setOf("text-cuda", "text-vulkan") &&
            (!usedStandardFallback || route.resolvedRole == "standard")
        else -> false
    }
}

@Serializable
data class ResearchStageRouteDto(val requestedRole: String, val resolvedRole: String, val runtimeBackend: String)

@Serializable
data class ResearchSavedDraftDto(
    val runId: String,
    val outcome: String,
    val evidence: List<ResearchDraftQuoteDto>? = null,
    val ideas: List<ResearchDraftIdeaDto>? = null,
    val extractionModel: String? = null,
    val synthesisModel: String? = null,
    val extractionUsedFallback: Boolean = false,
    val synthesisUsedFallback: Boolean = false,
    val extractionRoute: ResearchStageRouteDto? = null,
    val synthesisRoute: ResearchStageRouteDto? = null,
    val printableDesignRequested: Boolean = false,
    val socialDraftOnly: Boolean = false
)

@Serializable
data class ReviewedMobileResearchScheduleDto(val reviewedPolicy: ReviewedMobileResearchPolicyDto) {
    internal fun oneShotBody(): RequestBody {
        val content = reviewedPolicyJson.encodeToString(serializer(), this)
            .toRequestBody("application/json".toMediaType())
        return object : RequestBody() {
            override fun contentType(): MediaType? = content.contentType()
            override fun contentLength(): Long = content.contentLength()
            override fun writeTo(sink: BufferedSink) = content.writeTo(sink)
            override fun isOneShot() = true
        }
    }
}

private val reviewedPolicyJson = Json { encodeDefaults = true }

@Serializable
data class ReviewedMobileResearchPolicyDto(
    val observedPolicyRevision: Long,
    val observedEnabled: Boolean,
    val activeRunId: String?,
    val lastSettledRunId: String?,
    val waitingToResume: Boolean,
    val stopRequested: Boolean,
    val enabled: Boolean,
    val confirmEnable: Boolean
)

@Serializable
internal data class ReviewedMobileResearchPolicyReceipt(
    val revision: String, val outcome: String, val enabled: Boolean? = null, val policyRevision: Long? = null
) {
    fun matches(expected: String, request: ReviewedMobileResearchPolicyDto): Boolean =
        revision == expected && when (outcome) {
            "applied" -> request.enabled != request.observedEnabled && enabled == request.enabled &&
                request.observedPolicyRevision < Long.MAX_VALUE && policyRevision == request.observedPolicyRevision + 1
            "review-changed" -> enabled == null && policyRevision == null
            else -> false
        }

    companion object {
        internal fun read(body: ResponseBody): ReviewedMobileResearchPolicyReceipt = body.use {
            val cap = 384L
            val declared = it.contentLength()
            require(declared != 0L && declared <= cap)
            val source = it.source()
            source.timeout().deadline(5, TimeUnit.SECONDS)
            require(!source.request(cap + 1))
            require(declared < 0 || declared == source.buffer.size)
            reviewedPolicyJson.decodeFromString(serializer(), source.readUtf8())
        }
    }
}


@Serializable
data class StopMobileResearchRunDto(val runId: String)

@Serializable
data class StopMobileResearchRunReceiptDto(val runId: String, val status: String)

@Serializable
data class SubmitResearchProposalDto(
    val requestId: String,
    val scope: ResearchSourceScopeDto,
    val intervalMinutes: Int,
    val privateGoal: String,
    val maximumIdeas: Int
)

@Serializable
data class ResearchProposalReceiptDto(
    val requestId: String,
    val proposalId: String,
    val status: String,
    val expiresUtc: String
)
