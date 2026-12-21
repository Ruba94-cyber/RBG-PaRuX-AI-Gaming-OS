package com.parux.android.ui.chat

import org.junit.Assert.*
import org.junit.Test
import java.io.File

class PrivateChatWindowLeaseTest {
    private class InertWindow(initiallySecure: Boolean = false) {
        var flag = initiallySecure
        var root = Any()
        var noWrite = false
        var noFrame = false
        var throwWrite = false
        var throwAfterWrite = false
        var throwRead = false
        val writes = mutableListOf<Boolean>()
        val frames = mutableListOf<() -> Unit>()
        val lease = PrivateChatWindowLease<Any>(
            isOwnedView = { it === root },
            readSecure = { if (throwRead) error("unavailable attributes") else flag },
            writeSecure = {
                writes.add(it)
                if (throwWrite) error("unavailable window")
                if (!noWrite) flag = it
                if (throwAfterWrite) error("uncertain window update")
            },
            afterWindowFrame = { if (noFrame) false else frames.add(it) },
        )
        fun frame(index: Int = frames.lastIndex) { frames[index]() }
        fun arm(visit: Any) {
            assertTrue(lease.acquire(visit, root))
            var ready: Boolean? = null
            lease.confirmAfterProtectedFrame(visit, root) { ready = it }
            assertNull(ready)
            frame()
            assertEquals(true, ready)
        }
    }

    @Test
    fun nothingIsVisibleBeforeConfirmedAcquireAndNoOrdinaryVisitSetsTheFlag() {
        val window = InertWindow()
        val visit = Any()
        assertFalse(window.lease.permits(visit, window.root))
        assertTrue(window.writes.isEmpty())
        assertTrue(window.lease.acquire(visit, window.root))
        assertTrue(window.flag)
        assertFalse(window.lease.permits(visit, window.root))
        var admitted: Boolean? = null
        window.lease.confirmAfterProtectedFrame(visit, window.root) { admitted = it }
        assertNull(admitted)
        assertFalse(window.lease.permits(visit, window.root))
        window.frame()
        assertEquals(true, admitted)
        assertTrue(window.lease.permits(visit, window.root))
        assertFalse(window.lease.permits(Any(), window.root))
        assertEquals(listOf(true), window.writes)
    }

    @Test
    fun unconfirmedSettingAndWrongWindowFailClosedWithoutPublishingPixels() {
        val window = InertWindow()
        val visit = Any()
        assertFalse(window.lease.acquire(visit, Any()))
        assertTrue(window.writes.isEmpty())
        window.throwRead = true
        assertFalse(window.lease.acquire(visit, window.root))
        assertTrue(window.writes.isEmpty())
        window.throwRead = false
        window.noWrite = true
        assertFalse(window.lease.acquire(visit, window.root))
        assertFalse(window.lease.permits(visit, window.root))
        window.lease.retire(visit)
        window.frame()
        assertEquals(listOf(true), window.writes)

        window.noWrite = false
        window.throwWrite = true
        assertFalse(window.lease.acquire(Any(), window.root))
        assertFalse(window.flag)
        window.throwWrite = false
        window.throwAfterWrite = true
        val uncertain = Any()
        assertFalse(window.lease.acquire(uncertain, window.root))
        assertTrue(window.flag)
        assertFalse(window.lease.permits(uncertain, window.root))
    }

    @Test
    fun retirementWaitsForOrdinaryFrameAndDoesNotTouchPresecuredWindow() {
        val window = InertWindow()
        val visit = Any()
        window.arm(visit)
        window.lease.retire(visit)
        assertTrue(window.flag)
        assertFalse(window.lease.permits(visit, window.root))
        window.frame()
        assertFalse(window.flag)
        assertEquals(listOf(true, false), window.writes)

        val presecured = InertWindow(initiallySecure = true)
        presecured.arm(visit)
        val presecuredFrames = presecured.frames.size
        presecured.lease.retire(visit)
        assertTrue(presecured.flag)
        assertEquals(presecuredFrames, presecured.frames.size)
        assertTrue(presecured.writes.isEmpty())
    }

