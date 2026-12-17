package com.parux.android.ui.chat

import java.io.File
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ChatPrivateDisplayVisitTest {
    private data class Core(val endpoint: String, val epoch: String)

    @Test
    fun directReplacementAtSameEndpointDoesNotDisplayPriorTranscriptOrDraft() {
        val first = Core("test-endpoint", "first")
        val replacement = Core("test-endpoint", "next")
        val displayed = ChatPrivateDisplayVisit(first)
        assertTrue(displayed.allows(first))
        assertFalse(displayed.allows(replacement))
        assertTrue(ChatPrivateDisplayVisit(replacement).allows(replacement))
    }

    @Test
    fun fastReturnToSameLogicalCoreCannotReopenAnEarlierDisplayVisit() {
        val a1 = Core("fixture-a", "same-epoch")
        val b = Core("fixture-b", "other-epoch")
        val a2 = a1.copy()
        val departed = ChatPrivateDisplayVisit(a1)
        assertTrue(a1 == a2)
        assertFalse(departed.allows(b))
        assertFalse(departed.allows(a2))
        assertFalse(ChatPrivateDisplayVisit(a2).allows(a1))
    }

    @Test
    fun retiredPairedVisitDoesNotBecomeANeutralOfflineDraft() {
        val previous = Core("fixture", "first")
        val paired = ChatPrivateDisplayVisit(previous)
        assertFalse(paired.allows(null))
        val neutral = ChatPrivateDisplayVisit(null)
        assertTrue(neutral.allows(null))
        assertFalse(neutral.allows(previous))
        assertFalse(neutral.allows(previous.copy(epoch = "next")))
    }

    @Test
    fun privateTranscriptScrollingNeverUsesTheSavedOrdinaryViewport() {
        val view = generateSequence(File(".").absoluteFile) { it.parentFile }
            .map { File(it, "src/PaRuX.Android/app/src/main/java/com/parux/android/ui/chat/ChatScreen.kt") }
            .first(File::isFile).readText()
        assertTrue(view.contains("val ordinaryListState = rememberLazyListState()"))
        assertTrue(view.contains(
            "val privateListState = remember(composerChatId, privateDisplayVisit, privateChatVisible) { LazyListState() }"))
        assertTrue(view.contains("val listState = if (composerIncognito) privateListState else ordinaryListState"))
        val scroll = view.substringAfter("LaunchedEffect(listState, composerChatId, visibleMessages.size) {")
            .substringBefore("\n    }")
        assertTrue(scroll.contains("if (composerIncognito && !isPrivateComposerCurrent()) return@LaunchedEffect"))
        assertTrue(scroll.contains("listState.animateScrollToItem(visibleMessages.size - 1)"))
        assertFalse(scroll.contains("ordinaryListState"))
    }

    @Test
    fun independentScreenAndClientPublicationsFenceDisplayAndInMemoryComposer() {
        val source = generateSequence(File(".").absoluteFile) { it.parentFile }
            .map { File(it, "src/PaRuX.Android/app/src/main/java/com/parux/android/ui/chat") }
            .first { File(it, "ChatScreen.kt").isFile }
        val view = File(source, "ChatScreen.kt").readText()
        val model = File(source, "ChatViewModel.kt").readText()
        assertTrue(view.contains("val privateChatVisible = state.incognito && privateDisplayVisit?.allows(localCore) == true"))
        assertTrue(view.contains("state.incognito && privateChatVisible -> state.current.messages"))
        assertTrue(view.contains("!state.incognito && ordinaryChatVisible -> state.current.messages"))
        assertTrue(view.contains("savedComposer = rememberSaveable"))
        assertTrue(view.contains("privateComposer = remember(composerChatId, privateDisplayVisit, privateChatVisible)"))
        assertTrue(view.contains("if (!composerIncognito || privateChatVisible) Composer("))
        assertTrue(view.contains("latest.privateDisplayVisit === privateDisplayVisit"))
        assertTrue(view.contains("privateDisplayVisit?.allows(viewModel.localCoreConnection.value) == true"))
        assertTrue(view.contains("if (composerIncognito && !isPrivateComposerCurrent()) return@send"))
        assertFalse(view.contains("if (state.incognito || ordinaryChatVisible) state.current.messages"))
        assertTrue(model.contains("current = UiConversation(), sharedRoutingVisit = if (current.incognito) null else Any()"))
        assertTrue(model.contains("privateDisplayVisit = if (current.incognito && (client == null || route?.client === client))"))
        assertTrue(model.contains("val privateDisplayVisit = if (enabled && (client == null || container.ownsCurrentClient(client)))"))
    }
}
