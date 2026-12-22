package com.parux.android.ui.goals

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Card
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.parux.android.R
import com.parux.android.core.network.MobileResearchDetailsDto
import com.parux.android.core.network.ResearchScheduleOverviewDto
import com.parux.android.core.network.ResearchSavedDraftDto
import java.util.UUID
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

@Composable
internal fun ResearchScheduleSection(controller: ResearchScheduleController) {
    // Retained callbacks belong to the displayed state, not the latest PC
    // selected after this composition. In particular, never retarget a form.
    val state = controller.state.collectAsState().value
    var proposing by remember(state.pcNonce) { mutableStateOf(false) }
    Card(Modifier.fillMaxWidth().padding(top = 12.dp)) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Text(stringResource(R.string.research_schedule_title), style = MaterialTheme.typography.titleMedium)
            Text(stringResource(R.string.research_schedule_caption), style = MaterialTheme.typography.bodySmall)
            if (state.busy) LinearProgressIndicator(Modifier.fillMaxWidth())
            state.message?.let { Text(it, style = MaterialTheme.typography.bodySmall) }
            when {
                !state.paired -> Text(stringResource(R.string.research_schedule_pair))
                state.loaded && state.entries.isEmpty() -> Text(stringResource(R.string.research_schedule_empty))
            }
            if (state.paired)
                TextButton(onClick = controller::refresh, enabled = !state.busy) { Text(stringResource(R.string.research_schedule_refresh)) }
            if (state.paired)
                TextButton(onClick = { proposing = true }, enabled = !state.busy) {
                    Text(stringResource(R.string.research_proposal_new))
                }
            state.pendingProposal?.let {
                Text(stringResource(R.string.research_proposal_received, localTime(it.expiresUtc)),
                    style = MaterialTheme.typography.bodySmall)
            }
            val displayedInventory = state
            for (entry in displayedInventory.entries) {
                TextButton(onClick = { controller.open(entry, displayedInventory.pcNonce) }, enabled = !displayedInventory.busy) {
                    Column {
                        Text(entry.schedule.approval.scope.searchPhrase)
                        Text(scheduleStatus(entry.schedule), style = MaterialTheme.typography.bodySmall)
                    }
                }
            }
        }
    }

    if (proposing) {
        ResearchProposalDialog(state, onClose = { proposing = false },
            onSubmit = controller.proposalSubmitter(state.pcNonce))
    }

    val visibleReview = state
    visibleReview.details?.let { details ->
        val reviewNonce = visibleReview.reviewNonce
        val schedule = details.overview.schedule
        val approval = schedule.approval
        var confirmEnable by remember(reviewNonce) { mutableStateOf(false) }
        if (confirmEnable) {
            AlertDialog(
                onDismissRequest = { confirmEnable = false },
                title = { Text(stringResource(R.string.research_schedule_enable)) },
                text = { Text(stringResource(if (schedule.localDraft) R.string.research_schedule_confirm_draft
                    else R.string.research_schedule_confirm)) },
                confirmButton = {
                    TextButton(onClick = { confirmEnable = false; controller.setEnabled(details, reviewNonce, true) }, enabled = !state.busy) {
                        Text(stringResource(R.string.research_schedule_enable))
                    }
                },
                dismissButton = { TextButton(onClick = { confirmEnable = false }) { Text(stringResource(R.string.research_schedule_close)) } }
            )
        } else {
            AlertDialog(
                onDismissRequest = controller::closeDetails,
                title = { Text(approval.scope.searchPhrase) },
                text = {
                    Column(
                        Modifier.heightIn(max = 430.dp).verticalScroll(rememberScrollState()),
                        verticalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Text(approval.scope.approvedHosts.joinToString(", "))
                        Text(stringResource(R.string.research_schedule_cadence, approval.intervalMinutes, approval.scope.maxPages))
                        Text(scheduleStatus(schedule))
                        schedule.nextDueUtc?.let { Text(stringResource(R.string.research_schedule_next, localTime(it))) }
                        if (!details.overview.canChangeSchedule) Text(stringResource(R.string.research_schedule_viewer))
                        else if (details.reviewedPolicyVersion != 1)
                            Text(stringResource(R.string.research_schedule_review_needs_core))
                        state.message?.let { Text(it) }
                        if (state.busy) LinearProgressIndicator(Modifier.fillMaxWidth())
                        if (details.overview.canChangeSchedule && schedule.running &&
                            schedule.activeRunId != null && !schedule.stopRequested)
                            TextButton(onClick = { controller.stopActiveRun(details, reviewNonce) },
                                enabled = !state.busy || state.stopCanPreemptRead) {
                                Text(stringResource(R.string.research_schedule_stop))
                            }
                        if (schedule.canCheckRun())
                            TextButton(onClick = { controller.checkRun(details, reviewNonce) }, enabled = !state.busy) {
                                Text(stringResource(R.string.research_schedule_check_run))
                            }
                        if (schedule.canRefreshDetails())
                            TextButton(onClick = { controller.refreshDetails(details) }, enabled = !state.busy) {
                                Text(stringResource(R.string.research_schedule_refresh_details))
                            }
                        details.latestRunOutcomeLabel()?.let { Text(stringResource(it)) }
                        if (schedule.localDraft && !details.overview.canReadDraft)
                            Text(stringResource(R.string.research_schedule_draft_not_shared))
                        details.lastCollection?.let { collection ->
                            val sourceLabel = when (details.savedCollectionOrigin()) {
                                SavedCollectionOrigin.LATEST_SETTLED -> R.string.research_schedule_sources_latest
                                SavedCollectionOrigin.PREVIOUS -> R.string.research_schedule_sources_previous
                                else -> R.string.research_schedule_sources_unverified
                            }
                            val savedTime = collection.savedUtc.savedCollectionTime()?.let {
                                it.atZoneSameInstant(ZoneId.systemDefault())
                                    .format(DateTimeFormatter.ofLocalizedDateTime(FormatStyle.SHORT))
                            } ?: stringResource(R.string.research_schedule_saved_time_unknown)
                            Text(stringResource(sourceLabel, savedTime), style = MaterialTheme.typography.titleSmall)
                            details.savedCollectionCoverage(collection)?.let { coverage ->
                                Text(stringResource(R.string.research_schedule_saved_coverage,
                                    coverage.retainedPages, coverage.attemptedPages), style = MaterialTheme.typography.bodySmall)
                                if (coverage.duplicateExcerpts > 0 || coverage.unreadablePages > 0)
                                    Text(stringResource(R.string.research_schedule_saved_exclusions,
                                        coverage.duplicateExcerpts, coverage.unreadablePages), style = MaterialTheme.typography.bodySmall)
                                if (coverage.unavailableHosts > 0)
                                    Text(stringResource(R.string.research_schedule_unavailable_hosts,
                                        coverage.unavailableHosts), style = MaterialTheme.typography.bodySmall)
                            }
                            details.sharedDraft()?.let { draft ->
                                key(state.pcNonce, state.reviewNonce, draft.runId) {
                                    SharedDraft(details, draft, details.sharedSocialFields())
                                }
                            }
                            for ((index, page) in collection.result.pages.withIndex()) {
                                val source = page.reviewProvenance(approval.scope.approvedHosts)
                                Text(stringResource(R.string.research_schedule_source_heading, index + 1,
                                    source.url?.let { page.title.ifBlank { it } }
                                        ?: stringResource(R.string.research_schedule_citation_source_unavailable)),
                                    style = MaterialTheme.typography.titleSmall)
                                SourceProvenance(source)
                                if (page.truncated) Text(stringResource(R.string.research_schedule_truncated))
                                Text(page.excerpt)
                            }
                        }
                    }
                },
                confirmButton = {
                    if (details.reviewedPolicyChange(!schedule.enabled) != null)
                        TextButton(onClick = {
                            if (schedule.enabled) controller.setEnabled(details, reviewNonce, false) else confirmEnable = true
                        }, enabled = !state.busy) {
                            Text(stringResource(if (schedule.enabled) R.string.research_schedule_pause else R.string.research_schedule_enable))
                        }
                },
                dismissButton = {
                    TextButton(onClick = controller::closeDetails, enabled = !state.busy) {
                        Text(stringResource(R.string.research_schedule_close))
                    }
                }
            )
        }
    }
}

