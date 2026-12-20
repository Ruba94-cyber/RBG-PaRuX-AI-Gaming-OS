using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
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
                if (!HasShareablePrivacyMarker(row, "isIncognito") || !TryReadExactString(row, "id", out string id)
                    || !IsPairedId(id)) return null;
                var summary = row.Deserialize<ConversationSummary>(SummaryJson);
                return summary?.Id == id ? summary : null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return null;
            }
        }

        internal const int MaximumPairedShelfBytes = 16 * 1024 * 1024;

        internal static async Task<IReadOnlyList<ConversationSummary>> ReadShareablePairedShelfAsync(
            HttpResponseMessage response, CancellationToken ct)
        {
            // A modern shelf has one database row per id. A legacy or
            // malformed duplicate can contradict privacy even when the detail
            // lacks its old marker. Withhold only that exact identity.
            using JsonDocument? shelf = await ReadWholePairedJsonAsync(response, MaximumPairedShelfBytes,
                refuseDuplicateProperties: false, ct).ConfigureAwait(false);
            if (shelf is not { RootElement.ValueKind: JsonValueKind.Array }) return Array.Empty<ConversationSummary>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var duplicated = new HashSet<string>(StringComparer.Ordinal);
            var ordinary = new List<ConversationSummary>();
            foreach (JsonElement row in shelf.RootElement.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object) continue;
                try
                {
                    // A case-aliased id is not admissible, but its exact value
                    // can contradict an ordinary row's claim to that same id.
                    foreach (JsonProperty property in row.EnumerateObject())
                        if (string.Equals(property.Name, "id", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.String
                            && property.Value.GetString() is { } id && IsPairedId(id) && !seen.Add(id))
                            duplicated.Add(id);
                    if (ReadShareableSummary(row) is { } summary && TryReadPairedUpdatedUtc(row, out DateTime? updated))
                    {
                        summary.UpdatedUtc = updated ?? default;
                        ordinary.Add(summary);
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
            }
            return ordinary.Where(item => !duplicated.Contains(item.Id)).ToArray();
        }

        // A legal shared upload is bounded by Core's 64 MiB request cap. Allow the
        // small difference for its enclosing response identity and timestamps.
        internal const int MaximumPairedDetailBytes = 64 * 1024 * 1024 + 4096;

        internal static async Task<bool> TryPersistShareablePairedDetailAsync(HttpResponseMessage response,
            string expectedId, Func<string, Conversation?> decode, Func<Conversation, bool> save, CancellationToken ct,
            DateTime? expectedUpdatedUtc = null)
        {
            using JsonDocument? envelope = await ReadWholePairedJsonAsync(response, MaximumPairedDetailBytes,
                refuseDuplicateProperties: true, ct).ConfigureAwait(false);
            if (envelope is null) return false;
            string? detail = ReadShareablePairedDetail(envelope.RootElement, expectedId);
            if (detail is null || !TryReadPairedUpdatedUtc(envelope.RootElement, out DateTime? detailUpdated)
                || (expectedUpdatedUtc is { } expected && detailUpdated != expected)) return false;
            Conversation? conversation = decode(detail);
            if (!IsShareable(conversation) || conversation!.Id != expectedId) return false;
            if (expectedUpdatedUtc is not null) conversation.UpdatedUtc = detailUpdated!.Value;
            ct.ThrowIfCancellationRequested();
            return save(conversation);
        }

        // A missing timestamp is legacy evidence only: it can never replace a
        // local row. A malformed or ambiguous explicit timestamp is not legacy.
        private static bool TryReadPairedUpdatedUtc(JsonElement row, out DateTime? updated)
        {
            updated = null;
            foreach (JsonProperty property in row.EnumerateObject())
            {
                if (!string.Equals(property.Name, "updatedUtc", StringComparison.OrdinalIgnoreCase)) continue;
                if (updated.HasValue || !property.NameEquals("updatedUtc")
                    || property.Value.ValueKind != JsonValueKind.String
                    || property.Value.GetString() is not { } raw
                    || !(raw.EndsWith("Z", StringComparison.Ordinal) || raw.EndsWith("+00:00", StringComparison.Ordinal))
                    || !property.Value.TryGetDateTimeOffset(out DateTimeOffset parsed) || parsed.UtcDateTime == default)
                    return false;
                updated = parsed.UtcDateTime;
            }
            return true;
        }

        internal static async Task<string?> ReadShareablePairedDetailAsync(HttpResponseMessage response,
            string expectedId, CancellationToken ct, int byteLimit = MaximumPairedDetailBytes)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsPairedId(expectedId) || byteLimit is <= 0 or > MaximumPairedDetailBytes) return null;
            using JsonDocument? envelope = await ReadWholePairedJsonAsync(response, byteLimit,
                refuseDuplicateProperties: true, ct).ConfigureAwait(false);
            if (envelope is null) return null;
            string? detail = ReadShareablePairedDetail(envelope.RootElement, expectedId);
            ct.ThrowIfCancellationRequested();
            return detail;
        }

        private static async Task<JsonDocument?> ReadWholePairedJsonAsync(HttpResponseMessage response,
            int byteLimit, bool refuseDuplicateProperties, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            HttpContent content = response.Content;
            if (response.StatusCode != HttpStatusCode.OK
                || response.Headers.NonValidated.Contains("Content-Range")
                || response.Headers.NonValidated.Contains("Content-Length")
                || response.Headers.NonValidated.Contains("Content-Encoding")
                || content.Headers.NonValidated.Contains("Content-Range")
                || content.Headers.NonValidated.Contains("Content-Encoding")
                || !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return null;
            long? declared = content.Headers.ContentLength;
            if ((declared is null && content.Headers.NonValidated.Contains("Content-Length"))
                || declared is <= 0 || declared > byteLimit) return null;
            if (declared.HasValue && (!content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths)
                || !HasSingleContentLength(lengths, declared.Value))) return null;

            try
            {
                await content.LoadIntoBufferAsync(byteLimit, ct).ConfigureAwait(false);
                ReadOnlyMemory<byte> bytes = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (bytes.IsEmpty || bytes.Length > byteLimit || (declared is long count && count != bytes.Length)) return null;
                return JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = !refuseDuplicateProperties });
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException)
            {
                return null;
            }
        }

        internal static string? ReadShareablePairedDetail(JsonElement envelope, string expectedId)
        {
            if (envelope.ValueKind != JsonValueKind.Object || !IsPairedId(expectedId)
                || !HasShareablePrivacyMarker(envelope, "isIncognito")
                || !TryReadExactString(envelope, "id", out string id) || id != expectedId
                || !TryReadExactString(envelope, "documentJson", out string json))
                return null;
            try
            {
                using var document = JsonDocument.Parse(json);
                JsonElement inner = document.RootElement;
                return inner.ValueKind == JsonValueKind.Object
                    && HasShareablePrivacyMarker(inner, nameof(Conversation.IsIncognito))
                    && TryReadExactString(inner, nameof(Conversation.Id), out string innerId) && innerId == expectedId
                    ? json : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static bool IsPairedId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value is "." or ".."
                || !string.Equals(value, value.Trim(), StringComparison.Ordinal)) return false;
            foreach (char ch in value) if (char.IsControl(ch)) return false;
            return true;
        }

        private static bool HasSingleContentLength(IEnumerable<string> values, long declared)
        {
            using var parts = values.GetEnumerator();
            return parts.MoveNext()
                && long.TryParse(parts.Current, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out long count) && count == declared
                && !parts.MoveNext();
        }

        private static bool TryReadExactString(JsonElement row, string canonicalName, out string value)
        {
            value = string.Empty;
            bool found = false;
            foreach (JsonProperty property in row.EnumerateObject())
            {
                if (!string.Equals(property.Name, canonicalName, StringComparison.OrdinalIgnoreCase)) continue;
                if (found || !property.NameEquals(canonicalName) || property.Value.ValueKind != JsonValueKind.String
                    || property.Value.GetString() is not { Length: > 0 } text) return false;
                found = true;
                value = text;
            }
            return found;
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
