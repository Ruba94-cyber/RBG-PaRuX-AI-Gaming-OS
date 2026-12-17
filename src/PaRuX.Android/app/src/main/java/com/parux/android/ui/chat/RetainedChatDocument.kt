package com.parux.android.ui.chat

import com.parux.android.core.network.ChatMessageDoc
import com.parux.android.core.network.ConversationDoc
import com.parux.android.core.network.ConversationDocument
import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerializationException
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.builtins.MapSerializer
import kotlinx.serialization.builtins.serializer
import kotlinx.serialization.descriptors.SerialDescriptor
import kotlinx.serialization.encoding.CompositeDecoder
import kotlinx.serialization.encoding.Decoder
import kotlinx.serialization.encoding.Encoder
import kotlinx.serialization.encoding.decodeStructure
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.decodeFromJsonElement

/** Local UI ownership for one history open and its follow-up media lookup. */
internal class RetainedChatOpenVisit {
    class Ticket internal constructor()

    private var current: Ticket? = null

    fun begin(): Ticket = Ticket().also { current = it }
    fun retire() { current = null }
    fun owns(ticket: Ticket): Boolean = current === ticket
}

/** A paired (possibly older) Core must not reopen an explicitly private or ambiguous document. */
internal object RetainedChatDocument {
    fun read(json: Json, requestedId: String, document: ConversationDocument): ConversationDoc? {
        if (requestedId.isBlank() || document.id != requestedId) return null
        return try {
            val root = json.decodeFromString(topLevelGate, document.documentJson)
            val id = root["Id"] as? JsonPrimitive
            if (id?.isString != true || id.content != requestedId) return null
            json.decodeFromJsonElement(ConversationDoc.serializer(), root)
        } catch (_: IllegalArgumentException) {
            // Decoder exceptions can contain raw payload fragments. Do not retain or show them.
            null
        }
    }

    @OptIn(ExperimentalSerializationApi::class)
    private fun fields(descriptor: SerialDescriptor): List<String> =
        (0 until descriptor.elementsCount).map(descriptor::getElementName)

    private val messageList = ListSerializer(ObjectGate(fields(ChatMessageDoc.serializer().descriptor)))
    private val topLevelGate = ObjectGate(fields(ConversationDoc.serializer().descriptor) + "IsIncognito",
        topLevel = true)

    private class ObjectGate(private val consumedFields: List<String>, private val topLevel: Boolean = false) :
        KSerializer<JsonObject> {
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
                val consumed = consumedFields.firstOrNull { it.equals(key, ignoreCase = true) }
                if (consumed != null && (key != consumed || members.containsKey(consumed))) {
                    throw SerializationException("Ambiguous retained history document.")
                }
                val valueIndex = decodeElementIndex(descriptor)
                if (valueIndex != keyIndex + 1) throw SerializationException("Invalid retained history document.")
                val value = if (topLevel && key == "Messages")
                    JsonArray(decodeSerializableElement(descriptor, valueIndex, messageList))
                else decodeSerializableElement(descriptor, valueIndex, JsonElement.serializer())
                if (topLevel && key == "IsIncognito" &&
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
