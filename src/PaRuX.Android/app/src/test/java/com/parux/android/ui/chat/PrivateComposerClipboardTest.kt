package com.parux.android.ui.chat

import android.view.KeyEvent
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.platform.ClipEntry
import androidx.compose.ui.platform.ClipboardManager
import androidx.compose.ui.platform.TextToolbar
import androidx.compose.ui.platform.TextToolbarStatus
import androidx.compose.ui.text.AnnotatedString
import org.junit.Assert.*
import org.junit.Test

class PrivateComposerClipboardTest {
    @Test fun clipboardExportsNeverWriteOrClearButExistingMultilinePasteIsAvailable() {
        val original = AnnotatedString("ordinary clipboard\nsecond line")
        var writes = 0
        val system = object : ClipboardManager {
            override fun setText(annotatedString: AnnotatedString) { writes++ }
            override fun getText(): AnnotatedString = original
            override fun setClip(clipEntry: ClipEntry?) { writes++ }
        }
        val clipboard = PrivateComposerReadOnlyClipboard(system)
        clipboard.setText(AnnotatedString("private draft"))
        clipboard.setClip(null)
        assertEquals(0, writes)
        assertTrue(clipboard.hasText())
        assertSame(original, clipboard.getText())
    }

    @Test fun toolbarPassesPasteAndSelectAllButNotCopyOrCut() {
        var copied = 0
        var cut = 0
        var pasted = 0
        var selected = 0
        var hidden = false
        val system = object : TextToolbar {
            override val status = TextToolbarStatus.Hidden
            override fun hide() { hidden = true }
            override fun showMenu(rect: Rect, onCopyRequested: (() -> Unit)?, onPasteRequested: (() -> Unit)?,
                onCutRequested: (() -> Unit)?, onSelectAllRequested: (() -> Unit)?) {
                assertNull(onCopyRequested)
                assertNull(onCutRequested)
                onPasteRequested?.invoke()
                onSelectAllRequested?.invoke()
            }
        }
        val toolbar = PrivateComposerPasteToolbar(system)
        toolbar.showMenu(Rect.Zero, { copied++ }, { pasted++ }, { cut++ }, { selected++ })
        assertEquals(1, pasted)
        assertEquals(1, selected)
        assertEquals(0, copied)
        assertEquals(0, cut)
        toolbar.showMenu(Rect.Zero, onCopyRequested = { copied++ }, onCutRequested = { cut++ })
        assertTrue(hidden)
    }

    @Test fun previewStopsComposeExportCommandsWithoutBlockingTypingPasteOrSelection() {
        for (key in listOf(KeyEvent.KEYCODE_COPY, KeyEvent.KEYCODE_CUT)) {
            assertTrue(isPrivateComposerClipboardExportKey(key, ctrl = false))
        }
        for (key in listOf(KeyEvent.KEYCODE_C, KeyEvent.KEYCODE_X, KeyEvent.KEYCODE_INSERT)) {
            assertTrue(isPrivateComposerClipboardExportKey(key, ctrl = true))
            assertFalse(isPrivateComposerClipboardExportKey(key, ctrl = false))
        }
        for (key in listOf(KeyEvent.KEYCODE_PASTE, KeyEvent.KEYCODE_V, KeyEvent.KEYCODE_A,
            KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_DEL, KeyEvent.KEYCODE_DPAD_LEFT)) {
            assertFalse(isPrivateComposerClipboardExportKey(key, ctrl = true))
            assertFalse(isPrivateComposerClipboardExportKey(key, ctrl = false))
        }
    }
}
