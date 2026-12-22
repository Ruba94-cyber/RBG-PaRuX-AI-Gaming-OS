package com.parux.android.ui.chat

import com.parux.android.core.network.ConversationDocument
import com.parux.android.core.network.ConversationUpsertRequest
import com.parux.android.core.network.RetainedTextAppendRequest
import com.parux.android.core.network.RetainedTextAppendReceipt
import okhttp3.Headers
import retrofit2.Response
import java.security.MessageDigest
import kotlinx.serialization.json.Json
import okio.Buffer
import org.junit.Assert.*
import org.junit.Test

class ChatHistoryCreationTest {
    private val json = Json { ignoreUnknownKeys = true }

    @Test fun aParsedDesktopThreadCannotPermitAWholeDocumentPhoneSave() {
        val document = """{"Id":"shared","Title":"Desktop","CreatedUtc":"a","UpdatedUtc":"b","IsIncognito":false,"Branches":[{"opaque":true}],"Messages":[{"Role":"user","Content":"kept","TimestampUtc":"a","ComicStory":{"Revision":7}}]}"""
        val saved = ConversationDocument("shared", "Desktop", "a", "b", document)
        val ordinary = RetainedChatDocument.read(json, "shared", saved)!!.toUi()
        val continued = ordinary.copy(messages = ordinary.messages + UiMessage(role = "assistant", content = "phone"))
        assertEquals(listOf("kept", "phone"), continued.messages.map { it.content })
        assertFalse(continued.historyCreation.reserve("shared"))
        assertNull(RetainedChatDocument.read(json, "shared",
            saved.copy(documentJson = document.replace("IsIncognito\":false", "IsIncognito\":true"))))
    }

    @Test fun freshIdentityMayBeIssuedOnceEvenWhenTheResultIsUnknown() {
        val phone = UiConversation()
        assertFalse(phone.historyCreation.reserve("other"))
        assertTrue(phone.historyCreation.reserve(phone.id))
        assertFalse(phone.copy().historyCreation.reserve(phone.id))
        val newPhone = UiConversation()
        assertTrue(newPhone.historyCreation.reserve(newPhone.id))
    }

    @Test fun aMediaAnchorAttemptWithdrawsNewHistoryStatusBeforeItsResult() {
        val phone = UiConversation()
        phone.historyCreation.retire()
        assertFalse(phone.historyCreation.reserve(phone.id))
    }

    @Test fun oneShotCreationUsesTheExactExistingJsonWireShape() {
        val request = ConversationUpsertRequest("Sample", "created", "updated", """{"Id":"only-new"}""")
        val wire = retainedHistoryCreateBody(json, request)
        assertTrue(wire.isOneShot())
        val buffer = Buffer()
        wire.writeTo(buffer)
        assertEquals(wire.contentLength(), buffer.size)
        assertEquals(request, json.decodeFromString(ConversationUpsertRequest.serializer(), buffer.readUtf8()))
    }

    @Test fun exactNegotiationCanOnlyWriteAPlainPairAndNeverSendsTheLegacyDocument() {
        val raw = """{"Id":"id","CreatedUtc":"a","UpdatedUtc":"b","Extension":{"opaque":1}}"""
        val dto = ConversationDocument("id", "PC", "a", "b", raw)
        val ordinary = RetainedChatDocument.read(json, "id", dto)!!.toUi()
        val client = Any()
        val visit = Any()
        assertNull(RetainedHistoryRevision.observed(Response.success(dto), ordinary, client, visit))
        assertNull(RetainedHistoryRevision.observed(Response.success(dto, Headers.headersOf(
            "X-PaRuX-Retained-History-Write", "retained-text-v2"
        )), ordinary, client, visit))
        assertNull(RetainedHistoryRevision.observed(Response.success(dto, Headers.headersOf(
            "X-PaRuX-Retained-History-Write", "retained-text-v1",
            "X-PaRuX-Retained-History-Write", "retained-text-v1"
        )), ordinary, client, visit))
        val response = Response.success(dto, Headers.headersOf(
            "X-PaRuX-Retained-History-Write", "retained-text-v1"))
        ordinary.historyCreation.remember(RetainedHistoryRevision.observed(response, ordinary, client, visit)!!)
        assertFalse(ordinary.historyCreation.reserve("id"))
        assertNull(ordinary.historyCreation.reserveAppend("id", Any(), visit, emptyList()))
        assertNull(ordinary.historyCreation.reserveAppend("id", client, Any(), emptyList()))
        val revision = ordinary.historyCreation.reserveAppend("id", client, visit, emptyList())!!
        assertNull(ordinary.historyCreation.reserveAppend("id", client, visit, emptyList()))
        assertNull(revision.body(json, "first", "é".repeat(16_385)))
        assertNull(revision.body(json, "first", "\uD800"))
        val request = revision.body(json, "first", "answer ✓")!!
        assertTrue(request.isOneShot())
        val wire = Buffer().also(request::writeTo).readUtf8()
        assertFalse(wire.contains("documentJson"))
        val typed = json.decodeFromString(RetainedTextAppendRequest.serializer(), wire)
        val digest = MessageDigest.getInstance("SHA-256").digest(raw.toByteArray()).joinToString("") { "%02X".format(it) }
        assertEquals(RetainedTextAppendRequest("retained-text-v1", "id", digest, "first", "answer ✓"), typed)
        assertNull(revision.accept(RetainedTextAppendReceipt("retained-text-v1", "other", "A".repeat(64)), emptyList()))
        assertNull(revision.accept(RetainedTextAppendReceipt("retained-text-v1", "id", digest), emptyList()))
        val next = listOf(UiMessage(role = "user", content = "first"), UiMessage(role = "assistant", content = "answer ✓"))
        val advanced = revision.accept(RetainedTextAppendReceipt("retained-text-v1", "id", "A".repeat(64)), next)!!
        assertTrue(advanced.matches("id", client, visit, next))
        assertFalse(advanced.matches("id", client, visit, next.map { it.copy() }))
        assertFalse(advanced.matches("id", client, visit, emptyList()))
    }

}
