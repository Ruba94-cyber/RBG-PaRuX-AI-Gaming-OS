package com.parux.android.ui.chat

/** One main-thread controller belongs to one Activity window, across Chat compositions. */
internal class PrivateChatWindowLease<View : Any>(
    private val isOwnedView: (View) -> Boolean,
    private val readSecure: () -> Boolean,
    private val writeSecure: (Boolean) -> Unit,
    private val afterWindowFrame: (() -> Unit) -> Boolean,
) {
    private class Owner<View>(val visit: Any, val view: View) {
        var attributesConfirmed = false
        var frameConfirmed = false
    }

    private var active: Owner<View>? = null
    private var pendingClear: Any? = null
    // We never clear a flag that was already set when the app admitted Incognito.
    private var enabledHere = false

    fun acquire(visit: Any, view: View): Boolean {
        if (!isCurrentView(view)) return false
        val secure = try { readSecure() } catch (_: RuntimeException) { return false }
        val owner = Owner(visit, view)
        active = owner
        pendingClear = null
        if (!secure) {
            enabledHere = true
            try { writeSecure(true) } catch (_: RuntimeException) { return false }
        }
        // Do not feed even one private composition on a failed or unconfirmed write.
        owner.attributesConfirmed = isCurrentView(view) && secureOrFalse()
        return active === owner && owner.attributesConfirmed
    }

    /** Keep the transcript and draft absent while the first protected frame is submitted. */
    fun confirmAfterProtectedFrame(visit: Any, view: View, settled: (Boolean) -> Unit) {
        val owner = active?.takeIf { it.visit === visit && it.view === view } ?: return
        if (!owner.attributesConfirmed || !isCurrentView(view) || !secureOrFalse()) {
            settled(false)
            return
        }
        val scheduled = try {
            afterWindowFrame {
                if (active === owner) {
                    owner.frameConfirmed = isCurrentView(view) && secureOrFalse()
                    settled(owner.frameConfirmed)
                }
            }
        } catch (_: RuntimeException) { false }
        if (!scheduled && active === owner) settled(false)
    }

    fun permits(visit: Any, view: View): Boolean {
        val owner = active ?: return false
        if (!owner.frameConfirmed || owner.visit !== visit || owner.view !== view || !isCurrentView(view)) return false
        return secureOrFalse()
    }

    fun retire(visit: Any) {
        if (active?.visit !== visit) return
        active = null
        if (!enabledHere) return
        val clear = Any()
        pendingClear = clear
        try {
            afterWindowFrame {
                // A successor may already own the same physical Window.
                if (active == null && pendingClear === clear) {
                    pendingClear = null
                    try {
                        if (readSecure()) writeSecure(false)
                        // Relinquish this visit's ownership after the one clear action.
                        enabledHere = false
                    } catch (_: RuntimeException) {
                        // Retain the uncertain flag; nothing issues an unverified second clear.
                    }
                }
            }
        } catch (_: RuntimeException) {
            // The window did not schedule an ordinary frame. Keep protection.
        }
    }

    private fun secureOrFalse(): Boolean =
        try { readSecure() } catch (_: RuntimeException) { false }

    private fun isCurrentView(view: View): Boolean =
        try { isOwnedView(view) } catch (_: RuntimeException) { false }
}
