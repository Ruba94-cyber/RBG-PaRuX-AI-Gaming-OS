package com.parux.android.ui.chat

import android.view.inputmethod.EditorInfo
import androidx.compose.runtime.Composable
import androidx.compose.ui.ExperimentalComposeUiApi
import androidx.compose.ui.platform.InterceptPlatformTextInput
import androidx.compose.ui.platform.PlatformTextInputInterceptor
import androidx.compose.ui.platform.PlatformTextInputMethodRequest

// Apply the flag after Compose populates EditorInfo. Retain the same connection
// and all its existing options, including default multiline/editor behavior.
internal fun <Editor, Connection> requestPrivateComposerIme(
    info: Editor,
    create: (Editor) -> Connection,
    flags: (Editor) -> Int,
    updateFlags: (Editor, Int) -> Unit,
): Connection {
    val connection = create(info)
    updateFlags(info, flags(info) or EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING)
    return connection
}

@OptIn(ExperimentalComposeUiApi::class)
private val privateComposerImeInterceptor = PlatformTextInputInterceptor { request, next ->
    next.startInputMethod(PlatformTextInputMethodRequest { info ->
        requestPrivateComposerIme(info, request::createInputConnection, { it.imeOptions },
            { editor, options -> editor.imeOptions = options })
    })
}

@OptIn(ExperimentalComposeUiApi::class)
@Composable
internal fun PrivateComposerIme(content: @Composable () -> Unit) {
    InterceptPlatformTextInput(privateComposerImeInterceptor, content)
}
