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
        val publish = list.indexOf("copy(conversations = conversations, isLoadingList = false)")
        org.junit.Assert.assertTrue(decode >= 0 && ownership > decode && publish > ownership)
    }

    @Test fun noEligibleRowsProducesAnEmptyShelf() {
        assertEquals(emptyList<ConversationSummary>(), read())
        assertEquals(emptyList<ConversationSummary>(), read(row("hidden", ""","isIncognito":true""")))
    }
}
