package com.parux.android.core.network

/** A cold TTS flow may not publish a call after its owning stream has been stopped. */
internal class SpeechCallLifetime<Call : Any> {
    private var stopped = false
    private var admitted: Call? = null

    @Synchronized fun enqueue(call: Call, start: (Call) -> Unit): Boolean {
        if (stopped || admitted != null) return false
        admitted = call
        start(call)
        return true
    }

    @Synchronized fun cancel(stop: (Call) -> Unit) {
        stopped = true
        val call = admitted
        admitted = null
        if (call != null) stop(call)
    }
}