@Composable
private fun ResearchProposalDialog(
    state: ResearchScheduleUiState,
    onClose: () -> Unit,
    onSubmit: (ResearchProposalForm) -> Unit
) {
    var form by remember { mutableStateOf(ResearchProposalForm()) }
    var sent by remember { mutableStateOf(false) }
    val canEdit = !sent && !state.busy
    val valid = remember(form) { form.request(UUID(0L, 1L)) != null }
    AlertDialog(
        onDismissRequest = { if (!state.busy) onClose() },
        title = { Text(stringResource(R.string.research_proposal_new)) },
        text = {
            Column(
                Modifier.heightIn(max = 430.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                if (state.busy) LinearProgressIndicator(Modifier.fillMaxWidth())
                if (sent) {
                    state.proposalMessage?.let { Text(it) }
                    state.pendingProposal?.let {
                        Text(stringResource(R.string.research_proposal_received, localTime(it.expiresUtc)))
                    }
                } else {
                    Text(stringResource(R.string.research_proposal_intro))
                    OutlinedTextField(form.privateGoal, { if (it.length <= 1024) form = form.copy(privateGoal = it) },
                        Modifier.fillMaxWidth(), enabled = canEdit, maxLines = 4,
                        label = { Text(stringResource(R.string.research_proposal_goal)) })
                    OutlinedTextField(form.publicQuery, { if (it.length <= 240) form = form.copy(publicQuery = it) },
                        Modifier.fillMaxWidth(), enabled = canEdit, singleLine = true,
                        label = { Text(stringResource(R.string.research_proposal_query)) })
                    OutlinedTextField(form.hostList, { if (it.length <= 765) form = form.copy(hostList = it) },
                        Modifier.fillMaxWidth(), enabled = canEdit, maxLines = 3,
                        label = { Text(stringResource(R.string.research_proposal_hosts)) })
                    OutlinedTextField(form.interval, { if (it.length <= 5) form = form.copy(interval = it) },
                        Modifier.fillMaxWidth(), enabled = canEdit, singleLine = true,
                        label = { Text(stringResource(R.string.research_proposal_interval)) })
                    OutlinedTextField(form.pages, { if (it.length <= 1) form = form.copy(pages = it) },
                        Modifier.fillMaxWidth(), enabled = canEdit, singleLine = true,
                        label = { Text(stringResource(R.string.research_proposal_pages)) })
                    OutlinedTextField(form.ideas, { if (it.length <= 2) form = form.copy(ideas = it) },
                        Modifier.fillMaxWidth(), enabled = canEdit, singleLine = true,
                        label = { Text(stringResource(R.string.research_proposal_ideas)) })
                    if (!valid) Text(stringResource(R.string.research_proposal_check), style = MaterialTheme.typography.bodySmall)
                }
            }
        },
        confirmButton = {
            if (!sent) TextButton(onClick = {
                if (!sent) {
                    sent = true
                    onSubmit(form)
                    form = ResearchProposalForm()
                }
            }, enabled = valid && canEdit) { Text(stringResource(R.string.research_proposal_send)) }
        },
        dismissButton = {
            TextButton(onClick = onClose, enabled = !state.busy) {
                Text(stringResource(R.string.research_schedule_close))
            }
        }
    )
}

@Composable
private fun SavedStageTrace(label: Int, unconfirmed: Int, receipt: SavedDraftStageReceipt?) {
    if (receipt == null) {
        Text(stringResource(unconfirmed), style = MaterialTheme.typography.bodySmall)
        return
    }
    val route = receipt.route
    val backend = if (route.runtimeBackend == "text-cuda") "CUDA" else "Vulkan"
    Text(stringResource(label, receipt.modelFile) + " · " +
        stringResource(R.string.research_schedule_draft_route, route.requestedRole, route.resolvedRole, backend) +
        if (receipt.usedStandardFallback) " " + stringResource(R.string.research_schedule_draft_fallback) else "")
}

@Composable
private fun SharedDraft(details: MobileResearchDetailsDto, draft: ResearchSavedDraftDto, socialFields: List<SharedSocialFields>?) {
    val label = when (draft.outcome) {
        "ready" -> R.string.research_schedule_draft_review
        "no_evidence" -> R.string.research_schedule_draft_no_evidence
        "model_unavailable" -> R.string.research_schedule_draft_model_unavailable
        else -> R.string.research_schedule_draft_rejected
    }
    Text(stringResource(label), style = MaterialTheme.typography.titleSmall)
    if (draft.outcome != "ready") return
    if (draft.socialDraftOnly)
        Text(stringResource(R.string.research_schedule_social_draft_only), style = MaterialTheme.typography.bodySmall)
    SavedStageTrace(R.string.research_schedule_draft_extraction,
        R.string.research_schedule_draft_extraction_unconfirmed,
        details.savedDraftStageReceipt(draft, SavedDraftStage.EXTRACTION))
    SavedStageTrace(R.string.research_schedule_draft_synthesis,
        R.string.research_schedule_draft_synthesis_unconfirmed,
        details.savedDraftStageReceipt(draft, SavedDraftStage.SYNTHESIS))
    val evidence = draft.evidence.orEmpty()
    draft.ideas.orEmpty().forEachIndexed { index, idea ->
        val fields = socialFields?.getOrNull(index)
        if (fields == null) {
            Text("${index + 1}. ${idea.idea}", style = MaterialTheme.typography.titleSmall)
        } else {
            Text(stringResource(R.string.research_schedule_social_post, index + 1),
                style = MaterialTheme.typography.titleSmall)
            SelectableSocialField(R.string.research_schedule_social_hook, fields.hook)
            SelectableSocialField(R.string.research_schedule_social_body, fields.body)
            SelectableSocialField(R.string.research_schedule_social_cta, fields.callToAction)
        }
        Text(stringResource(R.string.research_schedule_draft_uncertainty, idea.uncertainty))
        idea.citedHostCount?.takeIf { it in 1..4 }?.let { count ->
            Text(if (count == 1) stringResource(R.string.research_schedule_one_cited_site)
                else stringResource(R.string.research_schedule_multiple_cited_hosts, count))
        }
        idea.design?.let { design ->
            if (design.kind == "reference_template" && design.isDisplayable()) {
                Text(stringResource(R.string.research_schedule_design_template))
            } else if (draft.printableDesignRequested) {
                SavedStageTrace(R.string.research_schedule_design_model,
                    R.string.research_schedule_design_model_unconfirmed,
                    details.savedDraftStageReceipt(draft, SavedDraftStage.DESIGN, idea))
            }
        }
        if (draft.printableDesignRequested && !idea.printablePairRecorded)
            Text(stringResource(R.string.research_schedule_design_no_pair))
        val citations = details.citationProvenance(draft, idea)
        if (citations != null) {
            citations.forEach { citation ->
                Text(stringResource(R.string.research_schedule_inline_citation, citation.evidenceNumber,
                    citation.sourceNumber, citation.literalQuote), style = MaterialTheme.typography.bodySmall)
                SourceProvenance(citation.source)
            }
        } else {
            // Older unverified run receipts retain their literal already-shared
            // quote only; they cannot establish inline source provenance.
            idea.evidenceIds.forEach { id ->
                evidence.getOrNull(id - 1)?.let { quote ->
                    Text(stringResource(R.string.research_schedule_inline_citation, id, quote.sourceIndex, quote.quote),
                        style = MaterialTheme.typography.bodySmall)
                }
            }
            Text(stringResource(R.string.research_schedule_citation_source_unavailable), style = MaterialTheme.typography.bodySmall)
        }
    }
}

@Composable
private fun SourceProvenance(source: PhoneSourceProvenance) {
    Text(source.url ?: stringResource(R.string.research_schedule_citation_source_unavailable),
        style = MaterialTheme.typography.bodySmall)
    Text(source.retrieved?.let { stringResource(R.string.research_schedule_retrieved, localTime(it.toString())) }
        ?: stringResource(R.string.research_schedule_retrieval_unknown), style = MaterialTheme.typography.bodySmall)
    val declared = source.declaredDay?.toString() ?: source.declaredInstant?.let { localTime(it.toString()) }
    Text(declared?.let { stringResource(R.string.research_schedule_publication_declared, it) }
        ?: stringResource(R.string.research_schedule_publication_unknown), style = MaterialTheme.typography.bodySmall)
}

@Composable
private fun SelectableSocialField(label: Int, value: String) {
    Text(stringResource(label), style = MaterialTheme.typography.labelMedium)
    SelectionContainer { Text(value) }
}

@Composable
private fun scheduleStatus(schedule: ResearchScheduleOverviewDto): String = stringResource(schedule.statusLabel())

private fun localTime(value: String): String = runCatching {
    OffsetDateTime.parse(value).atZoneSameInstant(ZoneId.systemDefault())
        .format(DateTimeFormatter.ofLocalizedDateTime(FormatStyle.SHORT))
}.getOrDefault(value)
