using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>Bind the optional provider counts to the exact text that the buffered Responses bridge
/// is about to relay. A missing witness never changes the reply, its finish or its continuation.</summary>
internal static class ResponsesBufferedUsageWitness
{
    internal const int MaximumEvidenceCharacters = 1024 * 1024;
    private static readonly string[] RootFields = ["object", "id", "model", "error", "choices", "usage"];
    private static readonly string[] ChoiceFields = ["index", "finish_reason", "message", "delta", "text"];
    private static readonly string[] MessageFields =
        ["role", "content", "refusal", "audio", "reasoning_content", "reasoning", "thinking", "function_call", "tool_calls"];
    private static readonly string[] TextBlockFields =
        ["type", "text", "content", "refusal", "audio", "reasoning_content", "reasoning", "thinking", "function_call", "tool_calls"];
    private static readonly string[] UsageFields =
        ["prompt_tokens", "completion_tokens", "total_tokens", "completion_tokens_details"];
    private static readonly string[] OutputDetailFields =
        ["reasoning_tokens", "audio_tokens", "rejected_prediction_tokens"];

    internal static JsonNode? Read(string body, string relayedText, string? observedFinish)
    {
        if (body.Length > MaximumEvidenceCharacters || observedFinish is not ("stop" or "length")) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body, new JsonDocumentOptions
                { MaxDepth = 32, AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || HasCaseAlias(root, RootFields)
                || !IsAbsent(root, "error")
                || root.TryGetProperty("object", out var envelope) && !IsString(envelope, "chat.completion")
                || !OptionalIdentity(root, "id") || !OptionalIdentity(root, "model")
                || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() != 1)
                return null;

            JsonElement choice = choices[0];
            if (choice.ValueKind != JsonValueKind.Object || HasCaseAlias(choice, ChoiceFields)
                || choice.TryGetProperty("index", out var index) && !IsInteger(index, 0)
                || !IsEmptyText(choice, "text")
                || !IsAbsent(choice, "delta")
                || !choice.TryGetProperty("finish_reason", out var finish) || !IsString(finish, observedFinish)
                || !choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                || HasCaseAlias(message, MessageFields)
                || !message.TryGetProperty("role", out var role) || !IsString(role, "assistant")
                || !IsEmptyText(message, "refusal")
                || !IsEmptyText(message, "reasoning_content") || !IsEmptyText(message, "reasoning") || !IsEmptyText(message, "thinking")
                || !IsAbsent(message, "audio") || !IsAbsent(message, "function_call")
                || message.TryGetProperty("tool_calls", out var tools) && tools.ValueKind != JsonValueKind.Null
                    && (tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() != 0)
                || !RelaysAllText(message, relayedText))
                return null;

            // This bridge dispatches a rendered conversation, not an empty tokenizer
            // probe. A reported input zero cannot certify that prompt. Output zero
            // remains possible when a validated assistant turn is genuinely empty.
            if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object
                || HasCaseAlias(usage, UsageFields)
                || !usage.TryGetProperty("prompt_tokens", out var prompt) || prompt.ValueKind != JsonValueKind.Number
                || !prompt.TryGetInt32(out int input) || input <= 0)
                return null;
            if (usage.TryGetProperty("completion_tokens_details", out var details) && details.ValueKind != JsonValueKind.Null
                && (details.ValueKind != JsonValueKind.Object || HasCaseAlias(details, OutputDetailFields)
                    || OutputDetailFields.Any(name => !IsAbsent(details, name)
                        && details.TryGetProperty(name, out var value) && !IsInteger(value, 0))))
                return null;
            // Responses' existing typed usage mapper checks arithmetic, numeric bounds,
            // detail presence and the nonempty-output zero rule.
            return JsonNode.Parse(usage.GetRawText());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        { return null; }
    }

    private static bool RelaysAllText(JsonElement assistant, string relayedText)
    {
        if (!assistant.TryGetProperty("content", out var value) || value.ValueKind == JsonValueKind.Null)
            return relayedText.Length == 0;
        if (value.ValueKind == JsonValueKind.String)
            return IsString(value, relayedText);
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 64) return false;

        // ExtractContentText joins the visible nonblank text blocks with newlines.
        // Do not certify a count if it dropped other kinds of content or blank blocks.
        var parts = new List<string>();
        foreach (var part in value.EnumerateArray())
        {
            string? text;
            if (part.ValueKind == JsonValueKind.String) text = part.GetString();
            else if (part.ValueKind == JsonValueKind.Object && !HasCaseAlias(part, TextBlockFields)
                && part.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() is "text" or "input_text" or "output_text"
                && part.TryGetProperty("text", out var field) && field.ValueKind == JsonValueKind.String
                && IsAbsent(part, "content") && IsEmptyText(part, "refusal") && IsAbsent(part, "audio")
                && IsEmptyText(part, "reasoning_content") && IsEmptyText(part, "reasoning") && IsEmptyText(part, "thinking")
                && IsAbsent(part, "function_call") && IsAbsent(part, "tool_calls"))
                text = field.GetString();
            else return false;
            if (string.IsNullOrWhiteSpace(text)) return false;
            parts.Add(text);
        }
        return string.Equals(string.Join("\n", parts), relayedText, StringComparison.Ordinal);
    }

    private static bool OptionalIdentity(JsonElement root, string key) =>
        !root.TryGetProperty(key, out var value)
        || value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 256 } id
            && !id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || char.IsSurrogate(c));

    private static bool HasCaseAlias(JsonElement element, string[] fields) =>
        element.EnumerateObject().Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Name, fields));

    private static bool IsAbsent(JsonElement parent, string name) =>
        !parent.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null;
    private static bool IsEmptyText(JsonElement parent, string name) =>
        IsAbsent(parent, name) || parent.TryGetProperty(name, out var field) && IsString(field, "");
    private static bool IsString(JsonElement field, string expected) =>
        field.ValueKind == JsonValueKind.String && string.Equals(field.GetString(), expected, StringComparison.Ordinal);
    private static bool IsInteger(JsonElement field, int expected) =>
        field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out int number) && number == expected;
}
