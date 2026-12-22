package com.parux.android.ui.goals

import com.parux.android.R
import com.parux.android.core.network.ResearchScheduleCollectionDto
import com.parux.android.core.network.ResearchScheduleOverviewDto
import com.parux.android.core.network.ResearchSourceScopeDto
import com.parux.android.core.network.SubmitResearchProposalDto
import com.parux.android.core.network.ResearchDraftIdeaDto
import com.parux.android.core.network.ResearchSavedDraftDto
import com.parux.android.core.network.ResearchSchedulePageDto
import com.parux.android.core.network.ResearchStageRouteDto
import java.net.URI
import java.time.LocalDate
import java.time.OffsetDateTime
import java.time.ZoneOffset
import java.util.Locale
import java.util.UUID

import com.parux.android.core.network.MobileResearchDetailsDto
import com.parux.android.core.network.ReviewedMobileResearchPolicyDto

/** Object identity, not endpoint equality: a re-pair may use the same address. */
internal class ResearchScheduleSession(private val owner: Any) {
    fun isCurrent(current: Any?): Boolean = owner === current

    fun canStop(current: Any?, reviewed: MobileResearchDetailsDto, selected: MobileResearchDetailsDto?): Boolean =
        isCurrent(current) && reviewed === selected && reviewed.overview.canChangeSchedule &&
            reviewed.overview.schedule.running && !reviewed.overview.schedule.stopRequested &&
            !reviewed.overview.schedule.activeRunId.isNullOrBlank()

    fun canRefreshDetails(current: Any?, reviewed: MobileResearchDetailsDto, selected: MobileResearchDetailsDto?): Boolean =
        isCurrent(current) && reviewed === selected && reviewed.overview.schedule.canRefreshDetails()

    fun canCheckRun(current: Any?, reviewed: MobileResearchDetailsDto, selected: MobileResearchDetailsDto?): Boolean =
        isCurrent(current) && reviewed === selected && reviewed.overview.schedule.canCheckRun()

    fun canApply(current: Any?, reviewed: MobileResearchDetailsDto, selected: MobileResearchDetailsDto?, enable: Boolean): Boolean =
        isCurrent(current) && reviewed === selected && reviewed.reviewedPolicyChange(enable) != null
}

/** Older Core details can still be read and used for exact Stop, but never for Pause or Enable. */
internal fun MobileResearchDetailsDto.reviewedPolicyChange(enabled: Boolean): ReviewedMobileResearchPolicyDto? {
    val policy = policyRevision ?: return null
    val current = overview.schedule
    if (!overview.canChangeSchedule || reviewedPolicyVersion != 1 || policy !in 0 until Long.MAX_VALUE ||
        enabled == current.enabled || current.running != (current.activeRunId != null) ||
        (current.waitingToResume || current.stopRequested) && current.activeRunId == null ||
        !validReviewedRunId(current.activeRunId) || !validReviewedRunId(current.lastSettledRunId)
    ) return null
    return ReviewedMobileResearchPolicyDto(policy, current.enabled, current.activeRunId,
        current.lastSettledRunId, current.waitingToResume, current.stopRequested, enabled, enabled)
}

private fun validReviewedRunId(value: String?): Boolean {
    if (value == null) return true
    if (value.length != 36) return false
    val uid = try { java.util.UUID.fromString(value) } catch (_: IllegalArgumentException) { return false }
    return uid.toString() == value && uid != java.util.UUID(0, 0)
}

internal fun ResearchScheduleOverviewDto.statusLabel(): Int = when {
    stopRequested -> R.string.research_schedule_stop_requested
    waitingToResume && enabled -> R.string.research_schedule_waiting_to_resume
    waitingToResume -> R.string.research_schedule_paused
    enabled && running -> R.string.research_schedule_running
    running -> R.string.research_schedule_paused_running
    enabled -> R.string.research_schedule_enabled
    else -> R.string.research_schedule_paused
}

internal fun ResearchScheduleOverviewDto.canRefreshDetails(): Boolean =
    !running && !waitingToResume && !stopRequested && activeRunId == null

internal fun ResearchScheduleOverviewDto.canCheckRun(): Boolean =
    running && !activeRunId.isNullOrBlank()

internal enum class StopReadback { SAME_ACTIVE, SETTLED, ACCESS_CHANGED, UNCONFIRMED }

