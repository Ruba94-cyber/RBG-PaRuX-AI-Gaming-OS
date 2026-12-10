package com.parux.android.ui.goals

enum class GoalTaskObservation {
    Queued, Waiting, Running, Verifying, Blocked, Failed, Completed, Cancelled, Unavailable;

    companion object {
        fun fromWire(value: String?): GoalTaskObservation = when (value) {
            "queued" -> Queued
            "waiting" -> Waiting
            "running" -> Running
            "verifying" -> Verifying
            "blocked" -> Blocked
            "failed" -> Failed
            "completed" -> Completed
            "cancelled" -> Cancelled
            else -> Unavailable
        }
    }
}
