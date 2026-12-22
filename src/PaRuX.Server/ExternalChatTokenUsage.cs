using System.Text.Json.Nodes;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Exact provider counters from one external terminal report, never derived from timings.</summary>
internal sealed record ExternalChatTokenUsage(int Prompt, int? Completion, int? CachedPrompt = null)
{
    internal static ExternalChatTokenUsage? ReadFinalReport(string data, bool relayedReasoning = false, bool relayedOutput = false) =>
        ReadFinalReportCore(data, relayedReasoning, relayedOutput, promptOnlyModel: null);

    // Direct external Chat can publish its separately observed input count.
    // Other consumers of the shared parser still require complete accounting.
    internal static ExternalChatTokenUsage? ReadExternalFinalReport(string data, bool relayedReasoning, bool relayedOutput,
        string? promptOnlyModel, int? dispatchedOutputCap = null) =>
        ReadFinalReportCore(data, relayedReasoning, relayedOutput, promptOnlyModel, dispatchedOutputCap, checkAcceptedPrediction: true);

    private static ExternalChatTokenUsage? ReadFinalReportCore(string data, bool relayedReasoning, bool relayedOutput,
        string? promptOnlyModel, int? dispatchedOutputCap = null, bool checkAcceptedPrediction = false)
    {
        if (data.Length > 4096) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(data, new JsonDocumentOptions
            { MaxDepth = 12, AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || HasCaseAlias(root, "usage", "choices", "id", "model", "error")
                || root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null
                || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() != 0
                || !root.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object
                || HasCaseAlias(usage, "prompt_tokens", "completion_tokens", "total_tokens")
                || !Count(usage, "prompt_tokens", out int prompt) || prompt == 0) return null;

            int? completion = null;
            if (Count(usage, "completion_tokens", out int measuredCompletion))
            {
                // Zero is legitimate for an empty reply, not when the bridge already relayed output.
                if (measuredCompletion == 0 && (relayedOutput || relayedReasoning)
                    || !Count(usage, "total_tokens", out int total)
                    || (long)prompt + measuredCompletion != total) return null;
                completion = measuredCompletion;
            }
            else if (!AbsentOrNull(usage, "completion_tokens") || !AbsentOrNull(usage, "total_tokens")
                || !CanKeepPromptOnly()) return null;

            bool CanKeepPromptOnly() =>
                promptOnlyModel is not null
                && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() is { Length: > 0 }
                && root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
                && string.Equals(model.GetString(), promptOnlyModel, StringComparison.Ordinal);

            // A provider can include tokens for output this text bridge did
            // not relay, even without sending the corresponding output delta.
            bool invalidAcceptedPrediction = false;
            if (HasCaseAlias(usage, "completion_tokens_details")) return null;
            if (usage.TryGetProperty("completion_tokens_details", out var completionDetails)
                && completionDetails.ValueKind != JsonValueKind.Null)
            {
                if (completionDetails.ValueKind != JsonValueKind.Object
                    || (completion is null && completionDetails.EnumerateObject().Any())
                    || HasCaseAlias(completionDetails, "reasoning_tokens", "audio_tokens", "rejected_prediction_tokens")
                    || HasUnrelayedSubset(completionDetails, "audio_tokens")
                    || HasUnrelayedSubset(completionDetails, "rejected_prediction_tokens")) return null;
                // Accepted prediction tokens are already part of the completion.
                // Do not add them, or certify an aggregate smaller than that subset.
                if (checkAcceptedPrediction)
                    invalidAcceptedPrediction = HasCaseAlias(completionDetails, "accepted_prediction_tokens")
                        || completionDetails.TryGetProperty("accepted_prediction_tokens", out var accepted)
                        && accepted.ValueKind != JsonValueKind.Null
                        && (!Count(completionDetails, "accepted_prediction_tokens", out int acceptedCount)
                            || completion is not int authoritative || acceptedCount > authoritative);

                if (completionDetails.TryGetProperty("reasoning_tokens", out var reasoning)
                    && reasoning.ValueKind != JsonValueKind.Null
                    && (!Count(completionDetails, "reasoning_tokens", out int reasoningCount)
                        || reasoningCount > completion
                        || (reasoningCount > 0) != relayedReasoning
                        || (reasoningCount == completion && relayedOutput)))
                    return null;
            }

            // Cache usage is optional. Only accept the provider's same-report prompt subset;
            // bad cache detail must not erase the otherwise validated independent totals.
            int? cached = !HasCaseAlias(usage, "prompt_tokens_details")
                && usage.TryGetProperty("prompt_tokens_details", out var details)
                && details.ValueKind == JsonValueKind.Object && !HasCaseAlias(details, "cached_tokens")
                && Count(details, "cached_tokens", out int count) && count <= prompt
                ? count : null;
            // An explicit wire cap bounds all generated tokens, including
            // reasoning. Do not equate refused accounting with truncated text.
            if (invalidAcceptedPrediction || dispatchedOutputCap is int cap && completion is int measured && measured > cap)
                return CanKeepPromptOnly() ? new(prompt, null, cached) : null;
            return new(prompt, completion, cached);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }

        // This bridge does not relay audio or rejected predicted output.
        // Missing/null/zero is compatible; malformed or positive evidence is not.
        static bool HasUnrelayedSubset(JsonElement details, string name) =>
            details.TryGetProperty(name, out JsonElement value)
            && value.ValueKind != JsonValueKind.Null
            && (!Count(details, name, out int count) || count != 0);

        static bool AbsentOrNull(JsonElement usage, string name) =>
            !usage.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

        static bool Count(JsonElement usage, string name, out int value)
        {
            value = 0;
            return usage.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number
                && property.TryGetInt32(out value) && value >= 0;
        }
    }

