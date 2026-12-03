package com.parux.android.ui.tools

import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.InputStream
import java.util.concurrent.CancellationException

internal const val MAX_DOCUMENT_BYTES = 8 * 1024 * 1024

internal sealed interface PickedDocumentBytes {
    data class Ready(val bytes: ByteArray) : PickedDocumentBytes
    enum class Failure : PickedDocumentBytes { Empty, TooLarge, Unreadable }
}

/** Never returns partial bytes. At most one byte past the cap is read to detect overflow. */
internal fun readBoundedPickedDocument(
    open: () -> InputStream?,
    limit: Int = MAX_DOCUMENT_BYTES,
    ensureActive: () -> Unit = {},
): PickedDocumentBytes {
    require(limit > 0)
    return try {
        ensureActive()
        val input = open() ?: return PickedDocumentBytes.Failure.Unreadable
        input.use {
            val result = ByteArrayOutputStream()
            val buffer = ByteArray(minOf(limit, 8192))
            while (true) {
                ensureActive()
                val remaining = limit - result.size()
                val request = if (remaining < buffer.size) remaining + 1 else buffer.size
                val count = it.read(buffer, 0, request)
                ensureActive()
                if (count < 0) break
                if (count == 0) return PickedDocumentBytes.Failure.Unreadable
                if (count > remaining) return PickedDocumentBytes.Failure.TooLarge
                result.write(buffer, 0, count)
            }
            if (result.size() == 0) PickedDocumentBytes.Failure.Empty
            else PickedDocumentBytes.Ready(result.toByteArray())
        }
    } catch (cancel: CancellationException) {
        throw cancel
    } catch (_: IOException) {
        PickedDocumentBytes.Failure.Unreadable
    } catch (_: SecurityException) {
        PickedDocumentBytes.Failure.Unreadable
    }
}
