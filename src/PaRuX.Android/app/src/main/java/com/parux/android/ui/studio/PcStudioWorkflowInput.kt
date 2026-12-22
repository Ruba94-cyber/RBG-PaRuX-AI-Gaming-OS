package com.parux.android.ui.studio

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

/** Unsent text for one owned review. Never put it in SavedState, a receipt or a task listing. */
internal class PcStudioWorkflowInput<Client : Any>(val review: PcStudioWorkflowReview<Client>, val text: String = "")

/** Main-thread state; replacing the visible composition retires its callbacks, not the held input. */
internal class PcStudioWorkflowInputSession<Client : Any> {
    private val _input = MutableStateFlow<PcStudioWorkflowInput<Client>?>(null)
    val input: StateFlow<PcStudioWorkflowInput<Client>?> = _input.asStateFlow()
    private var presentation: Any? = null

    fun open(review: PcStudioWorkflowReview<Client>) {
        presentation = null
        _input.value = PcStudioWorkflowInput(review)
    }

    fun attach(review: PcStudioWorkflowReview<Client>, visit: Any): Boolean {
        if (_input.value?.review !== review) return false
        presentation = visit
        return true
    }

    fun detach(review: PcStudioWorkflowReview<Client>, visit: Any) {
        if (owns(review, visit)) presentation = null
    }

    fun edit(review: PcStudioWorkflowReview<Client>, visit: Any, text: String) {
        if (owns(review, visit) && text.length <= MaximumInputCharacters)
            _input.value = PcStudioWorkflowInput(review, text)
    }

    fun dismiss(review: PcStudioWorkflowReview<Client>, visit: Any) {
        if (owns(review, visit)) clear()
    }

    fun consume(review: PcStudioWorkflowReview<Client>, visit: Any): String? {
        if (!owns(review, visit)) return null
        val held = _input.value ?: return null
        clear()
        return held.text.trim()  // Keep the existing confirmation's trimming behavior.
    }

    fun retire(review: PcStudioWorkflowReview<Client>) {
        if (_input.value?.review === review) clear()
    }

    fun clear() {
        presentation = null
        _input.value = null
    }

    private fun owns(review: PcStudioWorkflowReview<Client>, visit: Any) =
        presentation === visit && _input.value?.review === review

    private companion object {
        const val MaximumInputCharacters = 64_000 // WorkflowRunExpansion.MaximumInputCharacters
    }
}
