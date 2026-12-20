package com.parux.android.core.network

import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Test

class RetainedConversationSummariesTest {
    private val json = Json { ignoreUnknownKeys = true }

    private fun row(id: String, extra: String = "") =
        """{"id":"$id","title":"Title $id","createdUtc":"created","updatedUtc":"updated"$extra}"""

    private fun read(vararg rows: String) =
        json.decodeFromString<RetainedConversationSummaries>(rows.joinToString(",", "[", "]")).rows

    @Test fun canonicalLegacyAndExplicitOrdinaryRowsStayInOrderWithUnrelatedExtensions() {
        val ordinary = read(row("before", ""","future":{"IsIncognito":true}"""), row("after", ""","isIncognito":false"""))
        assertEquals(listOf("before", "after"), ordinary.map { it.id })
        assertEquals("Title before", ordinary.first().title)
        assertEquals("updated", ordinary.last().updatedUtc)
    }

    @Test fun detectedPrivateRowsNeverReachTheShelfEvenBesideOrdinaryRows() {
        val ordinary = read(row("before"), row("hidden", ""","isIncognito":true"""), row("after"))
        assertEquals(listOf("before", "after"), ordinary.map { it.id })
    }

    @Test fun aliasRepeatedAndNonBooleanPrivacyMarkersCannotMasqueradeAsOrdinary() {
        for (marker in listOf(
            ""","IsIncognito":false""", ""","ISINCOGNITO":true""",
            ""","isIncognito":true,"isIncognito":false""", ""","isIncognito":false,"isIncognito":false""",
            ""","isIncognit\u006f":true""", ""","isIncognito":"false"""", ""","isIncognito":null""", ""","isIncognito":{}""",
        )) assertEquals(listOf("after"), read(row("hidden", marker), row("after")).map { it.id })
    }

    @Test fun ambiguousDisplayFieldsCannotPublishAConflictingSummary() {
        for (member in listOf(""","id":"other"""", ""","Title":"other"""")) {
            assertEquals(listOf("ordinary"), read(row("hidden", member), row("ordinary")).map { it.id })
        }
    }

    @Test fun exactPrivateOrIneligibleDuplicatesWithdrawEveryMatchingShelfRow() {
        for (marker in listOf(""","isIncognito":true""", ""","IsIncognito":false""", ""","id":"other"""")) {
            for (privateFirst in listOf(false, true)) {
                val pair = listOf(row("duplicate"), row("duplicate", marker)).let {
                    if (privateFirst) it.reversed() else it
                }
                assertEquals(listOf("before", "after"),
                    read(row("before"), pair.first(), row("after"), pair.last()).map { it.id })
            }
        }
        assertEquals(listOf("before"), read(row("before"), row("duplicate"), """{"id":"duplicate"}""").map { it.id })
    }

    @Test fun exactIdenticalOrdinaryRepeatsKeepFirstOrderButConflictingRowsStayAbsent() {
        assertEquals(listOf("one", "two"), read(row("one"), row("two"), row("one")).map { it.id })
        val changed = row("one").replace("Title one", "Updated title")
        assertEquals(listOf("two"), read(row("one"), row("two"), changed, row("one")).map { it.id })
    }

    @Test fun desktopCompactAndAndroidDashedUuidCollisionsDoNotRewriteTheRoute() {
        val compact = "f1b7291ae72440c88f1108de928bde20"
        val dashed = "f1b7291a-e724-40c8-8f11-08de928bde20"
        for (variant in listOf(dashed, dashed.uppercase(), "{$dashed}", "($dashed)")) {
            assertEquals(listOf("ordinary"), read(row(compact), row("ordinary"),
                row(variant, ""","isIncognito":true""")).map { it.id })
        }
        assertEquals(listOf(dashed.uppercase()), read(row(dashed.uppercase())).map { it.id })
        assertEquals(listOf("ordinary"), read(row("Case"), row("case"), row("ordinary")).map { it.id })
    }

    @Test fun benignRefreshPreservesOnlyContinuouslyAdmittedRowIdentity() {
        val first = reconcileRetainedHistoryRows(emptyList(), read(row("one"), row("two")))
        val updated = row("two").replace("Title two", "Updated title")
        val unrelatedChange = reconcileRetainedHistoryRows(first, read(updated, row("one")))
        org.junit.Assert.assertSame(first.first(), unrelatedChange.last())
        org.junit.Assert.assertNotSame(first.last(), unrelatedChange.first())
        val removed = reconcileRetainedHistoryRows(unrelatedChange, read(updated))
        val returned = reconcileRetainedHistoryRows(removed, read(updated, row("one")))
        org.junit.Assert.assertNotSame(first.first(), returned.last())
        org.junit.Assert.assertNotEquals(first.first(), returned.last())
        org.junit.Assert.assertSame(removed.first(), returned.first())
    }

    @Test fun sameValueReappearanceIsNotEqualEvenWhenAStateFlowCollectorMissesWithdrawal() {
        val raw = read(row("one"))
        val before = reconcileRetainedHistoryRows(emptyList(), raw)
        val state = kotlinx.coroutines.flow.MutableStateFlow(before)
        state.value = reconcileRetainedHistoryRows(state.value, emptyList())
        val after = reconcileRetainedHistoryRows(state.value, raw)
        state.value = after
        org.junit.Assert.assertNotEquals(before, state.value)
        org.junit.Assert.assertSame(after.first(), state.value.single())
        org.junit.Assert.assertNotSame(before.first(), state.value.single())
    }

    @Test fun sharedShelfCallbacksCarryTheOriginalAdmittedRowToEachDispatchBoundary() {
        val root = "src/PaRuX.Android/app/src/main/java/com/parux/android/ui/chat"
        fun source(path: String) = generateSequence(java.io.File(".").absoluteFile) { it.parentFile }
            .map { java.io.File(it, "$root/$path") }.first { it.isFile }.readText()
        val vm = source("ChatViewModel.kt")
        val screen = source("ChatScreen.kt")
        org.junit.Assert.assertTrue(vm.contains("!_state.value.incognito && _state.value.conversations.any { it === target }"))
        for ((operation, call) in listOf("open" to "get", "rename" to "rename", "delete" to "delete")) {
            val callback = vm.substringAfter("internal fun ${operation}Conversation(").substringBefore("\n    }")
            org.junit.Assert.assertTrue(callback.startsWith("target: RetainedHistoryRow"))
            org.junit.Assert.assertTrue(callback.indexOf("!scope.isCurrent() || !ownsHistoryRow(target)") in
                0 until callback.indexOf("historyPersistence.afterPendingWrites"))
            org.junit.Assert.assertTrue(callback.substringAfter("historyPersistence.afterPendingWrites")
                .substringBefore("client.api.${call}Conversation").contains("canApply()"))
            org.junit.Assert.assertTrue(callback.substringBefore("historyPersistence.afterPendingWrites")
                .substringAfter("fun canApply()").contains("ownsHistoryRow(target)") ||
                callback.substringBefore("fun canApply()").contains("&& ownsHistoryRow(target) &&"))
            org.junit.Assert.assertTrue(screen.contains("viewModel.${operation}Conversation(target"))
        }
        org.junit.Assert.assertTrue(screen.contains("onSelect(conversation)"))
        org.junit.Assert.assertTrue(screen.contains("onRename(target, draft)"))
        org.junit.Assert.assertTrue(screen.contains("onDelete(target)"))
        org.junit.Assert.assertTrue(screen.contains("var draft by remember(target)"))
    }

    @Test fun onlyAdmittedSummariesArePublishedDuringTheCurrentOrdinaryVisit() {
        val root = "src/PaRuX.Android/app/src/main/java/com/parux/android"
        fun source(path: String) = generateSequence(java.io.File(".").absoluteFile) { it.parentFile }
            .map { java.io.File(it, "$root/$path") }.first { it.isFile }.readText()
        val api = source("core/network/PaRuXApi.kt")
        org.junit.Assert.assertTrue(api.contains("suspend fun listConversations(): RetainedConversationSummaries"))
        val list = source("ui/chat/ChatViewModel.kt").substringAfter("fun refreshConversationList()")
            .substringBefore("fun refreshProjects()")
        val decode = list.indexOf("scope.onCurrentRoute { it.api.listConversations() }?.rows")
        val ownership = list.indexOf("scope.isCurrent() && currentCoroutineContext().isActive")
        val reconcile = list.indexOf("reconcileRetainedHistoryRows(state.conversations, admitted)")
        val publish = list.indexOf("copy(conversations = conversations, isLoadingList = false)")
        org.junit.Assert.assertTrue(decode >= 0 && ownership > decode && reconcile > ownership && publish > reconcile)
    }

    @Test fun noEligibleRowsProducesAnEmptyShelf() {
        assertEquals(emptyList<ConversationSummary>(), read())
        assertEquals(emptyList<ConversationSummary>(), read(row("hidden", ""","isIncognito":true""")))
    }
}
