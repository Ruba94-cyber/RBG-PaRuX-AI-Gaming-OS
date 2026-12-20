using System;
using System.Collections.Generic;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    internal static class DesktopChatWireHistory
    {
        internal const string SharedCompletionPath = "/api/v1/chat/completions";
        internal const string IncognitoCompletionPath = "/api/v1/chat/incognito/completions";

        internal static string CompletionPath(bool incognito) =>
            incognito ? IncognitoCompletionPath : SharedCompletionPath;

        // Private turns carry only the current in-memory text history, not references
        // to persisted conversations, projects, document scopes or executable skills.
        internal static void ApplyIncognitoPolicy(ChatCompletionRequest request)
        {
            request.Incognito = true;
            request.IncludeConversationHistory = false;
            request.ConversationId = null;
            request.Documents = null;
            request.SkillId = null;
            request.SkillParameters.Clear();
            request.ComputerUseConsent = false;
            request.ForcedModelRoute = null;
            request.PresetId = null;
        }

        internal static bool IsAdmittedPrivateReplyFrame(string data)
        {
            try
            {
                using var frame = JsonDocument.Parse(data);
                if (frame.RootElement.ValueKind != JsonValueKind.Object) return false;
                foreach (JsonProperty field in frame.RootElement.EnumerateObject())
                    if (string.Equals(field.Name, "parux_event", StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return false;
            }
        }

        internal static bool IsShareable(Conversation? conversation) =>
            conversation is { IsIncognito: false } && !string.IsNullOrEmpty(conversation.Id);

        private static readonly JsonSerializerOptions SummaryJson = new(JsonSerializerDefaults.Web);

        // A private legacy shelf row must not cause the client to retrieve its
        // document, even if the corresponding legacy body has no privacy marker.
        internal static ConversationSummary? ReadShareableSummary(JsonElement row)
        {
            if (row.ValueKind != JsonValueKind.Object) return null;
            try
            {
                if (!HasShareablePrivacyMarker(row, "isIncognito")) return null;
                var summary = row.Deserialize<ConversationSummary>(SummaryJson);
                return string.IsNullOrEmpty(summary?.Id) ? null : summary;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return null;
            }
        }

        // Older Core or local archives can carry documents from before the store
        // privacy gate. Never let duplicate/case-aliased values overwrite private.
        internal static bool HasShareablePrivacyMarker(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return false;
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.ValueKind == JsonValueKind.Object
                    && HasShareablePrivacyMarker(document.RootElement, nameof(Conversation.IsIncognito));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return false;
            }
        }

        private static bool HasShareablePrivacyMarker(JsonElement row, string canonicalName)
        {
            bool seen = false;
            foreach (JsonProperty property in row.EnumerateObject())
            {
                if (!string.Equals(property.Name, canonicalName, StringComparison.OrdinalIgnoreCase)) continue;
                if (seen || !property.NameEquals(canonicalName)
                    || property.Value.ValueKind != JsonValueKind.False) return false;
                seen = true;
            }
            return true; // Missing marker remains compatible with ordinary older rows.
        }

        internal static bool HasUsableContinuation(IReadOnlyList<ChatMessage> history) =>
            history.Count > 0 && !ChatCharacterReferencePolicy.IsLocalTurn(history[^1]) &&
            string.Equals(history[^1].Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
            !history[^1].IsError && !string.IsNullOrWhiteSpace(history[^1].Content);

        internal static IEnumerable<ChatMessage> Select(
            IReadOnlyList<ChatMessage> history, bool continueFinalMessage)
        {
            for (int index = 0; index < history.Count; index++)
            {
                ChatMessage message = history[index];
                if (ChatCharacterReferencePolicy.IsLocalTurn(message)) continue;
                if (string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
                    (message.IsStreaming || message.TextInterruption != null) &&
                    !(continueFinalMessage && index == history.Count - 1))
                    continue;

                // ChatMessage has no reliable answer-to-question link. Preserve the original
                // user context rather than inferring ownership by adjacency.
                yield return message;
            }
        }
    }
}
