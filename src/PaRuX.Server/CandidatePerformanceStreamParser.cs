using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Invalid performance stream carrying a bounded, non-sensitive diagnostic code (never model text).
/// InvalidDataException is sealed, so the code travels in Exception.Data.</summary>
internal static class PerformanceStreamException
{
    internal const string CodeKey = "parux.failure_code";
    internal static InvalidDataException Create(string code, string message)
    {
        var ex = new InvalidDataException(message);
        ex.Data[CodeKey] = code;
        return ex;
    }
    internal static string? CodeOf(Exception ex) => ex.Data[CodeKey] as string;
}

/// <summary>Strict parser for the bounded OpenAI-compatible SSE stream used by the Candidate workload.</summary>
internal sealed class CandidatePerformanceStreamParser
{
    private static readonly string[] FrameFields = ["error", "model", "object", "choices", "timings", "usage", "system_fingerprint"];
    private static readonly string[] ChoiceFields = ["index", "delta", "message", "text"];
    private static readonly string[] UsageFields = ["prompt_tokens", "completion_tokens", "total_tokens", "prompt_tokens_details", "completion_tokens_details"];
    private static readonly string[] CompletionDetailFields = ["reasoning_tokens", "audio_tokens", "rejected_prediction_tokens"];
    private static readonly string[] TimingFields = ["prompt_n", "prompt_ms", "predicted_n", "predicted_ms", "cache_n"];

    private readonly string _alias;
    private readonly int _maxTokens;
    private string _finishReason = "";
    private int? _observedUsageCompletionTokens, _observedReasoningTokens;
    private int? _observedUsagePromptTokens, _observedUsageTotalTokens;
    private int? _observedUsageCachedTokens, _observedTimingCachedTokens;
    private bool _finishedUsagePromptCount, _finishedUsageTotalCount, _finishedCacheCount;
    private readonly List<string> _data = new();
    private string _eventName = "";
    private string? _completionId;
    private string? _providerFingerprint;
    private bool _sawUnidentifiedEvidence;
    private bool IsMessage => _eventName is "" or "message";
    private double? _firstVisibleMilliseconds;
    private int _promptTokens;
    private double _promptMilliseconds;
    private int _generatedTokens;
    private double _decodeMilliseconds;
    private bool _finished;
    private bool _sawFinishedTiming;
    private bool _sawTerminalUsageCompletionTokens;
    private bool _done;
    private bool _sawModel;
    private bool _sawUsageOnlyFrame;

    internal CandidatePerformanceStreamParser(string alias, int maxTokens = CandidateTextPerformanceWorkload.MaxTokens)
    {
        _alias = alias;
        _maxTokens = maxTokens;
    }

    internal void AcceptLine(string line, double elapsedMilliseconds, bool isTerminated = true)
    {
        if (!isTerminated)
            throw PerformanceStreamException.Create("stream_incomplete", "Local performance stream ended inside a line.");
        if (_done)
        {
            if (line.Length == 0) return;
            throw new InvalidDataException("Data followed the SSE end marker.");
        }
        if (line.Length == 0) { ProcessEvent(elapsedMilliseconds); return; }
        if (line.StartsWith(':')) return;
        if (line == "data") _data.Add("");
        else if (line.StartsWith("data:", StringComparison.Ordinal))
        {
            string value = line[5..];
            _data.Add(value.StartsWith(' ') ? value[1..] : value);
        }
        else if (line == "event") _eventName = "";
        else if (line.StartsWith("event:", StringComparison.Ordinal))
        {
            string value = line[6..];
            _eventName = value.StartsWith(' ') ? value[1..] : value;
        }
    }

