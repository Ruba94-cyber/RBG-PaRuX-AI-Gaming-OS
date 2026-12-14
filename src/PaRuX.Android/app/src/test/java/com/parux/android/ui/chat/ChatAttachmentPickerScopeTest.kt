package com.parux.android.ui.chat

import org.junit.Assert.*
import org.junit.Test

class ChatAttachmentPickerScopeTest {
    @Test
    fun ordinarySameIdBounceDoesNotReadThePriorAttachmentEvenWithSameSharedRoutingVisit() {
        val picker = ChatAttachmentPickerVisit()
        val pc = Any()
        val initial = ChatUiState(current = UiConversation(id = "a"))
        val scope = ChatAttachmentPickerScope.capture(picker, initial, pc, true)!!
        assertTrue(picker.start(scope))
        val returnedToA = initial.copy(current = UiConversation(id = "a"), attachmentComposerVisit = Any())
        assertNull(picker.consume({ it.matches(returnedToA, pc, true) }, { error("must not read") }))
    }

    @Test
    fun noSecondPickerCanRelabelAnOutstandingResultAndCancelReleasesTheSlot() {
        val picker = ChatAttachmentPickerVisit()
        val state = ChatUiState()
        val a = ChatAttachmentPickerScope.capture(picker, state, null, false)!!
        val b = ChatAttachmentPickerScope.capture(picker, state, null, false)!!
        assertTrue(picker.start(a))
        assertFalse(picker.start(b))
        assertNull(picker.consume<String>({ it.matches(state, null, false) }, null))
        assertTrue(picker.start(b))
        val picked = picker.consume({ it.matches(state, null, false) }, { "local" })
        assertSame(b, picked?.scope)
        assertEquals("local", picked?.value)
    }

    @Test
    fun disconnectedOrdinaryPickIsStillValidLocallyWhilePrivateOrRepairedIsNot() {
        val picker = ChatAttachmentPickerVisit()
        val pc = Any()
        val state = ChatUiState()
        val offline = ChatAttachmentPickerScope.capture(picker, state, null, false)!!
        assertTrue(offline.matches(state, null, false))
        assertFalse(offline.matches(state, pc, true))
        assertNull(ChatAttachmentPickerScope.capture(picker, state.copy(incognito = true), null, false))
        assertNull(ChatAttachmentPickerScope.capture(picker, state, pc, false))
        val paired = ChatAttachmentPickerScope.capture(picker, state, pc, true)!!
        assertFalse(paired.matches(state, pc, false))
        assertFalse(paired.matches(state, Any(), true))
        assertFalse(paired.matches(state.copy(sharedRoutingVisit = Any()), pc, true))
        assertTrue(paired.matches(state.copy(current = state.current.copy(title = "still this visit")), pc, true))
    }

    @Test
    fun retirementDuringReadDropsSuccessAndFailureWithoutTransferringTheNewResult() {
        val picker = ChatAttachmentPickerVisit()
        var state = ChatUiState()
        val scope = ChatAttachmentPickerScope.capture(picker, state, null, false)!!
        assertTrue(picker.start(scope))
        var reads = 0
        assertNull(picker.consume({ it.matches(state, null, false) }, {
            reads++
            state = state.copy(attachmentComposerVisit = Any())
            null as String?
        }))
        assertEquals(1, reads)
        picker.retire()
        assertFalse(picker.start(scope))
    }

    @Test
    fun aReentrantNewPickDoesNotLetAnOlderReadOverwriteThePendingSlot() {
        val picker = ChatAttachmentPickerVisit()
        val state = ChatUiState()
        val a = ChatAttachmentPickerScope.capture(picker, state, null, false)!!
        val b = ChatAttachmentPickerScope.capture(picker, state, null, false)!!
        assertTrue(picker.start(a))
        assertNull(picker.consume({ it.matches(state, null, false) }, {
            assertTrue(picker.start(b))
            "superseded"
        }))
        assertSame(b, picker.consume({ it.matches(state, null, false) }, { "new" })?.scope)
    }
}
