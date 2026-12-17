package com.parux.android.ui.chat

import com.parux.android.core.network.ConversationDoc
import com.parux.android.core.network.ConversationDocument
import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerializationException
import kotlinx.serialization.builtins.MapSerializer
import kotlinx.serialization.builtins.serializer
import kotlinx.serialization.encoding.CompositeDecoder
import kotlinx.serialization.encoding.Decoder
import kotlinx.serialization.encoding.Encoder
import kotlinx.serialization.encoding.decodeStructure
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.decodeFromJsonElement

/** A paired (possibly older) Core must not reopen an explicitly private or ambiguous document. */
internal object RetainedChatDocument {
    fun read(json: Json, requestedId: String, document: ConversationDocument): ConversationDoc? {
        if (requestedId.isBlank() || document.id != requestedId) return null
        return try {
            val root = json.decodeFromString(TopLevelGate, document.documentJson)
            val id = root["Id"] as? JsonPrimitive
            if (id?.isString != true || id.content != requestedId) return null
            json.decodeFromJsonElement(ConversationDoc.serializer(), root)
        } catch (_: IllegalArgumentException) {
            // Decoder exceptions can contain raw payload fragments. Do not retain or show them.
            null
        }
    }

    private object TopLevelGate : KSerializer<JsonObject> {
        private val keySerializer = String.serializer()
        override val descriptor = MapSerializer(keySerializer, JsonElement.serializer()).descriptor

        // Read map entries before building a JsonObject: its ordinary decoder
        // would overwrite a preceding private marker with the last equal key.
        override fun deserialize(decoder: Decoder): JsonObject = decoder.decodeStructure(descriptor) {
            val members = LinkedHashMap<String, JsonElement>()
            while (true) {
                val keyIndex = decodeElementIndex(descriptor)
                if (keyIndex == CompositeDecoder.DECODE_DONE) break
                val key = decodeSerializableElement(descriptor, keyIndex, keySerializer)
                if ((key.equals("IsIncognito", ignoreCase = true) &&
                        (key != "IsIncognito" || members.containsKey(key))) ||
                    (key.equals("Id", ignoreCase = true) && (key != "Id" || members.containsKey(key)))) {
                    throw SerializationException("Ambiguous retained history document.")
                }
                val valueIndex = decodeElementIndex(descriptor)
                if (valueIndex != keyIndex + 1) throw SerializationException("Invalid retained history document.")
                val value = decodeSerializableElement(descriptor, valueIndex, JsonElement.serializer())
                if (key == "IsIncognito" &&
                    (value !is JsonPrimitive || value.isString || value.booleanOrNull != false)) {
                    throw SerializationException("Retained history document was not confirmed.")
                }
                members[key] = value
            }
            JsonObject(members)
        }

        override fun serialize(encoder: Encoder, value: JsonObject): Nothing =
            throw UnsupportedOperationException("Retained history admission is read-only.")
    }
}
