package com.parux.android.ui.chat

import android.os.Build
import android.view.View
import android.view.ViewTreeObserver
import android.view.Window
import android.view.WindowManager.LayoutParams.FLAG_SECURE

/** FLAG_SECURE affects this Activity window only. It is not a storage or pairing setting. */
internal class AndroidPrivateChatWindow(private val window: Window) {
    val lease = PrivateChatWindowLease<View>(
        isOwnedView = { view -> view.isAttachedToWindow && view.rootView === window.decorView },
        readSecure = { window.attributes.flags and FLAG_SECURE != 0 },
        writeSecure = { required -> if (required) window.addFlags(FLAG_SECURE) else window.clearFlags(FLAG_SECURE) },
        afterWindowFrame = ::afterWindowFrame,
    )

    private fun afterWindowFrame(action: () -> Unit): Boolean {
        val decor = window.decorView
        val observer = decor.viewTreeObserver
        if (!decor.isAttachedToWindow || !observer.isAlive) return false
        // Wait for a draw of the protected blank or the replacement ordinary
        // subtree, not merely for a recomposition or a detach callback.
        val nextFrame = Runnable {
            if (decor.isAttachedToWindow && window.decorView === decor) action()
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && decor.isHardwareAccelerated) {
            observer.registerFrameCommitCallback { decor.postOnAnimation(nextFrame) }
        } else {
            val listener = object : ViewTreeObserver.OnDrawListener {
                private var posted = false
                override fun onDraw() {
                    if (posted) return
                    posted = true
                    // Android disallows removing this listener from inside onDraw.
                    decor.post {
                        if (observer.isAlive) observer.removeOnDrawListener(this)
                        decor.postOnAnimation(nextFrame)
                    }
                }
            }
            observer.addOnDrawListener(listener)
        }
        decor.invalidate()
        return true
    }
}
