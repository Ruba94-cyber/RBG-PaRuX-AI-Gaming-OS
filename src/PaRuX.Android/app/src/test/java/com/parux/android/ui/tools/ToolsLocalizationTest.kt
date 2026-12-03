package com.parux.android.ui.tools

import com.parux.android.R
import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ToolsLocalizationTest {
    @Test
    fun localized_choices_keep_exact_wire_ids() {
        assertEquals(
            listOf("fast" to R.string.tools_research_fast,
                "balanced" to R.string.tools_research_balanced,
                "deep" to R.string.tools_research_deep),
            ToolsResearchMode.entries.map { it.wireId to it.label },
        )
        assertEquals(
            listOf("supervised" to R.string.tools_autopilot_supervised,
                "balanced" to R.string.tools_autopilot_balanced,
                "autonomous" to R.string.tools_autopilot_autonomous),
            ToolsAutopilotMode.entries.map { it.wireId to it.label },
        )
    }

    @Test
    fun actionable_controls_and_local_failures_use_resources_and_live_status() {
        // JVM source assertions complement the app-wide resource parity tests. TalkBack
        // speech and focus behavior still require a native device acceptance run.
        val screen = File("src/main/java/com/parux/android/ui/tools/ToolsScreen.kt").readText()
        val defaults = File("src/main/res/values/strings.xml").readText()
        val italian = File("src/main/res/values-it/strings.xml").readText()
        val relevant = listOf("tools_expand_section", "tools_collapse_section", "tools_internet_control",
            "tools_skill_toggle", "tools_automation_toggle", "tools_runtime_no_status",
            "tools_memory_empty", "tools_model_results_empty", "tools_research_busy",
            "tools_audio_file_unreadable", "tools_image_file_unreadable", "tools_3d_save_failed_safe")
        for (key in relevant) {
            assertTrue("Screen does not use: $key", "R.string.$key" in screen)
            assertTrue("Missing EN: $key", "name=\"$key\"" in defaults)
            assertTrue("Missing IT: $key", "name=\"$key\"" in italian)
        }
        assertFalse("Expandable cards cannot have an unnamed icon action", "contentDescription = null" in screen)
        assertTrue("Local status must be exposed as a polite live region", "liveRegion = LiveRegionMode.Polite" in screen)
        assertTrue("Existing errors need to be visible above the Tools cards",
            screen.indexOf("state.errorMessage") < screen.indexOf("item { RuntimeSection"))
        assertFalse("Do not surface arbitrary local exception details", "e.message" in screen)
        assertTrue("Core status is data, not a client-translated choice", "task.status" in screen)
    }
}
