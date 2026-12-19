package com.parux.android.core.network

import java.io.InputStream
import java.io.InputStreamReader
import java.io.Reader
import java.nio.charset.CharacterCodingException
import java.nio.charset.CodingErrorAction
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject

internal enum class ChatSseCompletion { Done, Interrupted, Failed, ConsumerClosed }

internal const val MAX_CHAT_SSE_LINE_CHARS = 512 * 1024 // Same decoded line limit as Core.

/** Core sends [DONE] on both success and error; a preceding error envelope is authoritative. */
internal fun readChatSse(
    input: InputStream,
    canceled: () -> Boolean,
    incognito: Boolean = false,
    acceptData: (JsonObject) -> Boolean,
): ChatSseCompletion {
    val utf8 = Charsets.UTF_8.newDecoder()
        .onMalformedInput(CodingErrorAction.REPORT)
        .onUnmappableCharacter(CodingErrorAction.REPORT)
    val lines = BoundedChatSseLines(InputStreamReader(input, utf8))
    try {
        while (!canceled()) {
            val line = lines.readLine(canceled) ?: return if (canceled()) {
                ChatSseCompletion.ConsumerClosed
            } else {
                ChatSseCompletion.Interrupted
            }
            if (canceled()) return ChatSseCompletion.ConsumerClosed
            if (!line.startsWith("data:")) continue
            val data = line.substring(5).trim()
            if (data.isEmpty()) continue
            if (data == "[DONE]") return ChatSseCompletion.Done
            val frame = Json.parseToJsonElement(data) as? JsonObject ?: return ChatSseCompletion.Failed
            // A null field is used by some successful streaming envelopes. Never forward any
            // non-null error payload, even when the next line would be a terminal [DONE].
            val error = frame["error"]
            if (error != null && error != JsonNull) return ChatSseCompletion.Failed
            // Core's dedicated private route pumps raw local-runtime frames.
            // A shared routing/context event contradicts that receipt; never
            // deliver it or accept a later [DONE] as private success.
            if (incognito && frame.keys.any { it.equals("parux_event", ignoreCase = true) })
                return ChatSseCompletion.Failed
            if (!acceptData(frame)) return ChatSseCompletion.ConsumerClosed
        }
    } catch (_: SseLineTooLong) {
        return if (canceled()) ChatSseCompletion.ConsumerClosed else ChatSseCompletion.Failed
    } catch (_: CharacterCodingException) {
        return if (canceled()) ChatSseCompletion.ConsumerClosed else ChatSseCompletion.Failed
    } catch (_: SerializationException) {
        return if (canceled()) ChatSseCompletion.ConsumerClosed else ChatSseCompletion.Failed
    }
    return ChatSseCompletion.ConsumerClosed
}

private class SseLineTooLong : Exception()

/** Reads at most one extra decoded character at the cap; never allocates a completed oversized line. */
private class BoundedChatSseLines(private val reader: Reader) {
    private val chunk = CharArray(4096)
    private var line = CharArray(4096)
    private var position = 0
    private var available = 0
    private var skipLf = false

    fun readLine(canceled: () -> Boolean): String? {
        var length = 0
        while (!canceled()) {
            if (position == available) {
                available = reader.read(chunk, 0, minOf(chunk.size, MAX_CHAT_SSE_LINE_CHARS - length + 1))
                position = 0
                // An unframed last line, including apparent [DONE], is not a terminal frame.
                if (available < 0 || canceled()) return null
                if (available == 0) continue
            }
            if (skipLf) {
                skipLf = false
                if (chunk[position] == '\n') { position++; continue }
            }
            var end = position
            while (end < available && chunk[end] != '\r' && chunk[end] != '\n') end++
            val count = end - position
            if (count > MAX_CHAT_SSE_LINE_CHARS - length) throw SseLineTooLong()
            val needed = length + count
            if (needed > line.size) line = line.copyOf(minOf(MAX_CHAT_SSE_LINE_CHARS, maxOf(needed, line.size * 2)))
            chunk.copyInto(line, length, position, end)
            length = needed
            position = end
            if (position < available) {
                skipLf = chunk[position++] == '\r'
                return String(line, 0, length)
            }
        }
        return null
    }
}
