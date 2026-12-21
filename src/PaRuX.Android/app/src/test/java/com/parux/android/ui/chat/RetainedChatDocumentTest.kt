package com.parux.android.ui.chat

import com.parux.android.core.network.ConversationDocument
import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

class RetainedChatDocumentTest {
    private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true }
    private val dates = """"CreatedUtc":"2026-01-01T10:00:00Z","UpdatedUtc":"2026-01-01T10:00:00Z""""

    @Test
    fun legacyAndExplicitRetainedDocumentsKeepTheirOwnHistory() {
        for (marker in listOf("", ""","IsIncognito":false""")) {
            val messages = ""","Messages":[{"Role":"user","Content":"fixture","TimestampUtc":"2026-01-01T10:00:00Z","IsIncognito":true}]"""
            val parsed = read("""{"Id":"conversation",$dates$marker$messages,"Unknown":{"text":"fixture"}}""")
            assertNotNull(parsed)
            assertEquals("conversation", parsed?.id)
            assertEquals("fixture", parsed?.messages?.single()?.content)
        }
    }

    @Test
    fun privateDuplicateAliasedMalformedAndEscapedMarkersCannotOpenHistory() {
        for (marker in listOf(
            """"IsIncognito":true""",
            """"IsIncognito":null""",
            """"IsIncognito":"false"""",
            """"IsIncognito":0""",
            """"IsIncognito":{}""",
            """"isIncognito":false""",
            """"IsIncognito":true,"IsIncognito":false""",
            """"IsIncognito":false,"IsIncognito":false""",
            """"IsIncognito":false,"ISINCOGNITO":true""",
            """"IsIncognito":false,"IsIncognit\u006f":false""",
            """"IsIncognit\u006f":true""",
        )) assertNull(marker, read("""{"Id":"conversation",$dates,$marker}"""))
    }

    @Test
    fun the_outer_and_inner_ids_must_both_be_the_requested_exact_conversation() {
        val ordinary = """{"Id":"conversation",$dates}"""
        assertNull(read(ordinary, id = "replacement"))
        assertNull(read(ordinary, requested = "other"))
        assertNull(read(ordinary, requested = "", id = ""))
        assertNull(read("""{"Id":"Conversation",$dates}"""))
        assertNull(read("""{"Id":"conversation","Id":"conversation",$dates}"""))
        assertNull(read("""{"Id":"conversation","id":"other",$dates}"""))
        assertNull(read("""{"id":"conversation",$dates}"""))
        assertNull(read("""{"Id":4,$dates}"""))
        assertNull(read("""{$dates}"""))
    }

    @Test
    fun competing_message_arrays_or_consumed_metadata_never_publish_the_last_value() {
        val message = """{"Role":"user","Content":"fixture","TimestampUtc":"2026-01-01T10:00:00Z"}"""
        for (fields in listOf(
            """"Messages":[],"Messages":[$message]""",
            """"Messages":[$message],"Messages":[]""",
            """"Messages":[],"Message\u0073":[$message]""",
            """"Messages":[],"messages":[$message]""",
            """"mESSAGES":[$message]""",
            """"Title":"first","Title":"replacement"""",
            """"IsFavorite":false,"isFavorite":true""",
            """"updatedUtc":"2026-01-01T10:00:00Z"""",
        )) assertNull(fields, read("""{"Id":"conversation",$dates,$fields}"""))
    }

    @Test
    fun exact_metadata_and_unknown_nested_or_legacy_fields_still_open() {
        val opened = read("""{"Id":"conversation",$dates,"Title":"named","IsFavorite":true,
            "Messages":[],"Ext":{"messages":[],"isIncognito":true},"Extra":0,"Extra":1}""")
        assertNotNull(opened)
        assertEquals("named", opened?.title)
        assertEquals(true, opened?.isFavorite)
        assertEquals(emptyList<Any>(), opened?.messages)
    }

    @Test
    fun ambiguous_consumed_fields_in_a_saved_turn_cannot_relabel_history() {
        for (fields in listOf(
            """"Role":"user","Role":"assistant"""",
            """"Role":"user","role":"assistant"""",
            """"Role":"user","Content":"first","Conten\u0074":"replacement"""",
            """"Role":"user","content":"legacy alias"""",
            """"Role":"user","ActionPayload":"first","ActionPayload":"replacement"""",
            """"Role":"user","Attachments":[],"attachments": []""",
        )) assertNull(fields, read("""{"Id":"conversation",$dates,"Messages":[
            {$fields,"TimestampUtc":"2026-01-01T10:00:00Z"}]}"""))
    }

    @Test
    fun canonical_saved_turns_keep_order_and_ignore_unconsumed_extensions() {
        val retained = read("""{"Id":"conversation",$dates,"Messages":[
            {"Role":"user","Content":"first","TimestampUtc":"2026-01-01T10:00:00Z",
             "Extension":{"role":"fixture"},"Extra":0,"Extra":1},
            {"Role":"assistant","TimestampUtc":"2026-01-01T10:00:01Z"}
        ]}""")
        assertEquals(listOf("user", "assistant"), retained?.messages?.map { it.role })
        assertEquals(listOf("first", ""), retained?.messages?.map { it.content })
    }

    @Test
    fun malformedAndNonObjectDocumentsFailWithoutReturningPayloadDetails() {
        for (body in listOf("", "[]", "false", """{"Id":"conversation","Messages":[}""",
            """{"Id":"conversation",$dates,"Messages":[{"Role":"user"}]}""",
            """{"Id":"conversation",$dates} {}"""))
            assertNull(read(body))
    }

    @Test
    fun two_opens_in_the_same_chat_and_route_cannot_accept_the_earlier_reply() {
        val visits = RetainedChatOpenVisit()
        val firstA = visits.begin()
        val pickB = visits.begin()
        val secondA = visits.begin()
        assertEquals(false, visits.owns(firstA))
        assertEquals(false, visits.owns(pickB))
        assertEquals(true, visits.owns(secondA))
        visits.retire()
        assertEquals(false, visits.owns(secondA))
        val nextVisit = visits.begin()
        assertEquals(false, visits.owns(secondA))
        assertEquals(true, visits.owns(nextVisit))
    }

    @Test
    fun shared_history_open_never_publishes_or_restores_media_before_admission() {
        val path = "src/PaRuX.Android/app/src/main/java/com/parux/android/ui/chat/ChatViewModel.kt"
        val source = generateSequence(java.io.File(".").absoluteFile) { it.parentFile }
            .map { java.io.File(it, path) }.first { it.isFile }.readText()
        val open = source.substringAfter("internal fun openConversation(").substringBefore("private suspend fun restoreMediaHistory(")
        val current = open.indexOf("if (!canApply()) return@launch")
        val admission = open.indexOf("RetainedChatDocument.read(PaRuXHttpClient.json, id, doc)")
        val refused = open.indexOf("if (parsed == null)")
        val publish = open.indexOf("current = opened")
        val media = open.indexOf("restoreMediaHistory(id, client)")
        org.junit.Assert.assertTrue(current >= 0 && admission > current && refused > admission && publish > refused && media > publish)
        org.junit.Assert.assertTrue(open.substring(refused, publish).contains("if (canApply())"))
        org.junit.Assert.assertTrue(open.contains("chatvm_history_unconfirmed"))
        org.junit.Assert.assertTrue(open.indexOf("val ticket = retainedChatOpen.begin()") in 0 until open.indexOf("historyOpenJob?.cancel()"))
        org.junit.Assert.assertTrue(open.contains("retainedChatOpen.owns(ticket) && scope.isCurrent()"))
        org.junit.Assert.assertTrue(open.contains("ownsOpen() && state.current === opened && state.mediaReceipt == null"))
        org.junit.Assert.assertTrue(open.indexOf("retireMediaReview()") in 0 until publish)
        org.junit.Assert.assertTrue(open.contains("_state.value.withoutMediaReview().copy(current = opened, attachmentComposerVisit = Any())"))
        val restore = source.substringAfter("private suspend fun restoreMediaHistory(").substringBefore("fun browseHistoryMedia(")
        org.junit.Assert.assertTrue(restore.indexOf("if (!canApply()) return") in 0 until restore.indexOf("client.api.getConversationMediaRefs"))
        assertEquals(3, Regex("retainedChatOpen\\.retire\\(\\)\\s+historyOpenJob").findAll(source).count())
        org.junit.Assert.assertFalse(open.contains("friendlyError(e)"))
    }

    private fun read(raw: String, id: String = "conversation", requested: String = "conversation") =
        RetainedChatDocument.read(json, requested, ConversationDocument(id, "", "", "", raw))
}
