package com.parux.android.ui.goals

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Card
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.parux.android.R
import com.parux.android.core.network.ResearchScheduleOverviewDto
import com.parux.android.core.network.ResearchSavedDraftDto
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

@Composable
internal fun ResearchScheduleSection(controller: ResearchScheduleController) {
    val state by controller.state.collectAsState()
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
            for (entry in state.entries) {
                TextButton(onClick = { controller.open(entry.schedule.approval.revision) }, enabled = !state.busy) {
                    Column {
                        Text(entry.schedule.approval.scope.searchPhrase)
                        Text(scheduleStatus(entry.schedule), style = MaterialTheme.typography.bodySmall)
                    }
                }
            }
        }
    }

    state.details?.let { details ->
        val schedule = details.overview.schedule
        val approval = schedule.approval
        var confirmEnable by remember(state.reviewNonce) { mutableStateOf(false) }
        if (confirmEnable) {
            AlertDialog(
                onDismissRequest = { confirmEnable = false },
                title = { Text(stringResource(R.string.research_schedule_enable)) },
                text = { Text(stringResource(if (schedule.localDraft) R.string.research_schedule_confirm_draft
                    else R.string.research_schedule_confirm)) },
                confirmButton = {
                    TextButton(onClick = { confirmEnable = false; controller.setEnabled(details, true) }, enabled = !state.busy) {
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
                        state.message?.let { Text(it) }
                        if (state.busy) LinearProgressIndicator(Modifier.fillMaxWidth())
                        if (details.overview.canChangeSchedule && schedule.running &&
                            schedule.activeRunId != null && !schedule.stopRequested)
                            TextButton(onClick = { controller.stopActiveRun(details) }, enabled = !state.busy) {
                                Text(stringResource(R.string.research_schedule_stop))
                            }
                        if (schedule.running)
                            TextButton(onClick = { controller.open(approval.revision) }, enabled = !state.busy) {
                                Text(stringResource(R.string.research_schedule_check_run))
                            }
                        val outcome = when (schedule.lastOutcome) {
                            "collected" -> R.string.research_schedule_result_collected
                            "draft_ready" -> R.string.research_schedule_result_draft
                            "failed" -> R.string.research_schedule_result_failed
                            "interrupted" -> R.string.research_schedule_result_interrupted
                            else -> null
                        }
                        outcome?.let { Text(stringResource(it)) }
                        if (schedule.localDraft && !details.overview.canReadDraft)
                            Text(stringResource(R.string.research_schedule_draft_not_shared))
                        details.sharedDraft()?.let { SharedDraft(it) }
                        details.lastCollection?.let { collection ->
                            Text(stringResource(R.string.research_schedule_sources, localTime(collection.savedUtc)))
                            for ((index, page) in collection.result.pages.withIndex()) {
                                Text(stringResource(R.string.research_schedule_source_heading, index + 1,
                                    page.title.ifBlank { page.url }), style = MaterialTheme.typography.titleSmall)
                                if (page.title.isNotBlank()) Text(page.url, style = MaterialTheme.typography.bodySmall)
                                Text(stringResource(R.string.research_schedule_retrieved, localTime(page.retrievedUtc)))
                                val publication = page.declaredPublication
                                Text(if (publication == null) stringResource(R.string.research_schedule_publication_unknown)
                                    else stringResource(R.string.research_schedule_publication_declared,
                                        if (publication.precision == "instant") localTime(publication.value) else publication.value))
                                if (page.truncated) Text(stringResource(R.string.research_schedule_truncated))
                                Text(page.excerpt)
                            }
                        }
                    }
                },
                confirmButton = {
                    if (details.overview.canChangeSchedule)
                        TextButton(onClick = {
                            if (schedule.enabled) controller.setEnabled(details, false) else confirmEnable = true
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
private fun SharedDraft(draft: ResearchSavedDraftDto) {
    val label = when (draft.outcome) {
        "ready" -> R.string.research_schedule_draft_review
        "no_evidence" -> R.string.research_schedule_draft_no_evidence
        "model_unavailable" -> R.string.research_schedule_draft_model_unavailable
        else -> R.string.research_schedule_draft_rejected
    }
    Text(stringResource(label), style = MaterialTheme.typography.titleSmall)
    if (draft.outcome != "ready") return
    draft.extractionModel?.let {
        Text(stringResource(R.string.research_schedule_draft_extraction, it) +
            if (draft.extractionUsedFallback) " " + stringResource(R.string.research_schedule_draft_fallback) else "")
    }
    draft.synthesisModel?.let {
        Text(stringResource(R.string.research_schedule_draft_synthesis, it) +
            if (draft.synthesisUsedFallback) " " + stringResource(R.string.research_schedule_draft_fallback) else "")
    }
    val evidence = draft.evidence.orEmpty()
    draft.ideas.orEmpty().forEachIndexed { index, idea ->
        Text("${index + 1}. ${idea.idea}", style = MaterialTheme.typography.titleSmall)
        Text(stringResource(R.string.research_schedule_draft_uncertainty, idea.uncertainty))
        idea.evidenceIds.forEach { id ->
            evidence.getOrNull(id - 1)?.let { quote ->
                Text(stringResource(R.string.research_schedule_draft_quote, quote.sourceIndex, quote.quote),
                    style = MaterialTheme.typography.bodySmall)
            }
        }
    }
}

@Composable
private fun scheduleStatus(schedule: ResearchScheduleOverviewDto): String = stringResource(when {
    schedule.stopRequested -> R.string.research_schedule_stop_requested
    schedule.enabled && schedule.running -> R.string.research_schedule_running
    schedule.running -> R.string.research_schedule_paused_running
    schedule.enabled -> R.string.research_schedule_enabled
    else -> R.string.research_schedule_paused
})

private fun localTime(value: String): String = runCatching {
    OffsetDateTime.parse(value).atZoneSameInstant(ZoneId.systemDefault())
        .format(DateTimeFormatter.ofLocalizedDateTime(FormatStyle.SHORT))
}.getOrDefault(value)
