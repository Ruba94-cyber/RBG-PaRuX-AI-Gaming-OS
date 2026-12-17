package com.parux.android.ui.chat

import android.view.inputmethod.EditorInfo
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Test

class PrivateComposerImeTest {
    private data class InertEditor(var flags: Int, var inputType: Int = 0, var selection: Int = 0)

    @Test fun keeps_the_original_editor_flags_connection_and_options_after_population() {
        val connection = Any()
        val original = InertEditor(0)
        var delegates = 0
        val result = requestPrivateComposerIme(original, {
            assertSame(original, it)
            delegates++
            it.flags = EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_ENTER_ACTION
            it.inputType = 131073
            it.selection = 4
            connection
        }, { it.flags }, { info, options -> info.flags = options })

        assertSame(connection, result)
        assertEquals(1, delegates)
        assertEquals(EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_ENTER_ACTION
            or EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING, original.flags)
        assertEquals(131073, original.inputType)
        assertEquals(4, original.selection)
    }

    @Test fun a_null_connection_stays_null_and_an_existing_privacy_flag_is_idempotent() {
        val original = InertEditor(EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING or EditorInfo.IME_ACTION_NONE)
        val result = requestPrivateComposerIme<InertEditor, Any?>(original, { null }, { it.flags },
            { info, options -> info.flags = options })
        assertNull(result)
        assertEquals(EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING or EditorInfo.IME_ACTION_NONE, original.flags)
    }
}