    private static bool HasCaseAlias(JsonElement element, params string[] names)
    {
        foreach (JsonProperty property in element.EnumerateObject())
            if (IsCaseAlias(property.Name, names)) return true;
        return false;
    }

    internal static bool IsCaseAlias(string name, string[] canonicalNames)
    {
        foreach (string canonical in canonicalNames)
            if (name != canonical && string.Equals(name, canonical, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal string ToUsageFrame()
    {
        var usage = new Dictionary<string, object> { ["prompt_tokens"] = Prompt };
        if (Completion is int completion)
        {
            usage["completion_tokens"] = completion;
            usage["total_tokens"] = (long)Prompt + completion;
        }
        if (CachedPrompt is >= 0 and int count && count <= Prompt)
            usage["prompt_tokens_details"] = new { cached_tokens = count };
        return "data: " + JsonSerializer.Serialize(new { choices = Array.Empty<object>(), usage }) + "\n\n";
    }
}

/// <summary>Bind an optional provider completion ID within this one dispatched response stream.
/// Entirely ID-less streams retain their transport-bound accounting; mixed identity cannot certify usage.</summary>
internal sealed class ExternalChatUsageIdentity
{
    private const int MaximumIdCharacters = 256;
    private static readonly string[] FrameEvidenceFields = ["usage", "choices", "id", "model", "error"];
    private static readonly string[] ChoiceEvidenceFields = ["index", "finish_reason", "delta", "text", "message"];
    private static readonly string[] DeltaOutputFields =
        ["role", "content", "reasoning_content", "reasoning", "thinking", "tool_calls", "function_call", "refusal", "audio"];
    private string? _replyId;
    private string? _usageId;
    private string? _heartbeatId;
    private string? _observedModel;
    private bool _replyFrameWithoutId;
    private bool _sawFinish;
    private bool _sawUsageReport;
    private bool _ambiguous;

    internal static bool IsTerminalUsageFrame(JsonObject frame) =>
        frame["choices"] is JsonArray { Count: 0 } && frame["usage"] is not null;

    internal void Observe(JsonObject frame, bool usageReport)
    {
        if (_ambiguous) return;

        try
        {
            // Do not certify any report after a frame that carries
            // contradictory failure metadata, even if the UI could keep
            // rendering earlier text. An alias cannot act as absent evidence.
            if (frame.Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Key, FrameEvidenceFields))
                || frame["error"] is not null)
            {
                _ambiguous = true;
                return;
            }

            bool heartbeat = false;
            if (usageReport)
            {
                if (!_sawFinish || _sawUsageReport)
                {
                    _ambiguous = true;
                    return;
                }
                _sawUsageReport = true;
            }
            else
            {
                // Only the terminal usage envelope can certify a count. An explicit
                // report elsewhere could contradict it; a null placeholder is not usage.
                if (frame["usage"] is not null)
                {
                    _ambiguous = true;
                    return;
                }
                // Empty envelopes do not count as replies, but an explicitly
                // reported identity in one is still evidence about this stream.
                heartbeat = !frame.TryGetPropertyValue("choices", out JsonNode? choices)
                    || choices is JsonArray { Count: 0 };
                if (!heartbeat)
                {
                    if (choices is not JsonArray { Count: 1 } only || only[0] is not JsonObject visible
                        || visible.Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Key, ChoiceEvidenceFields))
                        // Legacy completion text and a buffered assistant message are not
                        // streamed deltas. Their tokens cannot certify only the relayed reply.
                        || !IsEmptyText(visible["text"])
                        || visible["message"] is not (null or JsonObject { Count: 0 })
                        || HasUnrenderedOutput(visible["delta"])
                        || (visible.TryGetPropertyValue("index", out JsonNode? index)
                            && (index is not JsonValue literal || !literal.TryGetValue<int>(out int number) || number != 0)))
                    {
                        // The view renders only one choice. Aggregate or mixed-choice usage is not evidence for it.
                        _ambiguous = true;
                        return;
                    }
                    // Exactly one visible choice must finish before the aggregate report.
                    // Any later choice (even an empty delta) means the report is not terminal.
                    if (_sawFinish)
                    {
                        _ambiguous = true;
                        return;
                    }
                    if (visible["finish_reason"] is { } reportedFinish)
                    {
                        // A filtered, interrupted or unknown ending can include
                        // output not relayed by this adapter. This is only an
                        // accounting fence, not a decision about displayed text.
                        if (reportedFinish is not JsonValue finish
                            || !finish.TryGetValue<string>(out string? reason)
                            || reason is not ("stop" or "length"))
                        {
                            _ambiguous = true;
                            return;
                        }
                        _sawFinish = true;
                    }
                }
            }

            // Providers may canonicalize the requested alias and may omit the
            // optional model field on some frames. Contradictory actual model
            // evidence still cannot certify counts for a single visible reply.
            if (frame.TryGetPropertyValue("model", out JsonNode? modelProperty))
            {
                if (modelProperty is not JsonValue literalModel || !literalModel.TryGetValue(out string? model)
                    || model is not { Length: > 0 and <= 256 }
                    || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
                    || (_observedModel is not null && _observedModel != model))
                {
                    _ambiguous = true;
                    return;
                }
                _observedModel = model;
            }

            if (!frame.TryGetPropertyValue("id", out JsonNode? property))
            {
                if (!usageReport && !heartbeat) _replyFrameWithoutId = true;
                return;
            }
            if (property is not JsonValue value || !value.TryGetValue(out string? id)
                || id is not { Length: > 0 and <= MaximumIdCharacters }
                || id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                _ambiguous = true;
                return;
            }

            if (usageReport)
            {
                if (_usageId is not null && _usageId != id) _ambiguous = true;
                _usageId = id;
            }
            else if (heartbeat)
            {
                if (_heartbeatId is not null && _heartbeatId != id) _ambiguous = true;
                _heartbeatId = id;
            }
            else
            {
                if (_replyId is not null && _replyId != id) _ambiguous = true;
                _replyId = id;
            }
        }
        catch (InvalidOperationException)
        {
            // An unusable provider ID is accounting failure, not a visible answer failure.
            _ambiguous = true;
        }
    }

    // This adapter only emits delta text and reasoning. A provider's completion
    // total also covers other output from that choice, which is not relayed here.
    private static bool HasUnrenderedOutput(JsonNode? delta)
    {
        if (delta is null) return false;
        if (delta is not JsonObject fields) return true;
        if (fields.Any(property => ExternalChatTokenUsage.IsCaseAlias(property.Key, DeltaOutputFields))
            || !TryReadOptionalText(fields["role"], out string? role)
            || role is not (null or "assistant")
            || !TryReadOptionalText(fields["content"], out _)
            || !TryReadOptionalText(fields["reasoning_content"], out string? primaryReasoning)
            || !TryReadOptionalText(fields["reasoning"], out string? alternateReasoning))
            return true;

        // The adapter uses StringOf(reasoning_content) ?? StringOf(reasoning).
        // Even a present empty primary string masks populated secondary text.
        return (primaryReasoning is not null && alternateReasoning is { Length: > 0 })
            || fields["tool_calls"] is not (null or JsonArray { Count: 0 })
            || HasOpaqueCompletionOutput(fields);
    }

    // Only the configured text adapter decides whether its alternate
    // reasoning stream is actually rendered. These other known fields are
    // not part of either adapter's represented completion.
    internal static bool HasOpaqueCompletionOutput(JsonObject fields, bool alternateReasoningIsOpaque = false) =>
        fields["function_call"] is not null || fields["audio"] is not null
        || !IsEmptyText(fields["refusal"]) || !IsEmptyText(fields["thinking"])
        || alternateReasoningIsOpaque && !IsEmptyText(fields["reasoning"]);

    private static bool TryReadOptionalText(JsonNode? value, out string? text)
    {
        text = null;
        return value is null || value is JsonValue literal && literal.TryGetValue(out text);
    }

    private static bool IsEmptyText(JsonNode? value) =>
        TryReadOptionalText(value, out string? text) && string.IsNullOrEmpty(text);

    internal bool CanPublish => _sawUsageReport && !_ambiguous
        && (_heartbeatId is null || _heartbeatId == _replyId) && (_replyId is null && _usageId is null
        || (!_replyFrameWithoutId && _replyId is not null && _replyId == _usageId));
}
