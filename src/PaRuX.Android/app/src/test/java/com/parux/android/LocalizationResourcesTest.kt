package com.parux.android

import java.io.File
import java.util.Locale
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Italian resources must stay in step with the default strings, and screens that were moved to resources must not
 * grow hard-coded user-visible text again. Runs on the JVM from the module directory (Gradle's working directory).
 */
class LocalizationResourcesTest {
    private val res = File("src/main/res")
    private val source = File("src/main/java/com/parux/android")

    private data class Entry(val name: String, val value: String, val translatable: Boolean)

    private fun read(file: File): List<Entry> {
        val text = file.readText()
        val tag = Regex("""<string\s+([^>]*)>(.*?)</string>""", RegexOption.DOT_MATCHES_ALL)
        return tag.findAll(text).map { m ->
            val attrs = m.groupValues[1]
            val name = Regex("""name="([^"]+)"""").find(attrs)!!.groupValues[1]
            Entry(name, m.groupValues[2].trim(), !attrs.contains("""translatable="false""""))
        }.toList()
    }

    private val defaults get() = read(File(res, "values/strings.xml"))

    private fun localeFiles(): List<File> =
        (res.listFiles { f -> f.isDirectory && f.name.startsWith("values-") } ?: emptyArray())
            .map { File(it, "strings.xml") }.filter { it.exists() }

    @Test
    fun italianResourcesExist() {
        assertTrue("values-it/strings.xml must exist", File(res, "values-it/strings.xml").exists())
    }

    @Test
    fun everyTranslatableDefaultStringHasATranslationInEveryLocale() {
        val needed = defaults.filter { it.translatable }.map { it.name }.toSet()
        for (file in localeFiles()) {
            val have = read(file).map { it.name }.toSet()
            val missing = (needed - have).sorted()
            assertTrue("${file.parentFile?.name ?: file.name} is missing translations for: $missing", missing.isEmpty())
        }
    }

    @Test
    fun noLocaleDefinesAKeyThatDoesNotExistInTheDefaults() {
        val all = defaults.map { it.name }.toSet()
        for (file in localeFiles()) {
            val extra = (read(file).map { it.name }.toSet() - all).sorted()
            assertTrue("${file.parentFile?.name ?: file.name} has keys without a default string: $extra", extra.isEmpty())
        }
    }

    @Test
    fun translationsKeepTheFormatPlaceholdersOfTheDefault() {
        val placeholder = Regex("""%(\d+\$)?[sdf]""")
        val byName = defaults.associateBy { it.name }
        for (file in localeFiles()) {
            for (entry in read(file)) {
                val original = byName[entry.name] ?: continue
                assertEquals(
                    "${file.parentFile?.name ?: file.name}/${entry.name}: placeholders differ",
                    placeholder.findAll(original.value).map { it.value }.sorted().toList(),
                    placeholder.findAll(entry.value).map { it.value }.sorted().toList()
                )
            }
        }
    }

    @Test
    fun translationsAreNotEmptyAndDifferFromTheDefaultsExceptWhenExplicitlySame() {
        // These read the same in both languages (brand names, single loan words).
        // The two goal criterion rows hold only an order number and text supplied by the PC.
        val sameInBoth = setOf("goals_requested_criterion", "goals_criterion_review", "media_seconds", "studio_branch", "studio_diff", "tools_3d_torch", "tools_autopilot", "tools_avatar", "tools_internet", "tools_skill_workflow", "settings_auto", "tab_chat", "tab_pc", "tab_media", "media_title", "media_video", "jobs_video", "chat_profile_standard", "chat_profile_uncensored", "chat_model_auto")
        val byName = defaults.associateBy { it.name }
        for (file in localeFiles()) {
            for (entry in read(file)) {
                assertTrue("${entry.name} is empty", entry.value.isNotBlank())
                val original = byName[entry.name] ?: continue
                if (entry.name !in sameInBoth) {
                    assertTrue("${file.parentFile?.name ?: file.name}/${entry.name} is still the English text", entry.value != original.value)
                }
            }
        }
    }

    @Test
    fun preferredContextDisplaysExactTokensWithLocalizedGrouping() {
        val format = defaults.single { it.name == "settings_context_token_count" }
        assertTrue("The common integer format is not locale-specific text", !format.translatable)
        val italian = Locale.forLanguageTag("it-IT")
        val presets = listOf(
            Triple(16_384, "16,384", "16.384"),
            Triple(65_536, "65,536", "65.536"),
            Triple(524_288, "524,288", "524.288"),
            Triple(1_048_576, "1,048,576", "1.048.576"),
        )
        for ((tokens, english, italianText) in presets) {
            assertEquals(english, String.format(Locale.US, format.value, tokens))
            assertEquals(italianText, String.format(italian, format.value, tokens))
        }
    }

    @Test
    fun mediaGalleryLocalizesEmptyStateSaveAndShareIncludingSafeFailures() {
        val gallery = File(source, "ui/media/MediaScreen.kt").readText()
        val required = setOf(
            "media_empty_hint", "media_save_success", "media_save_failed", "media_save_failed_detail",
            "media_share_chooser", "media_share_failed", "media_share_failed_detail",
            "media_transfer_disconnected", "media_transfer_http", "media_transfer_empty",
            "media_save_destination_create", "media_save_destination_open", "media_transfer_too_large"
        )
        val defaultsByName = defaults.associateBy { it.name }
        val italianByName = read(File(res, "values-it/strings.xml")).associateBy { it.name }
        for (key in required) {
            assertTrue("Media gallery does not use " + key, "R.string." + key in gallery)
            assertTrue("Missing default media gallery label: " + key, defaultsByName.getValue(key).value.isNotBlank())
            assertTrue("Missing Italian media gallery label: " + key, italianByName.getValue(key).value.isNotBlank())
        }
        assertEquals("Qui trovi le immagini e i video che generi o ricevi.", italianByName.getValue("media_empty_hint").value)
        assertEquals("Condividi contenuto multimediale con", italianByName.getValue("media_share_chooser").value)
        assertTrue("Do not display arbitrary exception messages in the media gallery", "e.message" !in gallery)
    }

    /**
     * Screens that already read their text from resources. A hard-coded literal in a Text(...), contentDescription or title there
     * fails the build; the remaining screens are tracked by a count that may only go down.
     */
    private val migrated = setOf("ui/settings/SettingsScreen.kt", "ui/chat/ChatScreen.kt", "ui/media/MediaScreen.kt")

    // Every screen and ViewModel under ui/ is now held to zero hard-coded user-visible text.
    private val remainingHardCoded = emptyMap<String, Int>()

    /** Not user-visible: a model system prompt and a debug-only JSON placeholder. */
    private val notUserVisible = listOf("You are working inside the explicitly selected PaRuX Project", "{\\\"v\\\":1")

    private val composeText = Regex(
        """(?:Text\(\s*|text\s*=\s*|contentDescription\s*=\s*|title\s*=\s*\{?\s*Text\(\s*|label\s*=\s*\{\s*Text\(\s*)"((?:[^"\\]|\\.)*)""""
    )

    private fun literalCount(file: File): Int = file.readLines().sumOf { line ->
        composeText.findAll(line).count { match ->
            val literal = match.groupValues[1]
            // Only the fixed words count: interpolated values (${...}, $name) are data, not translatable text.
            val words = literal.replace(Regex("""\$\{[^}]*\}"""), "").replace(Regex("""\$[A-Za-z_]\w*"""), "")
            notUserVisible.none { literal.startsWith(it) } && Regex("[A-Za-z]{3,}").containsMatchIn(words)
        }
    }

    @Test
    fun migratedScreensHaveNoHardCodedUserVisibleText() {
        for (relative in migrated) {
            val count = literalCount(File(source, relative))
            assertEquals("$relative still has hard-coded Compose text; use stringResource", 0, count)
        }
    }

    @Test
    fun screensNotYetMigratedDoNotGrowNewHardCodedText() {
        val grown = remainingHardCoded.filter { (relative, allowed) -> literalCount(File(source, relative)) > allowed }
            .mapValues { (relative, allowed) -> "now ${literalCount(File(source, relative))}, allowed $allowed" }
        assertTrue("New hard-coded Compose text (use stringResource): $grown", grown.isEmpty())
        // Any other screen file is held to zero.
        val others = source.walkTopDown().filter { it.isFile && it.extension == "kt" && it.path.replace('\\', '/').contains("/ui/") }
            .map { it.relativeTo(source).path.replace('\\', '/') }
            .filter { it !in remainingHardCoded && it !in migrated && literalCount(File(source, it)) > 0 }
            .map { it + " (" + literalCount(File(source, it)) + ")" }
            .toList()
        assertTrue("Hard-coded Compose text in files outside the tracked list: $others", others.isEmpty())
    }
}
