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

/** The wire shape remains a JSON array, but only eligible rows reach the history shelf. */
@Serializable(with = RetainedConversationSummariesSerializer::class)
class RetainedConversationSummaries internal constructor(val rows: List<ConversationSummary>)

internal object RetainedConversationSummariesSerializer : KSerializer<RetainedConversationSummaries> {
    private val wire = ListSerializer(SummaryRowReader)
    override val descriptor = wire.descriptor

    override fun deserialize(decoder: Decoder) =
        RetainedConversationSummaries(wire.deserialize(decoder).mapNotNull { it.summary })

    override fun serialize(encoder: Encoder, value: RetainedConversationSummaries): Nothing =
        throw UnsupportedOperationException("Retained history admission is read-only.")

    private class SummaryRow(val summary: ConversationSummary?)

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
                SummaryRow(if (eligible) json.decodeFromJsonElement<ConversationSummary>(JsonObject(fields)) else null)
            }
        }

        override fun serialize(encoder: Encoder, value: SummaryRow): Nothing =
            throw UnsupportedOperationException("Retained history admission is read-only.")
    }
}
