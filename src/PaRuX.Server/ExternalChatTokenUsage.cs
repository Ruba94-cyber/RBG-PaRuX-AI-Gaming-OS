using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Exact provider counters from one external terminal report, never derived from timings.</summary>
internal sealed record ExternalChatTokenUsage(int Prompt, int Completion, int? CachedPrompt = null)
{
    internal static ExternalChatTokenUsage? ReadFinalReport(string data)
    {
        if (data.Length > 4096) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(data, new JsonDocumentOptions
            { MaxDepth = 12, AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object
                || !Count(usage, "prompt_tokens", out int prompt) || prompt == 0
                || !Count(usage, "completion_tokens", out int completion)
                || !Count(usage, "total_tokens", out int total)
                || (long)prompt + completion != total) return null;

            // Cache usage is optional. Only accept the provider's same-report prompt subset;
            // bad cache detail must not erase the otherwise validated independent totals.
            int? cached = usage.TryGetProperty("prompt_tokens_details", out var details)
                && details.ValueKind == JsonValueKind.Object
                && Count(details, "cached_tokens", out int count) && count <= prompt
                ? count : null;
            return new(prompt, completion, cached);
        }
        catch (JsonException) { return null; }

        static bool Count(JsonElement usage, string name, out int value)
        {
            value = 0;
            return usage.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number
                && property.TryGetInt32(out value) && value >= 0;
        }
    }

    internal string ToUsageFrame()
    {
        var usage = new Dictionary<string, object>
        {
            ["prompt_tokens"] = Prompt,
            ["completion_tokens"] = Completion,
            ["total_tokens"] = (long)Prompt + Completion
        };
        if (CachedPrompt is >= 0 and int count && count <= Prompt)
            usage["prompt_tokens_details"] = new { cached_tokens = count };
        return "data: " + JsonSerializer.Serialize(new { choices = Array.Empty<object>(), usage }) + "\n\n";
    }
}
