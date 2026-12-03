package com.parux.android.core.network

import java.io.BufferedReader

internal enum class ChatSseCompletion { Done, Interrupted, ConsumerClosed }

/** Core ends a completed turn with [DONE]. A TCP EOF alone never confirms a saved answer. */
internal fun readChatSse(
    reader: BufferedReader,
    canceled: () -> Boolean,
    acceptData: (String) -> Boolean,
): ChatSseCompletion {
    while (!canceled()) {
        val line = reader.readLine() ?: return if (canceled()) ChatSseCompletion.ConsumerClosed else ChatSseCompletion.Interrupted
        if (canceled()) return ChatSseCompletion.ConsumerClosed
        if (!line.startsWith("data:")) continue
        val data = line.substring(5).trim()
        if (data.isEmpty()) continue
        if (data == "[DONE]") return ChatSseCompletion.Done
        if (!acceptData(data)) return ChatSseCompletion.ConsumerClosed
    }
    return ChatSseCompletion.ConsumerClosed
}
