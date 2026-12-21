using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Optional accounting for one buffered Messages reply. No client-facing
/// cache read is inferred from silence, fallback, timings or prompt length.</summary>
internal sealed record AnthropicPromptCacheRead(int Prompt, int Output, int Cached)
{
    internal sealed record WholeResponse(string ExpectedModel, long? DeclaredBytes);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaximumEvidenceBytes = 64 * 1024;

    internal static WholeResponse? Capture(HttpResponseMessage response, string? expectedModel)
    {
        if (!IsLabel(expectedModel) || response.StatusCode != HttpStatusCode.OK
            || response.Headers.NonValidated.Contains("Content-Range") || response.Headers.NonValidated.Contains("Content-Length")
            || response.Content.Headers.NonValidated.Contains("Content-Range")
            || response.Content.Headers.NonValidated.Contains("Content-Encoding")
            || !response.Content.Headers.NonValidated.TryGetValues("Content-Type", out var contentTypes) || contentTypes.Count != 1
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || (response.Content.Headers.ContentType?.CharSet is { } charset
                && !string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))) return null;

        long? expectedBytes = null;
        if (response.Content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths))
        {
            if (lengths.Count != 1
                || !long.TryParse(lengths.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long length)
                || length is <= 0 or > MaximumEvidenceBytes) return null;
            expectedBytes = length;
        }
        return new(expectedModel!, expectedBytes);
    }

    // Only the already buffered response is read. There is no second HTTP
    // request and inability to obtain the optional proof does not erase text.
    internal static async Task<AnthropicPromptCacheRead?> ObserveBufferedAsync(WholeResponse whole, HttpContent content,
        string deliveredBody, CancellationToken deadline, CancellationToken caller)
    {
        try
        {
            caller.ThrowIfCancellationRequested();
            await using Stream held = await content.ReadAsStreamAsync(deadline).ConfigureAwait(false);
            if (!held.CanSeek || held.Position != 0 || held.Length is <= 0 or > MaximumEvidenceBytes
                || (whole.DeclaredBytes is long length && held.Length != length)) return null;
            byte[] bytes = new byte[(int)held.Length];
            await held.ReadExactlyAsync(bytes, deadline).ConfigureAwait(false);
            deadline.ThrowIfCancellationRequested();
            caller.ThrowIfCancellationRequested();
            if (held.ReadByte() != -1 || StrictUtf8.GetString(bytes) != deliveredBody) return null;
            return ReadEvidence(bytes, whole.ExpectedModel);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException
            or DecoderFallbackException or NotSupportedException or JsonException) { return null; }
    }

    private static AnthropicPromptCacheRead? ReadEvidence(byte[] bytes, string expectedModel)
    {
        using JsonDocument document = JsonDocument.Parse(bytes,
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Aliased(root, "id", "model", "error", "choices", "usage")
            || !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || !IsLabel(id.GetString())
            || !root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String || model.GetString() != expectedModel
            || root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null
            || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() != 1 || choices[0].ValueKind != JsonValueKind.Object) return null;
        JsonElement choice = choices[0];
        if (Aliased(choice, "index", "finish_reason", "message") || !Count(choice, "index", out int index) || index != 0
            || !choice.TryGetProperty("finish_reason", out var stop) || stop.ValueKind != JsonValueKind.String
            || stop.GetString() is not ("stop" or "length")
            || !choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || Aliased(message, "role", "content", "tool_calls", "function_call", "refusal", "audio", "reasoning", "reasoning_content", "thinking")
            || !message.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String || role.GetString() != "assistant"
            || !message.TryGetProperty("content", out var text) || text.ValueKind != JsonValueKind.String
            || HasUnrelayedFields(message)
            || !root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object
            || Aliased(usage, "prompt_tokens", "completion_tokens", "total_tokens", "prompt_tokens_details", "completion_tokens_details")
            || !Count(usage, "prompt_tokens", out int prompt) || prompt <= 0
            || !Count(usage, "completion_tokens", out int output) || (output == 0 && text.GetString() is { Length: > 0 })
            || !Count(usage, "total_tokens", out int total) || (long)prompt + output != total
            || !usage.TryGetProperty("prompt_tokens_details", out var details) || details.ValueKind != JsonValueKind.Object
            || Aliased(details, "cached_tokens") || !Count(details, "cached_tokens", out int cached) || cached > prompt
            || !PlainTextOutputTotals(usage)) return null;
        return new(prompt, output, cached);
    }

    private static bool PlainTextOutputTotals(JsonElement usage)
    {
        if (!usage.TryGetProperty("completion_tokens_details", out var details) || details.ValueKind == JsonValueKind.Null)
            return true;
        return details.ValueKind == JsonValueKind.Object
            && !Aliased(details, "reasoning_tokens", "audio_tokens", "rejected_prediction_tokens")
            && ZeroOrAbsent(details, "reasoning_tokens") && ZeroOrAbsent(details, "audio_tokens")
            && ZeroOrAbsent(details, "rejected_prediction_tokens");

        static bool ZeroOrAbsent(JsonElement details, string name) =>
            !details.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null
            || Count(details, name, out int count) && count == 0;
    }

    private static bool HasUnrelayedFields(JsonElement message)
    {
        foreach (string field in new[] { "tool_calls", "function_call", "refusal", "audio", "reasoning", "reasoning_content", "thinking" })
        {
            if (!message.TryGetProperty(field, out JsonElement value) || value.ValueKind == JsonValueKind.Null) continue;
            if (field == "tool_calls" && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0) continue;
            if (value.ValueKind == JsonValueKind.String && value.GetString() == string.Empty) continue;
            return true;
        }
        return false;
    }

    private static bool IsLabel(string? value) => value is { Length: > 0 and <= 256 }
        && !value.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)) && !value.Contains('\uFFFD');

    private static bool Count(JsonElement value, string name, out int result)
    {
        result = 0;
        return value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt32(out result) && result >= 0;
    }

    private static bool Aliased(JsonElement value, params string[] names) =>
        value.EnumerateObject().Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Name, names));
}
