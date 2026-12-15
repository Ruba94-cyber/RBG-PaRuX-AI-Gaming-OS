package com.parux.android.ui.chat

/** Serializes native start admission with stop. A retired engine can never acquire another ticket. */
internal class LiveAudioVisitGate {
    private var generation = Any()
    private var retired = false

    @Synchronized fun begin(isActive: () -> Boolean): Any? =
        generation.takeIf { !retired && isActive() }

    @Synchronized fun allows(ticket: Any, isActive: () -> Boolean): Boolean =
        !retired && generation === ticket && isActive()

    @Synchronized fun start(ticket: Any, isActive: () -> Boolean, work: () -> Boolean): Boolean =
        allows(ticket, isActive) && work()

    @Synchronized fun interrupt(stop: () -> Unit) {
        generation = Any()
        stop()
    }

    @Synchronized fun retire(stop: () -> Unit) {
        retired = true
        generation = Any()
        stop()
    }

    @Synchronized fun settle(cleanup: () -> Unit) = cleanup()
}