    @Test
    fun oldReleaseCannotClearASuccessorEvenAfterAnotherRetirement() {
        val window = InertWindow()
        val first = Any()
        val second = Any()
        val third = Any()
        window.arm(first)
        window.lease.retire(first)
        val firstRelease = window.frames.lastIndex
        window.arm(second)
        window.lease.retire(first)
        window.frame(firstRelease)
        assertTrue(window.lease.permits(second, window.root))
        assertEquals(listOf(true), window.writes)
        window.lease.retire(second)
        val secondRelease = window.frames.lastIndex
        window.arm(third)
        window.lease.retire(third)
        val thirdRelease = window.frames.lastIndex
        window.frame(secondRelease)
        assertTrue(window.flag)
        window.frame(thirdRelease)
        assertEquals(listOf(true, false), window.writes)
        window.frame(thirdRelease) // At most one clear from the current callback.
        assertEquals(listOf(true, false), window.writes)
    }

    @Test
    fun detachedAndUnschedulableViewDoNotGrantContentOrUnsafeImmediateClear() {
        val window = InertWindow()
        val visit = Any()
        val oldRoot = window.root
        window.arm(visit)
        window.root = Any()
        assertFalse(window.lease.permits(visit, oldRoot))
        assertFalse(window.lease.permits(visit, window.root))
        window.noFrame = true
        window.lease.retire(visit)
        assertTrue(window.flag)
        assertEquals(1, window.frames.size)

        val changedWindow = InertWindow()
        assertFalse(changedWindow.lease.permits(visit, changedWindow.root))
        assertTrue(changedWindow.writes.isEmpty())
    }

    @Test
    fun retiredOrUnavailableBlankFrameCannotPublishPrivatePixels() {
        val window = InertWindow()
        val first = Any(); val second = Any()
        assertTrue(window.lease.acquire(first, window.root))
        var outdated: Boolean? = null
        window.lease.confirmAfterProtectedFrame(first, window.root) { outdated = it }
        val waiting = window.frames.lastIndex
        window.lease.retire(first)
        window.arm(second)
        window.frame(waiting)
        assertNull(outdated)
        assertFalse(window.lease.permits(first, window.root))

        val noFrame = InertWindow()
        val visit = Any()
        assertTrue(noFrame.lease.acquire(visit, noFrame.root))
        noFrame.noFrame = true
        var answer: Boolean? = null
        noFrame.lease.confirmAfterProtectedFrame(visit, noFrame.root) { answer = it }
        assertEquals(false, answer)
        assertFalse(noFrame.lease.permits(visit, noFrame.root))
    }

    @Test
    fun actualComposeGatesPrivateTranscriptErrorAndComposerOnTheActivityLease() {
        val base = generateSequence(File(requireNotNull(System.getProperty("user.dir")))) { it.parentFile }
            .map { File(it, "src/PaRuX.Android/app/src/main/java/com/parux/android") }
            .first { File(it, "MainActivity.kt").isFile }
        val host = File(base, "MainActivity.kt").readText()
        val view = File(base, "ui/chat/ChatScreen.kt").readText()
        assertTrue(host.contains("private val privateChatWindow by lazy"))
        assertTrue(host.contains("ChatScreen(chatViewModel, privateChatWindow)"))
        assertTrue(view.contains("DisposableEffect(windowLease, windowVisit, privateLaneCurrent)"))
        assertTrue(view.contains("privateLaneCurrent && windowAdmitted == true && windowLease.permits(windowVisit, privateView)"))
        assertTrue(view.contains("state.incognito && privateChatVisible -> state.current.messages"))
        assertTrue(view.contains("!state.incognito && ordinaryChatVisible -> state.current.messages"))
        assertTrue(view.contains("!state.incognito || privateChatVisible"))
        assertTrue(view.contains("if (!composerIncognito || privateChatVisible) Composer("))
        val send = view.substringAfter("fun isPrivateComposerCurrent(): Boolean {").substringBefore("\n    }")
        assertTrue(send.contains("windowLease.permits(windowVisit, privateView)"))
        val platform = File(base, "ui/chat/AndroidPrivateChatWindow.kt").readText()
        assertTrue(platform.contains("view.isAttachedToWindow && view.rootView === window.decorView"))
        assertTrue(platform.contains("window.addFlags(FLAG_SECURE) else window.clearFlags(FLAG_SECURE)"))
        assertTrue(platform.contains("registerFrameCommitCallback"))
        assertTrue(platform.contains("addOnDrawListener"))
    }
}
