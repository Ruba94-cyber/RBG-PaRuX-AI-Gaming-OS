using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Provider counts only; no estimate or duration is inferred.
/// Unknown optional fields are compatible with a single known count.
/// Duplicate evidence or contradictory totals cannot certify any count.</summary>
internal readonly record struct OllamaReportedTokenUsage(int? Prompt, int? Completion, int? Total, bool Conflict = false)
{
    internal bool HasEvidence => Conflict || Prompt.HasValue || Completion.HasValue || Total.HasValue;
    internal static readonly OllamaReportedTokenUsage Conflicting = new(null, null, null, Conflict: true);

    /// <summary>A frame with no choices can carry a usage report, but aggregate or alternate choices
    /// cannot certify the single response PaRuX returns to the Ollama client.</summary>
    internal static bool HasAmbiguousChoice(JsonElement choices)
    {
        if (choices.ValueKind == JsonValueKind.Undefined) return false;
        if (choices.ValueKind != JsonValueKind.Array) return true;
        if (choices.GetArrayLength() == 0) return false;
        if (choices.GetArrayLength() != 1 || choices[0].ValueKind != JsonValueKind.Object) return true;
        bool seen = false;
        foreach (JsonProperty property in choices[0].EnumerateObject())
        {
            string name = property.Name;
            if (!string.Equals(name, "index", StringComparison.OrdinalIgnoreCase)) continue;
            if (name != "index") return true;
            if (seen || Count(property.Value) != 0) return true;
            seen = true;
        }
        return false;
    }

    internal static OllamaReportedTokenUsage Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return default;
        try
        {
            JsonElement usage = default;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                string name = property.Name;
                if (!string.Equals(name, "usage", StringComparison.OrdinalIgnoreCase)) continue;
                if (name != "usage") return Conflicting;
                if (usage.ValueKind != JsonValueKind.Undefined) return Conflicting;
                usage = property.Value;
            }
            if (usage.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return default;
            if (usage.ValueKind != JsonValueKind.Object) return Conflicting;

            int? prompt = null, completion = null, total = null;
            var properties = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in usage.EnumerateObject())
            {
                string name = property.Name;
                if (!properties.Add(name) || IsUsageCaseAlias(name, "prompt_tokens")
                    || IsUsageCaseAlias(name, "completion_tokens") || IsUsageCaseAlias(name, "total_tokens"))
                    return Conflicting;
                if (name == "prompt_tokens") prompt = Count(property.Value);
                else if (name == "completion_tokens") completion = Count(property.Value);
                else if (name == "total_tokens" && property.Value.ValueKind != JsonValueKind.Null)
                {
                    total = Count(property.Value);
                    if (total is null) return Conflicting;
                }
            }

            return Consistent(prompt, completion, total) ? new(prompt, completion, total) : Conflicting;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Conflicting; }
    }

    internal OllamaReportedTokenUsage Merge(OllamaReportedTokenUsage other)
    {
        if (Conflict || other.Conflict || Disagrees(Prompt, other.Prompt)
            || Disagrees(Completion, other.Completion) || Disagrees(Total, other.Total)) return Conflicting;
        var merged = new OllamaReportedTokenUsage(Prompt ?? other.Prompt,
            Completion ?? other.Completion, Total ?? other.Total);
        return Consistent(merged.Prompt, merged.Completion, merged.Total) ? merged : Conflicting;
    }

    // Protocol field names are exact. A differently cased alias is not an
    // unrelated extension and cannot hide conflicting accounting evidence.
    private static bool IsUsageCaseAlias(string name, string canonical) =>
        name != canonical && string.Equals(name, canonical, StringComparison.OrdinalIgnoreCase);

    private static int? Count(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) && count >= 0 ? count : null;

    private static bool Disagrees(int? prior, int? next) => prior.HasValue && next.HasValue && prior != next;

    private static bool Consistent(int? prompt, int? completion, int? total) =>
        total is not int reported || ((prompt ?? 0) <= reported && (completion ?? 0) <= reported
            && (prompt is not int p || completion is not int c || (long)p + c == reported));
}