    internal TextPerformanceCompletion Complete(double completionMilliseconds)
    {
        // A supported runtime may end immediately after the physical [DONE] line.
        // Wait until EOF for this exception so a later event field cannot make a
        // custom event look like a dispatched completion.
        if (IsMessage && _data.Count == 1 && _data[0] == "[DONE]")
            ProcessEvent(completionMilliseconds);
        if (_data.Count > 0 || !_done || !_finished || !_sawFinishedTiming || !_sawModel || _firstVisibleMilliseconds is not double first
            || !double.IsFinite(first) || first < 0
            || _promptTokens <= 0 || _generatedTokens <= 0
            || !Positive(_promptMilliseconds) || !Positive(_decodeMilliseconds)
            || !Positive(completionMilliseconds) || _firstVisibleMilliseconds > completionMilliseconds)
            throw PerformanceStreamException.Create("stream_incomplete", "Incomplete local performance stream.");
        // "length" is a valid deterministic end only when generation stopped exactly at the workload's
        // max_tokens bound and the server's own usage and timings frames agree; anything else is untrusted.
        if ((_observedUsageCompletionTokens is int reported && reported != _generatedTokens)
            || (_observedReasoningTokens is int reasoning && reasoning >= _generatedTokens))
            throw UsageDisagrees();
        if (_finishReason == "length"
            && (!_sawTerminalUsageCompletionTokens || _generatedTokens != _maxTokens))
            throw PerformanceStreamException.Create("length_not_at_bound",
                "Performance stream ended by length before the exact token bound.");
        if (_generatedTokens > _maxTokens)
            throw PerformanceStreamException.Create("stream_invalid", "Performance stream exceeded its generation bound.");
        // Usage describes the whole prompt. Do not equate it with the
        // runtime's timed prompt evaluation count, which may exclude cached work.
        if (_observedUsageTotalTokens is int total
            && (_observedUsagePromptTokens is int prompt
                ? (long)prompt + _generatedTokens != total
                : _generatedTokens > total))
            throw UsageDisagrees();
        // Both optional fields count cache hits for this completion. A missing
        // value is unknown, not zero. A reported whole prompt may exceed its
        // timed evaluation, but cannot be smaller than its disjoint measured
        // and cached portions. Equality is not required for older accounting.
        if (_observedUsageCachedTokens is int usageCache && _observedTimingCachedTokens is int timingCache
            && usageCache != timingCache)
            throw UsageDisagrees();
        int? wholePrompt = _observedUsagePromptTokens ??
            (_observedUsageTotalTokens is int observedTotal ? observedTotal - _generatedTokens : null);
        int? cachedPrompt = _observedUsageCachedTokens ?? _observedTimingCachedTokens;
        if (!CoherentPromptObservation(_promptTokens, wholePrompt, cachedPrompt))
            throw UsageDisagrees();
        // Interim counts still participate in contradiction checks, but do
        // not certify the terminal repetition's whole prompt or cache state.
        int? finishedWholePrompt = _finishedUsagePromptCount ? _observedUsagePromptTokens
            : _finishedUsageTotalCount ? _observedUsageTotalTokens - _generatedTokens : null;
        return new(_promptTokens, _promptMilliseconds, _generatedTokens, _decodeMilliseconds,
            completionMilliseconds, first, _finishReason)
        {
            WholePromptTokens = finishedWholePrompt,
            CachedPromptTokens = _finishedCacheCount ? cachedPrompt : null
        };
    }

    internal static bool CoherentPromptObservation(int timed, int? whole, int? cached) =>
        cached is not < 0 && (whole is null || (long)timed + (cached ?? 0) <= whole.Value);

