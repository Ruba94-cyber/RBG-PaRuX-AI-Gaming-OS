package com.parux.android.ui.chat

import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class ChatHistoryPersistenceTest {
    @Test
    fun queuedWritesRunInOrderAndRefreshFollowsEachSave() = runBlocking {
        val history = ChatHistoryPersistence()
        val events = mutableListOf<String>()
        val release = CompletableDeferred<Unit>()
        val one = launch(start = CoroutineStart.UNDISPATCHED) {
            history.persist({ true }, { true }, {
                events += "save one start"
                release.await()
                events += "save one end"
            }, { events += "refresh one" }, { error("unexpected unconfirmed") })
        }
        val two = launch(start = CoroutineStart.UNDISPATCHED) {
            history.persist({ true }, { true }, { events += "save two" },
                { events += "refresh two" }, { error("unexpected unconfirmed") })
        }
        assertEquals(listOf("save one start"), events)
        release.complete(Unit)
        one.join()
        two.join()
        assertEquals(listOf("save one start", "save one end", "refresh one", "save two", "refresh two"), events)
    }

    @Test
    fun aHistoryMutationWaitsForAnEarlierTurnWrite() = runBlocking {
        val history = ChatHistoryPersistence()
        val events = mutableListOf<String>()
        val release = CompletableDeferred<Unit>()
        val turn = launch(start = CoroutineStart.UNDISPATCHED) {
            history.persist({ true }, { true }, {
                release.await()
                events += "save turn"
            }, { events += "refresh history" }, { error("unexpected unconfirmed") })
        }
        val mutation = launch(start = CoroutineStart.UNDISPATCHED) {
            history.afterPendingWrites { events += "edit history" }
        }
        assertEquals(emptyList<String>(), events)
        release.complete(Unit)
        turn.join()
        mutation.join()
        assertEquals(listOf("save turn", "refresh history", "edit history"), events)
    }

    @Test
    fun failedSaveIsUnconfirmedWithoutRefreshingOrReplaying() = runBlocking {
        val events = mutableListOf<String>()
        ChatHistoryPersistence().persist({ true }, { true }, {
            events += "save"
            throw IOException("temporary failure")
        }, { events += "refresh" }, { events += "unconfirmed" })
        assertEquals(listOf("save", "unconfirmed"), events)
    }

    @Test
    fun originalConnectionRequiredAndReplacementDoesNotRefresh() = runBlocking {
        val events = mutableListOf<String>()
        val history = ChatHistoryPersistence()
        history.persist({ false }, { true }, { events += "save" },
            { events += "refresh" }, { events += "unconfirmed" })
        var original = true
        history.persist({ original }, { true }, { events += "save"; original = false },
            { events += "refresh" }, { error("acknowledged save") })
        assertEquals(listOf("unconfirmed", "save"), events)
    }

    @Test
    fun cancellationIsNotReportedAsAnUnconfirmedSave() {
        assertThrows(CancellationException::class.java) {
            runBlocking {
                ChatHistoryPersistence().persist({ true }, { true }, { throw CancellationException() },
                    { error("cancelled save must not refresh") }, { error("cancelled coroutine must not report") })
            }
        }
    }

    @Test
    fun refreshCanBeSuppressedAfterSuccessfulSave() = runBlocking {
        var saves = 0
        ChatHistoryPersistence().persist({ true }, { false }, { saves++ },
            { error("refresh disallowed") }, { error("acknowledged save") })
        assertEquals(1, saves)
    }
}
