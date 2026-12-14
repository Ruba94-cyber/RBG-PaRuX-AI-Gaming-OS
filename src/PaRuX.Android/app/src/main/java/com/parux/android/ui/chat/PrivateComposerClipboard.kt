package com.parux.android.ui.chat

import android.view.KeyEvent
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.platform.ClipEntry
import androidx.compose.ui.platform.ClipboardManager
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.platform.LocalTextToolbar
import androidx.compose.ui.platform.TextToolbar
import androidx.compose.ui.semantics.copyText
import androidx.compose.ui.semantics.cutText
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.AnnotatedString

// Compose 1.7.2's value-based text field uses these locals for its
// selection manager. Never delegate writes or native clipboard access.
internal class PrivateComposerReadOnlyClipboard(private val source: ClipboardManager) : ClipboardManager {
    override fun getText(): AnnotatedString? = source.getText()
    override fun hasText(): Boolean = source.hasText()
    override fun getClip(): ClipEntry? = source.getClip()
    override fun setText(annotatedString: AnnotatedString) = Unit
    override fun setClip(clipEntry: ClipEntry?) = Unit
}

internal class PrivateComposerPasteToolbar(private val toolbar: TextToolbar) : TextToolbar {
    override val status get() = toolbar.status
    override fun hide() = toolbar.hide()

    override fun showMenu(
        rect: Rect,
        onCopyRequested: (() -> Unit)?,
        onPasteRequested: (() -> Unit)?,
        onCutRequested: (() -> Unit)?,
        onSelectAllRequested: (() -> Unit)?
    ) {
        if (onPasteRequested == null && onSelectAllRequested == null) {
            toolbar.hide()
            return
        }
        toolbar.showMenu(rect, onPasteRequested = onPasteRequested, onSelectAllRequested = onSelectAllRequested)
    }
}

internal fun isPrivateComposerClipboardExportKey(keyCode: Int, ctrl: Boolean): Boolean =
    when (keyCode) {
        // Includes synthesized commands from the Compose input connection.
        KeyEvent.KEYCODE_COPY, KeyEvent.KEYCODE_CUT -> true
        KeyEvent.KEYCODE_C, KeyEvent.KEYCODE_X, KeyEvent.KEYCODE_INSERT -> ctrl
        else -> false
    }

@Composable
internal fun PrivateComposerClipboard(content: @Composable (Modifier) -> Unit) {
    val clipboard = LocalClipboardManager.current
    val toolbar = LocalTextToolbar.current
    val readOnly = remember(clipboard) { PrivateComposerReadOnlyClipboard(clipboard) }
    val pasteToolbar = remember(toolbar) { PrivateComposerPasteToolbar(toolbar) }
    // A write veto alone would still let Cut delete the selected draft.
    // Intercept keys and accessibility actions before the field's own handlers.
    val protectedSelection = Modifier.onPreviewKeyEvent { event ->
        val key = event.nativeKeyEvent
        isPrivateComposerClipboardExportKey(key.keyCode, key.isCtrlPressed)
    }.semantics {
        copyText { false }
        cutText { false }
    }
    CompositionLocalProvider(LocalClipboardManager provides readOnly, LocalTextToolbar provides pasteToolbar) {
        content(protectedSelection)
    }
}