/** Only Core's exact interrupted and fully settled run confirms the acknowledged Stop. */
internal fun MobileResearchDetailsDto.classifyStopReadback(
    latest: MobileResearchDetailsDto,
    revision: String,
    runId: String,
): StopReadback {
    val schedule = latest.overview.schedule
    if (schedule.approval.revision != revision) return StopReadback.UNCONFIRMED
    if (latest.overview.canChangeSchedule != overview.canChangeSchedule ||
        latest.overview.canReadDraft != overview.canReadDraft) return StopReadback.ACCESS_CHANGED
    if (!schedule.running && schedule.activeRunId == null && !schedule.stopRequested &&
        !schedule.waitingToResume && schedule.lastSettledRunId == runId && schedule.lastOutcome == "interrupted")
        return StopReadback.SETTLED
    if (schedule.running && schedule.activeRunId == runId && schedule.lastSettledRunId == null &&
        schedule.lastOutcome == null) return StopReadback.SAME_ACTIVE
    return StopReadback.UNCONFIRMED
}

internal enum class SavedCollectionOrigin { LATEST_SETTLED, PREVIOUS, UNVERIFIED }

private val canonicalRunId = Regex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
private const val emptyRunId = "00000000-0000-0000-0000-000000000000"

private fun String?.isExactRunId(): Boolean =
    this != null && length == 36 && this != emptyRunId && canonicalRunId.matches(this)

internal fun MobileResearchDetailsDto.savedCollectionOrigin(): SavedCollectionOrigin? {
    val collection = lastCollection ?: return null
    val schedule = overview.schedule
    val settled = schedule.lastSettledRunId
    val active = schedule.activeRunId
    return when {
        !collection.runId.isExactRunId() -> SavedCollectionOrigin.UNVERIFIED
        settled.isExactRunId() -> if (settled == collection.runId) SavedCollectionOrigin.LATEST_SETTLED
            else SavedCollectionOrigin.PREVIOUS
        // Core clears the last-settled classification on a new claim but keeps its saved
        // collection. Two exact, different receipt IDs prove it is not the active run.
        settled == null && schedule.lastOutcome == null && schedule.running &&
            active.isExactRunId() && active != collection.runId -> SavedCollectionOrigin.PREVIOUS
        else -> SavedCollectionOrigin.UNVERIFIED
    }
}

internal data class SavedCollectionCoverage(
    val retainedPages: Int,
    val attemptedPages: Int,
    val duplicateExcerpts: Int,
    val unreadablePages: Int,
    val unavailableHosts: Int
)

/** Counts describe the displayed saved collection, not the current run or the quality of its evidence. */
internal fun MobileResearchDetailsDto.savedCollectionCoverage(displayed: ResearchScheduleCollectionDto): SavedCollectionCoverage? {
    if (displayed !== lastCollection || displayed.runId == overview.schedule.activeRunId ||
        savedCollectionOrigin() !in setOf(SavedCollectionOrigin.LATEST_SETTLED, SavedCollectionOrigin.PREVIOUS))
        return null

    val scope = overview.schedule.approval.scope
    val batch = displayed.result
    val retained = batch.pages.size
    val attempted = batch.attemptedPages
    // Same partition as the Core store. Hosts without usable discovery are a separate count.
    if (attempted !in 0..scope.maxPages || retained > attempted ||
        batch.duplicateExcerpts !in 0..attempted || batch.unreadablePages !in 0..attempted ||
        batch.unavailableHosts !in 0..scope.approvedHosts.size ||
        attempted.toLong() != retained.toLong() + batch.duplicateExcerpts + batch.unreadablePages)
        return null
    return SavedCollectionCoverage(retained, attempted, batch.duplicateExcerpts, batch.unreadablePages, batch.unavailableHosts)
}

/**
 * Older Core uses draft_ready for any completed run with a draft recipe.
 * Only the exact latest authorized draft receipt can establish that a draft exists.
 */
internal fun MobileResearchDetailsDto.latestRunOutcomeLabel(): Int? = when (overview.schedule.lastOutcome) {
    "collected" -> R.string.research_schedule_result_collected
    "draft_ready" -> if (savedCollectionOrigin() == SavedCollectionOrigin.LATEST_SETTLED &&
        sharedDraft()?.outcome == "ready") R.string.research_schedule_result_draft
        else R.string.research_schedule_result_draft_unconfirmed
    "draft_finished" -> R.string.research_schedule_result_draft_unconfirmed
    "failed" -> R.string.research_schedule_result_failed
    "interrupted" -> R.string.research_schedule_result_interrupted
    else -> null
}

internal fun String.savedCollectionTime(): OffsetDateTime? =
    if (length in 20..40) runCatching { OffsetDateTime.parse(this) }.getOrNull() else null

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

internal enum class SavedDraftStage(val requestedRole: String) {
    EXTRACTION("standard"), SYNTHESIS("reasoning"), DESIGN("coding")
}

internal data class SavedDraftStageReceipt(
    val modelFile: String,
    val route: ResearchStageRouteDto,
    val usedStandardFallback: Boolean
)

