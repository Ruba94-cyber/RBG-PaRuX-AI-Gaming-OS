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

class ChatStopScopeTest {
    private val client = Any()

    private fun streaming(privateMode: Boolean): ChatUiState = ChatUiState(
        current = UiConversation(messages = listOf(
            UiMessage(role = "user", content = "fixture"),
            UiMessage(role = "assistant", content = "", isStreaming = true),
        )),
        isStreaming = true,
        incognito = privateMode,
        privateDisplayVisit = if (privateMode) ChatPrivateDisplayVisit(client) else null,
        ordinaryDisplayClient = if (privateMode) null else java.lang.ref.WeakReference(client),
    )

    @Test
    fun exact_stream_keeps_stop_when_visible_text_changes_but_refuses_a_successor() {
        for (privateMode in listOf(false, true)) {
            val state = streaming(privateMode)
            val scope = ChatStopScope.capture(state, client, ChatStopVisit())!!
            val last = state.current.messages.last()
            val updated = state.copy(current = state.current.copy(messages =
                state.current.messages.dropLast(1) + last.copy(content = "new text")))
            assertTrue(scope.isCurrent(updated, client))
            val successor = updated.copy(current = updated.current.copy(messages =
                updated.current.messages.dropLast(1) + last.copy(id = "new-turn")))
            assertFalse(scope.isCurrent(successor, client))
            assertFalse(scope.isCurrent(updated.copy(isStreaming = false), client))
        }
    }

    @Test
    fun stop_does_not_cross_pairing_privacy_composer_or_screen_visits() {
        for (privateMode in listOf(false, true)) {
            val state = streaming(privateMode)
            val visit = ChatStopVisit()
            val scope = ChatStopScope.capture(state, client, visit)!!
            assertFalse(scope.isCurrent(state, Any()))
            assertFalse(scope.isCurrent(state.copy(attachmentComposerVisit = Any()), client))
            assertFalse(scope.isCurrent(state.copy(incognito = !privateMode), client))
            assertFalse(scope.isCurrent(state.copy(
                sharedRoutingVisit = Any(),
                privateDisplayVisit = ChatPrivateDisplayVisit(client)), client))
            visit.retire()
            assertFalse(scope.isCurrent(state, client))
            assertTrue(ChatStopScope.capture(state, client, visit) == null)
        }
    }

    @Test
    fun visible_stop_uses_live_client_ownership_without_exposing_a_raw_cancel_callback() {
        val source = generateSequence(File(".").absoluteFile) { it.parentFile }
            .map { File(it, "src/PaRuX.Android/app/src/main/java/com/parux/android/ui/chat") }
            .first { File(it, "ChatScreen.kt").isFile }
        val view = File(source, "ChatScreen.kt").readText()
        val model = File(source, "ChatViewModel.kt").readText()
        assertTrue(view.contains("onDispose(stopVisit::retire)"))
        assertTrue(view.contains("ChatStopScope.capture(state, localCore, stopVisit)"))
        assertTrue(view.contains("viewModel.stopVisibleGeneration(scope)"))
        assertFalse(view.contains("onStop = viewModel::stopGeneration"))
        val gate = model.substringAfter("internal fun stopVisibleGeneration(scope: ChatStopScope)")
            .substringBefore("    fun stopGeneration()")
        assertTrue(gate.contains("!container.ownsCurrentClient(client) || !scope.isCurrent(_state.value, client)"))
        assertTrue(gate.indexOf("scope.isCurrent") < gate.indexOf("stopGeneration()"))
    }
}
