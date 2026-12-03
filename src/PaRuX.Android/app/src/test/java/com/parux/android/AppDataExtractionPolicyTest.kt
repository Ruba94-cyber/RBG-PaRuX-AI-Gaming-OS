package com.parux.android

import java.io.File
import javax.xml.parsers.DocumentBuilderFactory
import org.junit.Assert.assertEquals
import org.junit.Test
import org.w3c.dom.Element

/** Manifest/resource contract. This is not a test of migration on a physical Android device. */
class AppDataExtractionPolicyTest {
    private val source = File("src/main")

    @Test
    fun manifestDeclinesLegacyBackupAndWiresModernRules() {
        val manifest = parse("AndroidManifest.xml")
        val app = manifest.elementChildren().single { it.tagName == "application" }
        val android = "http://schemas.android.com/apk/res/android"
        assertEquals("false", app.getAttributeNS(android, "allowBackup"))
        assertEquals("false", app.getAttributeNS(android, "fullBackupContent"))
        assertEquals("@xml/data_extraction_rules", app.getAttributeNS(android, "dataExtractionRules"))
    }

    @Test
    fun cloudBackupAndDeviceTransferExcludeEveryAppStorageDomain() {
        val root = parse("res/xml/data_extraction_rules.xml")
        assertEquals("data-extraction-rules", root.tagName)
        val modes = root.elementChildren()
        assertEquals(listOf("cloud-backup", "device-transfer"), modes.map { it.tagName })
        val domains = setOf("root", "file", "database", "sharedpref", "external",
            "device_root", "device_file", "device_database", "device_sharedpref")
        for (mode in modes) {
            val rules = mode.elementChildren()
            assertEquals(mode.tagName, domains.size, rules.size)
            assertEquals(mode.tagName, domains, rules.map { it.getAttribute("domain") }.toSet())
            for (rule in rules) {
                assertEquals(mode.tagName, "exclude", rule.tagName)
                assertEquals(rule.getAttribute("domain"), ".", rule.getAttribute("path"))
            }
        }
    }

    private fun parse(path: String): Element =
        DocumentBuilderFactory.newInstance().apply {
            isNamespaceAware = true
            setFeature("http://apache.org/xml/features/disallow-doctype-decl", true)
        }.newDocumentBuilder().parse(File(source, path)).documentElement

    private fun Element.elementChildren(): List<Element> =
        (0 until childNodes.length).mapNotNull { childNodes.item(it) as? Element }
}