/** Trace describes only this shared saved draft, never the active run or a general runtime capability. */
internal fun MobileResearchDetailsDto.savedDraftStageReceipt(
    displayed: ResearchSavedDraftDto,
    stage: SavedDraftStage,
    displayedIdea: ResearchDraftIdeaDto? = null
): SavedDraftStageReceipt? {
    val schedule = overview.schedule
    val activeRun = schedule.activeRunId
    val activeRunCoherent = if (schedule.running) activeRun.isExactRunId() else activeRun == null
    if (displayed !== sharedDraft() || displayed.outcome != "ready" ||
        !activeRunCoherent || displayed.runId == activeRun) return null
    when (savedCollectionOrigin()) {
        SavedCollectionOrigin.PREVIOUS -> Unit
        SavedCollectionOrigin.LATEST_SETTLED -> if (schedule.lastOutcome != "draft_ready") return null
        else -> return null
    }
    val (model, route, fallback) = when (stage) {
        SavedDraftStage.EXTRACTION -> Triple(displayed.extractionModel, displayed.extractionRoute, displayed.extractionUsedFallback)
        SavedDraftStage.SYNTHESIS -> Triple(displayed.synthesisModel, displayed.synthesisRoute, displayed.synthesisUsedFallback)
        SavedDraftStage.DESIGN -> {
            val idea = displayedIdea ?: return null
            val design = idea.design ?: return null
            if (displayed.ideas?.none { it === idea } != false || !displayed.printableDesignRequested ||
                design.kind != "local_model" || !design.isDisplayable()) return null
            Triple(design.modelFile, design.route, design.usedStandardFallback)
        }
    }
    if (model == null || model.length !in 6..255 || model != model.trim() ||
        !model.endsWith(".gguf", ignoreCase = true) ||
        model.codePoints().anyMatch { point ->
            point == '/'.code || point == '\\'.code || point == ':'.code || Character.isISOControl(point) ||
                when (Character.getType(point)) {
                    Character.FORMAT.toInt(), Character.SURROGATE.toInt(),
                    Character.LINE_SEPARATOR.toInt(), Character.PARAGRAPH_SEPARATOR.toInt() -> true
                    else -> false
                }
        } ||
        route == null || route.requestedRole != stage.requestedRole ||
        route.resolvedRole !in setOf("standard", "reasoning", "coding", "fast") ||
        route.runtimeBackend !in setOf("text-cuda", "text-vulkan") ||
        (fallback && route.resolvedRole != "standard")) return null

    return SavedDraftStageReceipt(model, route, fallback)
}

internal data class PhoneSourceProvenance(
    val url: String?,
    val retrieved: OffsetDateTime?,
    val declaredDay: LocalDate?,
    val declaredInstant: OffsetDateTime?
)

internal data class PhoneCitationProvenance(val evidenceNumber: Int, val sourceNumber: Int,
    val literalQuote: String, val source: PhoneSourceProvenance)

private val exactPublicationDay = Regex("[0-9]{4}-[0-9]{2}-[0-9]{2}")
private val exactObservationTimestamp =
    Regex("[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.][0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})")

private fun String.exactObservationTime(): OffsetDateTime? =
    takeIf { length in 20..40 && !endsWith("-00:00") && exactObservationTimestamp.matches(it) }
        ?.savedCollectionTime()?.takeIf { it.year >= 1900 }

internal fun ResearchSchedulePageDto.reviewProvenance(approvedHosts: List<String>): PhoneSourceProvenance {
    val safeUrl = url.takeIf { literal ->
        literal.length in 1..8192 && literal.isWellFormedUtf16() &&
            literal.none { ch -> ch.isISOControl() || ch.isWhitespace() || ch.category == CharCategory.FORMAT }
    }
        ?.let { literal ->
            runCatching { URI(literal) }.getOrNull()?.let { parsed ->
                literal.takeIf {
                    parsed.scheme == "https" && parsed.host != null && parsed.rawUserInfo == null &&
                        parsed.rawFragment == null && parsed.port in setOf(-1, 443) &&
                        approvedHosts.any { host -> host.equals(parsed.host, ignoreCase = true) }
                }
            }
        }
    val observed = retrievedUtc.exactObservationTime()
    val observedDay = observed?.withOffsetSameInstant(ZoneOffset.UTC)?.toLocalDate()
    val publication = declaredPublication
    val knownDay = publication?.value?.takeIf {
        publication.precision == "date" && observedDay != null && it.length == 10 && exactPublicationDay.matches(it)
    }?.let { runCatching { LocalDate.parse(it) }.getOrNull() }
        ?.takeIf { it.year >= 1900 && observedDay != null && !it.isAfter(observedDay) }
    val knownMoment = publication?.value?.takeIf { publication.precision == "instant" }
        ?.exactObservationTime()?.takeIf { observed != null && !it.isAfter(observed) }
    return PhoneSourceProvenance(safeUrl, observed, knownDay, knownMoment)
}

