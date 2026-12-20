using System.Globalization;
using System.Net;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>
/// Bounded response parsing for explicit OpenAI-compatible API calls.
/// Does not log provider content or secrets. Streaming is handled by the caller.
/// </summary>
public static class ExplicitApiResponseReader
{
    public const int MaxResponseBytes = 2 * 1024 * 1024;

    internal sealed record Usage(long PromptTokens, long CompletionTokens);
    internal sealed record Completion(string Text, Usage? Usage);

    public static async Task<string> ReadTextAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        Completion completion = await ReadCompletionAsync(response, cancellationToken).ConfigureAwait(false);
        return completion.Text;
    }

    internal static async Task<Completion> ReadCompletionAsync(
        HttpResponseMessage response, CancellationToken cancellationToken, string? expectedModel = null)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Content is null)
            throw new InvalidDataException("Remote API response has no content.");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Remote API response was unsuccessful.");

        bool wholeResponse = response.StatusCode == HttpStatusCode.OK
            && !response.Headers.NonValidated.Contains("Content-Range")
            && !response.Content.Headers.NonValidated.Contains("Content-Range");
        long? expectedLength = null;
        if (response.Content.Headers.NonValidated.TryGetValues("Content-Length", out var rawLengths))
        {
            if (rawLengths.Count == 1
                && long.TryParse(rawLengths.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long declaredLength))
                expectedLength = declaredLength;
            else
                wholeResponse = false;
        }
        if (response.Content.Headers.ContentLength is long length && length > MaxResponseBytes)
            throw new InvalidDataException("Remote API response exceeds the allowed size.");

        await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        while (true)
        {
            int read = await input.ReadAsync(chunk.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaxResponseBytes)
                throw new InvalidDataException("Remote API response exceeds the allowed size.");
            buffer.Write(chunk, 0, read);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(buffer.ToArray());
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Remote API response is not valid JSON.");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("error", out _))
                throw new InvalidDataException("Remote API response reported a provider error.");
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("choices", out JsonElement choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 ||
                choices[0].ValueKind != JsonValueKind.Object ||
                !choices[0].TryGetProperty("message", out JsonElement message) ||
                message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("content", out JsonElement content) ||
                content.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Remote API response has no text completion.");

            string text = content.GetString() ?? string.Empty;
            Usage? usage = null;
            try
            {
                // The paid path dispatched a nonempty role-bearing chat prompt.
                // Zero prompt tokens cannot establish its actual cost. Likewise, a
                // delivered completion cannot be represented by zero output tokens.
                // Partial or contradictory HTTP framing also cannot certify its exact cost.
                // Keep the text independently of contradictory accounting.
                if (TryReadUsage(root, expectedModel, out long promptTokens, out long completionTokens)
                    && (expectedModel is null || (wholeResponse
                        && (expectedLength is null || expectedLength == buffer.Length)
                        && promptTokens > 0 && IsSinglePrimaryChoice(root, choices, message)))
                    && (completionTokens > 0 || text.Length == 0))
                    usage = new Usage(promptTokens, completionTokens);
            }
            catch (InvalidOperationException)
            {
                // A lazily decoded malformed property or model string cannot
                // certify accounting, but is independent of valid reply text.
            }
            return new Completion(text, usage);
        }
    }

    // The paid path returns only one choice. An aggregate for alternate
    // choices, or an ambiguous choice identity, cannot certify its usage.
    private static bool IsSinglePrimaryChoice(JsonElement root, JsonElement choices, JsonElement message)
    {
        if (choices.GetArrayLength() != 1) return false;
        bool seenChoices = false;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, "choices", StringComparison.OrdinalIgnoreCase)) continue;
            if (seenChoices || !property.NameEquals("choices")) return false;
            seenChoices = true;
        }

        bool seenIndex = false;
        foreach (JsonProperty property in choices[0].EnumerateObject())
        {
            if (!string.Equals(property.Name, "index", StringComparison.OrdinalIgnoreCase)) continue;
            if (seenIndex || !property.NameEquals("index")
                || property.Value.ValueKind != JsonValueKind.Number
                || !property.Value.TryGetInt32(out int index) || index != 0)
                return false;
            seenIndex = true;
        }
        return seenChoices && HasUniqueProtocolMember(choices[0], "message")
            && HasUniqueProtocolMember(message, "content");
    }

    private static bool HasUniqueProtocolMember(JsonElement element, string canonical)
    {
        bool seen = false;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, canonical, StringComparison.OrdinalIgnoreCase)) continue;
            if (seen || !property.NameEquals(canonical)) return false;
            seen = true;
        }
        return seen;
    }

    private static bool TryReadUsage(JsonElement root, string? expectedModel, out long promptTokens, out long completionTokens)
    {
        promptTokens = 0;
        completionTokens = 0;
        bool sawUsage = false, sawModel = false;
        JsonElement usage = default;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            // The granted price is for the dispatched model, not an explicitly
            // different or ambiguous returned model. An omitted label cannot
            // certify actual cost for the exact approved model.
            if (string.Equals(property.Name, "model", StringComparison.OrdinalIgnoreCase))
            {
                if (!property.NameEquals("model") || sawModel || property.Value.ValueKind != JsonValueKind.String
                    || property.Value.GetString() is not { Length: > 0 } model
                    || (expectedModel is not null && !string.Equals(model, expectedModel, StringComparison.Ordinal)))
                    return false;
                sawModel = true;
                continue;
            }

            if (!property.NameEquals("usage"))
            {
                if (string.Equals(property.Name, "usage", StringComparison.OrdinalIgnoreCase)) return false;
                continue;
            }
            if (sawUsage) return false;
            sawUsage = true;
            usage = property.Value;
        }

        if ((expectedModel is not null && !sawModel)
            || !sawUsage || usage.ValueKind != JsonValueKind.Object) return false;

        bool sawPrompt = false, sawCompletion = false, sawTotal = false;
        long total = 0;
        foreach (JsonProperty property in usage.EnumerateObject())
        {
            if (property.NameEquals("prompt_tokens"))
            {
                if (sawPrompt || !ReadCount(property.Value, out promptTokens)) return false;
                sawPrompt = true;
            }
            else if (property.NameEquals("completion_tokens"))
            {
                if (sawCompletion || !ReadCount(property.Value, out completionTokens)) return false;
                sawCompletion = true;
            }
            else if (property.NameEquals("total_tokens"))
            {
                if (sawTotal || !ReadCount(property.Value, out total)) return false;
                sawTotal = true;
            }
            else if (string.Equals(property.Name, "prompt_tokens", StringComparison.OrdinalIgnoreCase)
                || string.Equals(property.Name, "completion_tokens", StringComparison.OrdinalIgnoreCase)
                || string.Equals(property.Name, "total_tokens", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        // Some compatible providers omit total. If present, it must agree;
        // subtraction avoids overflow when comparing separately reported counts.
        return sawPrompt && sawCompletion &&
               (!sawTotal || (total >= promptTokens && total - promptTokens == completionTokens));

        static bool ReadCount(JsonElement element, out long count)
        {
            count = 0;
            return element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out count) && count >= 0;
        }
    }
}
