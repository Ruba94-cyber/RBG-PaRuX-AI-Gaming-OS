package com.parux.android.ui.chat

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/** Orders whole-conversation snapshots from this client; never replays to a replacement client. */
internal class ChatHistoryPersistence {
    private val lock = Mutex()

    suspend fun <T> afterPendingWrites(action: suspend () -> T): T = lock.withLock { action() }

    suspend fun persist(
        isOriginalClient: () -> Boolean,
        canRefresh: () -> Boolean,
        save: suspend () -> Unit,
        refresh: () -> Unit,
        unconfirmed: () -> Unit,
    ) = afterPendingWrites {
        if (!isOriginalClient()) {
            unconfirmed()
            return@afterPendingWrites
        }
        try {
            save()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            unconfirmed()
            return@afterPendingWrites
        }
        if (isOriginalClient() && canRefresh()) refresh()
    }
}
