using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Provider counts only; no estimate or duration is inferred.
/// Unknown optional fields are compatible with a single known count.
/// Duplicate aggregate evidence or contradictory totals cannot certify any count.</summary>
internal readonly record struct OllamaReportedTokenUsage(int? ReportedPrompt, int? ReportedCompletion, int? Total,
    bool Conflict = false, bool InvalidPrompt = false, bool InvalidCompletion = false,
    int? ReportedCachedPrompt = null, bool InvalidCachedPrompt = false)
{
    internal int? Prompt => InvalidPrompt ? null : ReportedPrompt;
    internal int? Completion => InvalidCompletion ? null : ReportedCompletion;
    internal int? CachedPrompt => !Conflict && !InvalidCachedPrompt && Prompt is int prompt
        && ReportedCachedPrompt is int count && count <= prompt ? count : null;
    internal bool HasCacheEvidence => ReportedCachedPrompt.HasValue || InvalidCachedPrompt;

    internal int? PromptForObservedInput(bool observedInput) =>
        observedInput && Prompt == 0 ? null : Prompt;

    // A provider can report a genuine zero for an immediate stop. Once this exact
    // completion produced tokens, an otherwise consistent zero is not exact evidence.
    internal int? CompletionForObservedOutput(bool observedOutput) =>
        observedOutput && Completion == 0 ? null : Completion;
    internal bool HasEvidence => HasReportedCount || InvalidPrompt || InvalidCompletion;
    internal bool HasReportedCount => Conflict || ReportedPrompt.HasValue || ReportedCompletion.HasValue || Total.HasValue;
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
            bool invalidPrompt = false, invalidCompletion = false, seenCompletionDetails = false;
            JsonElement completionDetails = default;
            JsonElement promptDetails = default;
            bool invalidCache = false;
            var properties = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in usage.EnumerateObject())
            {
                string name = property.Name;
                if (string.Equals(name, "completion_tokens_details", StringComparison.OrdinalIgnoreCase))
                {
                    invalidCompletion |= seenCompletionDetails || name != "completion_tokens_details";
                    completionDetails = property.Value;
                    seenCompletionDetails = true;
                    continue;
                }
                if (string.Equals(name, "prompt_tokens_details", StringComparison.OrdinalIgnoreCase))
                {
                    invalidCache |= name != "prompt_tokens_details" || promptDetails.ValueKind != JsonValueKind.Undefined;
                    promptDetails = property.Value;
                    continue;
                }
                if (!properties.Add(name) || IsUsageCaseAlias(name, "prompt_tokens")
                    || IsUsageCaseAlias(name, "completion_tokens") || IsUsageCaseAlias(name, "total_tokens"))
                    return Conflicting;
                if (name == "prompt_tokens")
                {
                    prompt = Count(property.Value);
                    invalidPrompt = prompt is null && property.Value.ValueKind != JsonValueKind.Null;
                }
                else if (name == "completion_tokens")
                {
                    completion = Count(property.Value);
                    invalidCompletion |= completion is null && property.Value.ValueKind != JsonValueKind.Null;
                }
                else if (name == "total_tokens" && property.Value.ValueKind != JsonValueKind.Null)
                {
                    total = Count(property.Value);
                    if (total is null) return Conflicting;
                }
            }

            if (seenCompletionDetails)
                invalidCompletion |= HasUnrelayedOrInconsistentCompletion(completionDetails, completion);
            int? cache = ReadCachedPrompt(promptDetails, !invalidPrompt ? prompt : null, ref invalidCache);
            return Consistent(prompt, completion, total)
                ? new(prompt, completion, total, InvalidPrompt: invalidPrompt, InvalidCompletion: invalidCompletion,
                    ReportedCachedPrompt: cache, InvalidCachedPrompt: invalidCache)
                : Conflicting;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Conflicting; }
    }

    internal OllamaReportedTokenUsage Merge(OllamaReportedTokenUsage other)
    {
        // A malformed non-null direction never becomes exact again in this reply.
        // Keep seen numeric values for contradiction checks, not for publishing it.
        if (Conflict || other.Conflict || Disagrees(ReportedPrompt, other.ReportedPrompt)
            || Disagrees(ReportedCompletion, other.ReportedCompletion) || Disagrees(Total, other.Total)) return Conflicting;
        var merged = new OllamaReportedTokenUsage(ReportedPrompt ?? other.ReportedPrompt,
            ReportedCompletion ?? other.ReportedCompletion, Total ?? other.Total,
            InvalidPrompt: InvalidPrompt || other.InvalidPrompt,
            InvalidCompletion: InvalidCompletion || other.InvalidCompletion,
            ReportedCachedPrompt: ReportedCachedPrompt ?? other.ReportedCachedPrompt,
            InvalidCachedPrompt: InvalidCachedPrompt || other.InvalidCachedPrompt
                || Disagrees(ReportedCachedPrompt, other.ReportedCachedPrompt));
        return Consistent(merged.ReportedPrompt, merged.ReportedCompletion, merged.Total) ? merged : Conflicting;
    }

    // Optional cache usage is exact only beside the prompt count in this
    // same record, not reconstructed later from a different report or timings.
    private static int? ReadCachedPrompt(JsonElement details, int? prompt, ref bool invalid)
    {
        if (invalid || details.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (details.ValueKind != JsonValueKind.Object) { invalid = true; return null; }
        JsonElement observed = default;
        try
        {
            foreach (JsonProperty field in details.EnumerateObject())
            {
                if (!string.Equals(field.Name, "cached_tokens", StringComparison.OrdinalIgnoreCase)) continue;
                if (field.Name != "cached_tokens" || observed.ValueKind != JsonValueKind.Undefined)
                { invalid = true; return null; }
                observed = field.Value;
            }
        }
        catch (InvalidOperationException) { invalid = true; return null; }
        if (observed.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (Count(observed) is int count && prompt is int exactPrompt && count <= exactPrompt) return count;
        invalid = true;
        return null;
    }

    // A provider can bill audio or rejected predictions in its aggregate
    // completion field even though this bridge did not return those tokens.
    // Unknown or contradictory subset evidence cannot make eval_count exact.
    private static bool HasUnrelayedOrInconsistentCompletion(JsonElement details, int? completion)
    {
        if (details.ValueKind == JsonValueKind.Null) return false;
        if (details.ValueKind != JsonValueKind.Object) return true;
        bool audioSeen = false, rejectedSeen = false, reasoningSeen = false;
        foreach (JsonProperty property in details.EnumerateObject())
        {
            string name = property.Name;
            if (IsUsageCaseAlias(name, "reasoning_tokens")) return true;
            if (name == "reasoning_tokens")
            {
                if (reasoningSeen) return true;
                reasoningSeen = true;
                if (property.Value.ValueKind != JsonValueKind.Null &&
                    (Count(property.Value) is not int reasoning || (reasoning > 0 &&
                        (completion is not int exactCompletion || reasoning > exactCompletion)))) return true;
                // The native aggregate may include reasoning the caller opted
                // not to display. This validates only the same-report subset.
                continue;
            }
            if (IsUsageCaseAlias(name, "audio_tokens") || IsUsageCaseAlias(name, "rejected_prediction_tokens"))
                return true;
            if (name == "audio_tokens")
            {
                if (audioSeen) return true;
                audioSeen = true;
            }
            else if (name == "rejected_prediction_tokens")
            {
                if (rejectedSeen) return true;
                rejectedSeen = true;
            }
            else continue;
            if (property.Value.ValueKind != JsonValueKind.Null && Count(property.Value) != 0) return true;
        }
        return false;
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