    private void ProcessEvent(double elapsedMilliseconds)
    {
        bool isMessage = IsMessage;
        bool isError = _eventName == "error";
        _eventName = "";
        if (_data.Count == 0) return;
        if (isError)
            throw PerformanceStreamException.Create("stream_provider_error", "Local performance stream reported a provider error.");
        if (!isMessage) { _data.Clear(); return; }
        string payload = string.Join("\n", _data);
        _data.Clear();
        if (payload == "[DONE]") { _done = true; return; }
        using JsonDocument doc = JsonDocument.Parse(payload,
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid local performance stream event.");
        if (root.TryGetProperty("error", out JsonElement error) && error.ValueKind != JsonValueKind.Null)
            throw PerformanceStreamException.Create("stream_provider_error", "Local performance stream reported a provider error.");
        if (HasCaseAlias(root, FrameFields)) throw AmbiguousMeasurement();
        if (_sawUsageOnlyFrame) throw new InvalidDataException("Data followed the terminal usage frame.");

        // A declared object type can distinguish a streaming chat choice from a
        // buffered or legacy completion. Omission remains transport-bound.
        if (HasNonNull(root, "object", out JsonElement objectType)
            && (objectType.ValueKind != JsonValueKind.String
                || !objectType.ValueEquals("chat.completion.chunk")))
            throw BadAssistantOutput();
        if (root.TryGetProperty("system_fingerprint", out JsonElement fingerprint)
            && fingerprint.ValueKind != JsonValueKind.Null)
        {
            string? observed = fingerprint.ValueKind == JsonValueKind.String ? fingerprint.GetString() : null;
            // Optional provider metadata is not evidence of trust, but conflicting
            // reports cannot describe one measured runtime in this completion.
            if (observed is not { Length: > 0 and <= 160 } || observed.Any(ch => ch is < '!' or > '~')
                || (_providerFingerprint is not null && _providerFingerprint != observed))
                throw PerformanceStreamException.Create("stream_provider_fingerprint_invalid",
                    "Local performance events did not identify one provider fingerprint.");
            _providerFingerprint ??= observed;
        }
        // The benchmark issues one completion. Do not combine visible output,
        // finish or timing evidence from two explicitly identified completions.
        // Entirely ID-less older responses remain transport-bound. Once an ID
        // is supplied, every frame contributing evidence must identify it.
        if (root.EnumerateObject().Any(property => property.Name != "id"
            && string.Equals(property.Name, "id", StringComparison.OrdinalIgnoreCase)))
            throw BadCompletionIdentity();
        bool contributesEvidence = root.TryGetProperty("model", out _) || root.TryGetProperty("choices", out _)
            || root.TryGetProperty("usage", out _) || root.TryGetProperty("timings", out _);
        if (root.TryGetProperty("id", out JsonElement identifier))
        {
            string? observed = identifier.ValueKind == JsonValueKind.String ? identifier.GetString() : null;
            if (_sawUnidentifiedEvidence || observed is not { Length: > 0 and <= 160 }
                || observed.Any(ch => ch is < '!' or > '~')
                || (_completionId is not null && !string.Equals(_completionId, observed, StringComparison.Ordinal)))
                throw BadCompletionIdentity();
            _completionId ??= observed;
        }
        else if (contributesEvidence)
        {
            if (_completionId is not null) throw BadCompletionIdentity();
            _sawUnidentifiedEvidence = true;
        }

        if (root.TryGetProperty("model", out JsonElement model)
            && (model.ValueKind != JsonValueKind.String || model.GetString() != _alias))
            throw new InvalidDataException("Unexpected model in local performance stream.");
        if (root.TryGetProperty("model", out _)) _sawModel = true;
        bool hasUsage = root.TryGetProperty("usage", out JsonElement usage);
        bool hasTerminalUsage = false;
        if (root.TryGetProperty("choices", out JsonElement choices))
        {
            if (choices.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Invalid local performance stream choice.");
            if (choices.GetArrayLength() == 0)
            {
                if (!_finished || !hasUsage
                    || usage.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid terminal usage-only performance frame.");
                hasTerminalUsage = _sawUsageOnlyFrame = true;
            }
            else
            {
                if (choices.GetArrayLength() != 1)
                    throw new InvalidDataException("Invalid local performance stream choice.");
                JsonElement choice = choices[0];
                if (choice.ValueKind != JsonValueKind.Object || !choice.TryGetProperty("index", out JsonElement index)
                    || index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int ix) || ix != 0)
                    throw new InvalidDataException("Invalid local performance stream index.");
                if (HasCaseAlias(choice, ChoiceFields)) throw AmbiguousMeasurement();

                // A buffered chat message or legacy text alongside a delta is
                // another output shape, not supplemental timing metadata.
                if (HasNonNull(choice, "message", out _) || HasNonNull(choice, "text", out _))
                    throw BadAssistantOutput();
                if (choice.TryGetProperty("delta", out JsonElement delta) && delta.ValueKind != JsonValueKind.Null)
                {
                    if (delta.ValueKind != JsonValueKind.Object)
                        throw BadAssistantOutput();
                    ValidateAssistantDelta(delta, _finished);
                    if (delta.TryGetProperty("content", out JsonElement content))
                    {
                        if (content.ValueKind != JsonValueKind.String && content.ValueKind != JsonValueKind.Null)
                            throw new InvalidDataException("Invalid visible content delta.");
                        if (content.ValueKind == JsonValueKind.String)
                        {
                            string? text = content.GetString();
                            if (_finished && !string.IsNullOrEmpty(text))
                                throw PerformanceStreamException.Create("content_after_finish",
                                    "Performance stream carried content after the finish frame.");
                            if (_firstVisibleMilliseconds is null && ContainsVisibleText(text))
                                _firstVisibleMilliseconds = elapsedMilliseconds;
                        }
                    }
                }
                if (choice.EnumerateObject().Any(property => property.Name != "finish_reason"
                    && string.Equals(property.Name, "finish_reason", StringComparison.OrdinalIgnoreCase)))
                    throw BadFinish();
                if (choice.TryGetProperty("finish_reason", out JsonElement finish)
                    && finish.ValueKind != JsonValueKind.Null)
                {
                    if (finish.ValueKind != JsonValueKind.String) throw BadFinish();
                    if (_finished)
                        throw PerformanceStreamException.Create("finish_reason_repeated",
                            "Performance stream repeated its finish frame.");
                    string reason = finish.GetString() ?? "";
                    if (reason is not ("stop" or "length"))
                        throw BadFinish();
                    _finishReason = reason;
                    _finished = true;
                }
            }
        }
        // Treat every explicit usage count as part of this one completion, not just
        // the usage-only frame. A contradictory inline count cannot be discarded in
        // favour of the terminal count, and inline usage alone cannot certify a cap.
        if (hasUsage && usage.ValueKind != JsonValueKind.Null)
        {
            if (usage.ValueKind != JsonValueKind.Object)
                throw PerformanceStreamException.Create("stream_invalid", "Invalid local performance stream usage.");
            if (HasCaseAlias(usage, UsageFields)) throw AmbiguousMeasurement();
            _finishedUsagePromptCount |= ObserveUsageCount(usage, "prompt_tokens", 0, ref _observedUsagePromptTokens) && _finished;
            _finishedUsageTotalCount |= ObserveUsageCount(usage, "total_tokens", 1, ref _observedUsageTotalTokens) && _finished;
            if (usage.TryGetProperty("prompt_tokens_details", out JsonElement details)
                && details.ValueKind != JsonValueKind.Null)
            {
                if (details.ValueKind != JsonValueKind.Object)
                    throw PerformanceStreamException.Create("stream_invalid", "Invalid local performance prompt usage details.");
                if (HasCaseAlias(details, "cached_tokens")) throw AmbiguousMeasurement();
                _finishedCacheCount |= ObserveUsageCount(details, "cached_tokens", 0, ref _observedUsageCachedTokens) && _finished;
            }
            if (HasNonNull(usage, "completion_tokens_details", out JsonElement completionDetails))
            {
                if (completionDetails.ValueKind != JsonValueKind.Object
                    || HasCaseAlias(completionDetails, CompletionDetailFields))
                    throw AmbiguousMeasurement();
                if (HasNonNull(completionDetails, "reasoning_tokens", out _))
                    ObserveUsageCount(completionDetails, "reasoning_tokens", 0, ref _observedReasoningTokens);

                // This benchmark witnesses one visible text answer, not audio
                // or tokens from rejected speculative output. Absent/null/zero
                // fields remain compatible with runtimes that omit details.
                if (HasUnsupportedOutputCount(completionDetails, "audio_tokens")
                    || HasUnsupportedOutputCount(completionDetails, "rejected_prediction_tokens"))
                    throw UsageDisagrees();
            }
            if (ObserveUsageCount(usage, "completion_tokens", 1, ref _observedUsageCompletionTokens))
                _sawTerminalUsageCompletionTokens |= hasTerminalUsage;
        }
        if (root.TryGetProperty("timings", out JsonElement timings))
        {
            if (timings.ValueKind == JsonValueKind.Object && HasCaseAlias(timings, TimingFields)) throw AmbiguousMeasurement();
            if (!PositiveInt(timings, "prompt_n", out int promptTokens)
                || !PositiveDouble(timings, "prompt_ms", out double promptMilliseconds)
                || !PositiveInt(timings, "predicted_n", out int generatedTokens)
                || !PositiveDouble(timings, "predicted_ms", out double decodeMilliseconds))
                throw new InvalidDataException("Invalid local performance stream timings.");
            _finishedCacheCount |= ObserveUsageCount(timings, "cache_n", 0, ref _observedTimingCachedTokens) && _finished;
            // Interim timing evidence cannot certify the eventual completion on its own.
            // Accept timing on the finish frame (processed above) or a later message.
            _sawFinishedTiming |= _finished;
            // A second frame may repeat the exact snapshot but cannot rewrite any metric used
            // in the comparison. Keep the first coherent tuple instead of last-frame-wins.
            if (_promptTokens != 0 && (_promptTokens != promptTokens || _promptMilliseconds != promptMilliseconds
                    || _generatedTokens != generatedTokens || _decodeMilliseconds != decodeMilliseconds))
                throw new InvalidDataException("Local performance stream timings disagree between frames.");
            (_promptTokens, _promptMilliseconds, _generatedTokens, _decodeMilliseconds) =
                (promptTokens, promptMilliseconds, generatedTokens, decodeMilliseconds);
        }
    }

    private static bool HasUnsupportedOutputCount(JsonElement details, string field) =>
        HasNonNull(details, field, out JsonElement count)
        && (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int tokens) || tokens != 0);

    private static bool ObserveUsageCount(JsonElement usage, string name, int minimum, ref int? observed)
    {
        if (!usage.TryGetProperty(name, out JsonElement count)) return false;
        if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int tokens) || tokens < minimum)
            throw PerformanceStreamException.Create("stream_invalid", "Invalid local performance usage count.");
        if (observed is int previous && previous != tokens) throw UsageDisagrees();
        observed = tokens;
        return true;
    }

    private static InvalidDataException UsageDisagrees() =>
        PerformanceStreamException.Create("usage_timings_disagree", "Local performance usage and timing evidence is inconsistent.");

    // This workload asks for one assistant text answer (with optional local
    // reasoning), not tool calls or a different output modality. A malformed
    // role or a mixed completion cannot certify the recorded timing/count.
    private static void ValidateAssistantDelta(JsonElement delta, bool finished)
    {
        foreach (JsonProperty property in delta.EnumerateObject())
        {
            string name = property.Name;
            // Hidden output is still generation. Only absent/null/empty
            // reasoning placeholders may accompany post-finish accounting.
            if (finished && property.Value.ValueKind != JsonValueKind.Null
                && (name.Equals("reasoning_content", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("reasoning", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("thinking", StringComparison.OrdinalIgnoreCase))
                && (property.Value.ValueKind != JsonValueKind.String || !property.Value.ValueEquals("")))
                throw PerformanceStreamException.Create("content_after_finish",
                    "Performance stream carried content after the finish frame.");
            if (name is not ("role" or "content" or "tool_calls" or "function_call" or "audio" or "refusal"))
            {
                if (name.Equals("role", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("content", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("tool_calls", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("function_call", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("audio", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("refusal", StringComparison.OrdinalIgnoreCase))
                    throw BadAssistantOutput();
                continue; // Runtime metadata and native reasoning are not changes of modality.
            }

            JsonElement value = property.Value;
            if (value.ValueKind == JsonValueKind.Null || name == "content") continue;
            bool valid = name switch
            {
                "role" => value.ValueKind == JsonValueKind.String && value.GetString() == "assistant",
                "tool_calls" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0,
                "refusal" => value.ValueKind == JsonValueKind.String && value.GetString() == "",
                _ => false
            };
            if (!valid) throw BadAssistantOutput();
        }
    }

    private static InvalidDataException BadAssistantOutput() =>
        PerformanceStreamException.Create("stream_invalid", "Local performance response was not one assistant text completion.");

    // Whitespace, control/format scalars and known default-ignorable ranges
    // cannot witness output on their own. This is not a glyph/rendering check.
    private static bool ContainsVisibleText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (Rune rune in text.EnumerateRunes())
            if (!Rune.IsWhiteSpace(rune)
                && Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format)
                && !IsDefaultIgnorableNonFormat(rune.Value))
                return true;
        return false;
    }

    // Non-Format portions of Unicode Default_Ignorable_Code_Point, including
    // reserved positions. Do not ignore ordinary combining marks or punctuation.
    private static bool IsDefaultIgnorableNonFormat(int value) => value is
        0x034F or 0x115F or 0x1160 or 0x3164 or 0xFFA0
        or (>= 0x17B4 and <= 0x17B5)
        or (>= 0x180B and <= 0x180F)
        or 0x2065
        or (>= 0xFE00 and <= 0xFE0F)
        or (>= 0xFFF0 and <= 0xFFF8)
        or (>= 0xE0000 and <= 0xE0FFF);

    private static bool HasCaseAlias(JsonElement element, params string[] canonicalFields)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            string name = property.Name;
            foreach (string field in canonicalFields)
                if (name != field && string.Equals(name, field, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static InvalidDataException AmbiguousMeasurement() =>
        PerformanceStreamException.Create("stream_invalid", "Local performance stream supplied ambiguous measurement fields.");

    private static InvalidDataException BadFinish() =>
        PerformanceStreamException.Create("finish_reason_invalid", "Local performance stream reported an invalid finish reason.");

    private static InvalidDataException BadCompletionIdentity() =>
        PerformanceStreamException.Create("stream_completion_identity_invalid",
            "Local performance events did not identify one completion.");

    private static bool HasNonNull(JsonElement owner, string name, out JsonElement value) =>
        owner.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;
    private static bool PositiveInt(JsonElement value, string name, out int number)
    {
        number = 0;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field)
            && field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out number) && number > 0;
    }
    private static bool PositiveDouble(JsonElement value, string name, out double number)
    {
        number = 0;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement field)
            && field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out number) && Positive(number);
    }
}
