package com.parux.android.ui.goals

import com.parux.android.core.network.GoalTaskDetailDto
import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Test

class GoalTaskObservationTest {
    @Test
    fun exactDetailDecodesLifecycleAfterSubmission() {
        val supported = listOf("queued", "waiting", "running", "verifying", "blocked", "failed", "completed", "cancelled")
        for (value in supported) {
            val result = Json.decodeFromString<GoalTaskDetailDto>("""{"taskStatus":"$value"}""")
            assertEquals(GoalTaskObservation.valueOf(value.replaceFirstChar { it.uppercase() }),
                GoalTaskObservation.fromWire(result.taskStatus))
        }
    }

    @Test
    fun legacyAndUnknownStatusNeverLookQueuedOrCompleted() {
        for (input in listOf("{}", """{"taskStatus":null}""", """{"taskStatus":"completed "}""",
            """{"taskStatus":"new-server-status"}""")) {
            val result = Json.decodeFromString<GoalTaskDetailDto>(input)
            assertEquals(GoalTaskObservation.Unavailable, GoalTaskObservation.fromWire(result.taskStatus))
        }
    }
}
