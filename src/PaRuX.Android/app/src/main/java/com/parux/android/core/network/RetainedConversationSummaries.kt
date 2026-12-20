package com.parux.android.core.network

import kotlinx.serialization.KSerializer
import kotlinx.serialization.Serializable
import kotlinx.serialization.SerializationException
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.builtins.MapSerializer
import kotlinx.serialization.builtins.serializer
import kotlinx.serialization.encoding.CompositeDecoder
import kotlinx.serialization.encoding.Decoder
import kotlinx.serialization.encoding.Encoder
import kotlinx.serialization.encoding.decodeStructure
import kotlinx.serialization.json.JsonDecoder
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.decodeFromJsonElement
import java.util.Locale

/** The wire shape remains a JSON array, but only eligible rows reach the history shelf. */
@Serializable(with = RetainedConversationSummariesSerializer::class)
class RetainedConversationSummaries internal constructor(val rows: List<ConversationSummary>)

/**
 * A published shelf row is an admission, not merely a wire value. Referential
 * equality protects callbacks remembered by Compose and publications conflated
 * by StateFlow, including a removed row whose identical wire value reappears.
 */
class RetainedHistoryRow internal constructor(internal val summary: ConversationSummary) {
    internal val id: String get() = summary.id
    internal val title: String get() = summary.title
}

internal fun reconcileRetainedHistoryRows(
    previous: List<RetainedHistoryRow>, admitted: List<ConversationSummary>,
): List<RetainedHistoryRow> {
    val priorByExactId = previous.associateBy { it.id }
    return admitted.map { summary ->
        priorByExactId[summary.id]?.takeIf { it.summary == summary } ?: RetainedHistoryRow(summary)
    }
}

internal object RetainedConversationSummariesSerializer : KSerializer<RetainedConversationSummaries> {
    private val wire = ListSerializer(SummaryRowReader)
    override val descriptor = wire.descriptor

    override fun deserialize(decoder: Decoder): RetainedConversationSummaries {
        val admitted = LinkedHashMap<String, ConversationSummary?>()
        for (row in wire.deserialize(decoder)) {
            for (key in row.identityKeys) {
                val summary = row.summary
                if (!admitted.containsKey(key)) admitted[key] = summary
                else if (admitted[key] != summary) admitted[key] = null
            }
        }
        return RetainedConversationSummaries(admitted.values.filterNotNull())
    }

    private val compactUuid = Regex("[0-9a-f]{32}")
    private val dashedUuid = Regex("[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}")

    // Desktop uses compact UUIDs and Android uses dashed UUIDs. A collision
    // removes the entire group, never changing an admitted row's exact wire ID.
    private fun identityKey(id: String): String {
        val lower = id.lowercase(Locale.ROOT)
        val unwrapped = when {
            lower.startsWith('{') && lower.endsWith('}') ||
                lower.startsWith('(') && lower.endsWith(')') -> lower.substring(1, lower.length - 1)
            else -> lower
        }
        return if (compactUuid.matches(unwrapped) || dashedUuid.matches(unwrapped))
            unwrapped.replace("-", "") else lower
    }

    override fun serialize(encoder: Encoder, value: RetainedConversationSummaries): Nothing =
        throw UnsupportedOperationException("Retained history admission is read-only.")

    private class SummaryRow(val identityKeys: Set<String>, val summary: ConversationSummary?)

    private object SummaryRowReader : KSerializer<SummaryRow> {
        private val keySerializer = String.serializer()
        private val displayFields = listOf("id", "title", "createdUtc", "updatedUtc")
        private val privacyMarker = "isIncognito"
        override val descriptor = MapSerializer(keySerializer, JsonElement.serializer()).descriptor

        override fun deserialize(decoder: Decoder): SummaryRow {
            val json = (decoder as? JsonDecoder)?.json
                ?: throw SerializationException("Expected a JSON history summary.")
            return decoder.decodeStructure(descriptor) {
                val fields = LinkedHashMap<String, JsonElement>()
                val identityKeys = LinkedHashSet<String>()
                var sawPrivacyMarker = false
                var eligible = true
                // Read in wire order, before a JsonObject could erase duplicate keys.
                while (true) {
                    val keyIndex = decodeElementIndex(descriptor)
                    if (keyIndex == CompositeDecoder.DECODE_DONE) break
                    val key = decodeSerializableElement(descriptor, keyIndex, keySerializer)
                    val valueIndex = decodeElementIndex(descriptor)
                    if (valueIndex != keyIndex + 1) throw SerializationException("Invalid history summary.")
                    val value = decodeSerializableElement(descriptor, valueIndex, JsonElement.serializer())
                    val display = displayFields.firstOrNull { it.equals(key, ignoreCase = true) }
                    if (display == "id" && value is JsonPrimitive && value.isString && value.content.isNotBlank())
                        identityKeys.add(identityKey(value.content))
                    if (privacyMarker.equals(key, ignoreCase = true)) {
                        if (sawPrivacyMarker || key != privacyMarker ||
                            value !is JsonPrimitive || value.isString || value.booleanOrNull != false) eligible = false
                        sawPrivacyMarker = true
                    } else if (display != null) {
                        if (display != key || fields.put(display, value) != null) eligible = false
                    }
                }
                // Current Core summaries have no privacy marker. Older explicit ordinary
                // rows are equally eligible, but a private/ambiguous row is not deserialized.
                val summary = if (!eligible || identityKeys.size != 1) null else try {
                    json.decodeFromJsonElement<ConversationSummary>(JsonObject(fields))
                } catch (_: SerializationException) {
                    null
                }
                SummaryRow(identityKeys, summary)
            }
        }

        override fun serialize(encoder: Encoder, value: SummaryRow): Nothing =
            throw UnsupportedOperationException("Retained history admission is read-only.")
    }
}
