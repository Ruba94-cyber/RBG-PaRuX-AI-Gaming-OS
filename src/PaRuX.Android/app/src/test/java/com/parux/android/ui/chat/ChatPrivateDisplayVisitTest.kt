package com.parux.android.ui.chat

import java.io.File
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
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
    fun old_private_composer_visit_stays_retired_when_chat_is_reopened() {
        val old = ChatPrivateComposerVisit()
        assertTrue(old.admits())
        old.retire()
        val reopened = ChatPrivateComposerVisit()
        assertTrue(reopened.admits())
        assertFalse(old.admits())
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
        assertTrue(view.contains("val privateLaneCurrent = state.incognito && privateDisplayVisit?.allows(localCore) == true"))
        assertTrue(view.contains("val privateChatVisible = privateLaneCurrent && windowAdmitted == true && windowLease.permits(windowVisit, privateView)"))
        assertTrue(view.contains("state.incognito && privateChatVisible -> state.current.messages"))
        assertTrue(view.contains("!state.incognito && ordinaryChatVisible -> state.current.messages"))
        assertTrue(view.contains("savedComposer = rememberSaveable"))
        assertTrue(view.contains("privateComposer = remember(composerChatId, privateDisplayVisit, privateChatVisible)"))
        assertTrue(view.contains("if (!composerIncognito || privateChatVisible) Composer("))
        assertTrue(view.contains("val privateComposerVisit = remember(viewModel) { ChatPrivateComposerVisit() }"))
        assertTrue(view.contains("onDispose(privateComposerVisit::retire)"))
        val gate = view.substringAfter("fun isPrivateComposerCurrent(): Boolean {").substringBefore("\n    }")
        assertTrue(gate.contains("privateComposerVisit.admits() && latest.incognito"))
        assertTrue(gate.contains("latest.attachmentComposerVisit === composerVisit"))
        assertTrue(gate.contains("latest.privateDisplayVisit === privateDisplayVisit"))
        assertTrue(view.contains("onTextChange = { if (!composerIncognito || isPrivateComposerCurrent()) composerText = it }"))
        assertTrue(view.contains("privateDisplayVisit?.allows(viewModel.localCoreConnection.value) == true"))
        assertTrue(view.contains("if (composerIncognito && !isPrivateComposerCurrent()) return@send"))
        assertFalse(view.contains("if (state.incognito || ordinaryChatVisible) state.current.messages"))
        assertTrue(model.contains("current = UiConversation(), privateContextOmitted = false, sharedRoutingVisit = if (current.incognito) null else Any()"))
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

class ChatMediaDialogScopeTest {
    private val client = Any()
    private val state = ChatUiState(ordinaryDisplayClient = java.lang.ref.WeakReference(client))

    @Test
    fun dialog_cannot_rebind_after_same_conversation_or_pairing_changes() {
        val review = ChatMediaDialogScope.capture(state, client)!!
        assertTrue(review.isCurrent(state, client))
        assertFalse(review.isCurrent(state.copy(attachmentComposerVisit = Any()), client))
        assertFalse(review.isCurrent(state.copy(sharedRoutingVisit = Any()), client))
        assertFalse(review.isCurrent(state.copy(incognito = true), client))
        assertFalse(review.isCurrent(state, Any()))
        assertFalse(review.isCurrent(state.copy(ordinaryDisplayClient = null), client))
        assertNull(ChatMediaDialogScope.capture(state, null))
        assertNull(ChatMediaDialogScope.capture(state.copy(incognito = true), client))
    }

    @Test
    fun retired_dialog_cannot_admit_new_work_but_an_exact_admitted_submission_can_settle() {
        val review = ChatMediaDialogScope.capture(state, client)!!
        review.retire()
        assertFalse(review.isCurrent(state, client))
        assertTrue(review.matchesRoute(state, client))
        assertFalse(review.matchesRoute(state.copy(attachmentComposerVisit = Any()), client))
    }

    @Test
    fun preview_callbacks_and_model_read_use_the_exact_dialog_scope_not_the_latest_pairing() {
        val path = "src/PaRuX.Android/app/src/main/java/com/parux/android/ui/chat/"
        fun read(name: String): String {
            var root: java.io.File? = java.io.File(System.getProperty("user.dir") ?: error("No working directory"))
            while (root != null) {
                val file = java.io.File(root, path + name)
                if (file.isFile) return file.readText()
                root = root.parentFile
            }
            error("Missing source")
        }
        val view = read("ChatScreen.kt")
        assertTrue(view.contains("DisposableEffect(mediaScope) { onDispose { mediaScope.retire() } }"))
        assertTrue(view.contains("val exact = ChatMediaDialogScope.capture(state, localCore)"))
        assertTrue(view.contains("if (mediaDialog === mediaScope"))
        assertTrue(view.contains("loadModels = { type -> viewModel.listMediaModels(type, mediaScope) }"))
        val model = read("ChatViewModel.kt")
        val list = model.substringAfter("internal suspend fun listMediaModels").substringBefore("fun submitMedia")
        val request = list.indexOf("client.api.listMediaJobModels(type)")
        assertTrue(request > list.indexOf("!scope.isCurrent(_state.value, client)"))
        assertTrue(list.indexOf("!scope.isCurrent(_state.value, currentPairedRoutingClient())") > request)
        val submit = model.substringAfter("internal fun submitMedia").substringBefore("fun receiptMatchesConnection")
        assertTrue(submit.indexOf("if (!scope.isCurrent(_state.value, client)) return") in
            0 until submit.indexOf("val request = try"))
        assertTrue(submit.contains("scope.matchesRoute(_state.value, client)"))
    }
}