internal fun MobileResearchDetailsDto.citationProvenance(displayed: ResearchSavedDraftDto,
    idea: ResearchDraftIdeaDto): List<PhoneCitationProvenance>? {
    if (sharedDraft() !== displayed || !displayed.runId.isExactRunId() ||
        displayed.ideas?.any { it === idea } != true) return null
    val collection = lastCollection ?: return null
    val quotes = displayed.evidence ?: return null
    val hosts = overview.schedule.approval.scope.approvedHosts
    return idea.evidenceIds.map { id ->
        val quote = quotes.getOrNull(id - 1) ?: return null
        val source = collection.result.pages.getOrNull(quote.sourceIndex - 1) ?: return null
        if (!source.excerpt.contains(quote.quote)) return null
        PhoneCitationProvenance(id, quote.sourceIndex, quote.quote, source.reviewProvenance(hosts))
    }
}

internal data class SharedSocialFields(val hook: String, val body: String, val callToAction: String)

/** Project only the exact existing shared wire text. Legacy or mixed rows keep the original display. */
internal fun MobileResearchDetailsDto.sharedSocialFields(): List<SharedSocialFields>? {
    val draft = sharedDraft() ?: return null
    if (draft.outcome != "ready" || !draft.socialDraftOnly) return null
    return draft.ideas.orEmpty().map { row ->
        if (row.idea.length !in 5..357) return null
        // The server disallows line breaks in each field and joins them with exactly two LFs.
        val fields = row.idea.split('\n', limit = 4)
        if (fields.size != 3 || !fields[0].isSocialField(65) || !fields[1].isSocialField(230) ||
            !fields[2].isSocialField(60)) return null
        SharedSocialFields(fields[0], fields[1], fields[2])
    }
}

private fun String.isSocialField(max: Int): Boolean {
    if (length !in 1..max || isBlank() || contains("://") || contains("www.", ignoreCase = true) || contains('@'))
        return false
    var i = 0
    while (i < length) {
        val point = Character.codePointAt(this, i)
        // Reject malformed UTF-16, hidden formatting and alternate line separators.
        when (Character.getType(point)) {
            Character.CONTROL.toInt(), Character.FORMAT.toInt(), Character.SURROGATE.toInt(),
            Character.LINE_SEPARATOR.toInt(), Character.PARAGRAPH_SEPARATOR.toInt() -> return false
        }
        i += Character.charCount(point)
    }
    return true
}

internal data class ResearchProposalForm(
    val privateGoal: String = "",
    val publicQuery: String = "",
    val hostList: String = "",
    val interval: String = "1440",
    val pages: String = "4",
    val ideas: String = "5"
) {
    fun request(requestId: UUID): SubmitResearchProposalDto? {
        val phrase = publicQuery.trim()
        if (privateGoal.isBlank() || privateGoal.length > 1024 ||
            privateGoal.any { it.isISOControl() && it !in "\r\n\t" } ||
            !privateGoal.isWellFormedUtf16() || phrase.length !in 1..240 ||
            phrase.any(Char::isISOControl) || !phrase.isWellFormedUtf16()) return null
        val hosts = hostList.split(',', '\n').map { it.trim().lowercase(Locale.ROOT) }
        if (hosts.size !in 1..3 || hosts.distinct().size != hosts.size || hosts.any { !isHostname(it) }) return null
        return SubmitResearchProposalDto(
            requestId.toString(),
            ResearchSourceScopeDto(phrase, hosts, pages.readIn(1..6) ?: return null),
            interval.readIn(60..43_200) ?: return null,
            privateGoal,
            ideas.readIn(1..10) ?: return null
        )
    }

    private fun isHostname(host: String): Boolean {
        if (host.length !in 3..253 || host == "home.arpa" || host.endsWith(".home.arpa")) return false
        val labels = host.split('.')
        val tld = labels.last()
        return labels.size >= 2 && tld !in setOf("local", "internal", "localhost") &&
            tld.all { it in 'a'..'z' } && labels.all { label ->
                label.length in 1..63 && !label.startsWith('-') && !label.endsWith('-') &&
                    label.all { it in 'a'..'z' || it in '0'..'9' || it == '-' }
            }
    }

    private fun String.readIn(range: IntRange): Int? =
        takeIf { length in 1..5 && all { it in '0'..'9' } }?.toIntOrNull()?.takeIf { it in range }


}

private fun String.isWellFormedUtf16(): Boolean {
    var i = 0
    while (i < length) {
        val first = this[i++]
        if (first.isLowSurrogate()) return false
        if (first.isHighSurrogate() && (i == length || !this[i++].isLowSurrogate())) return false
    }
    return true
}
