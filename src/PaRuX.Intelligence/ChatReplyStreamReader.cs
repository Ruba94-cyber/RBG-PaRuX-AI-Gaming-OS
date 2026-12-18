using System.Text.Json;

namespace PaRuX.Intelligence;

public enum ChatReplyStreamFailure { Incomplete, ProviderError }

public sealed class ChatReplyStreamException(ChatReplyStreamFailure failure)
    : IOException(failure == ChatReplyStreamFailure.ProviderError
        ? "The model provider reported an error while generating."
        : "The response stream ended before its completion marker.")
{
    public ChatReplyStreamFailure Failure { get; } = failure;
}

/// <summary>Reads the authenticated Core stream and withholds usage until
/// a framed completion marker followed by clean EOF. A provider error is not
/// a successful completion even when Core writes [DONE] after it.</summary>
public sealed class ChatReplyStreamReader(TextReader source)
{
    private readonly BoundedSseLineReader _reader = new(source);
    private ChatTokenUsage? _pendingUsage;
    private ExplicitUsageSnapshot _reportedUsage;
    private int? _reportedCacheCount;
    private int? _observedTimingCache;
    private bool _timingCacheConflict;
    private bool _timingPromptConflict;
    private bool _timingCompletionConflict;
    private bool _timingPromptWithoutCache;
    private bool _hasExplicitCache;
    private bool _reportedCacheConflict;
    private bool _usageContradiction;
    private bool _terminated;
    private bool _failed;

    public ChatTokenUsage? CompletedUsage
    {
        get
        {
            if (!_terminated || _failed || _usageContradiction || _pendingUsage == null) return null;
            if (!_reportedUsage.HasCounts)
            {
                // A timing-derived prompt needs a coherent prefix. A positive
                // cache reported on another frame cannot certify the assumed zero
                // prefix, and a cache without a prompt does not certify its subset.
                bool promptUnconfirmed = _timingPromptConflict || _reportedCacheConflict
                    || (_timingPromptWithoutCache && _observedTimingCache > 0);
                var remaining = _pendingUsage with
                {
                    PromptTokens = promptUnconfirmed ? null : _pendingUsage.PromptTokens,
                    CompletionTokens = _timingCompletionConflict ? null : _pendingUsage.CompletionTokens,
                    CachedPromptTokens = promptUnconfirmed || _pendingUsage.PromptTokens is null
                        ? null : _pendingUsage.CachedPromptTokens
                };
                return remaining.HasAnyData ? remaining : null;
            }
            // Do not fill missing explicit provider counts with another
            // timing frame and present the combination as a provider total.
            var result = _pendingUsage with
            {
                PromptTokens = _reportedUsage.Prompt,
                CompletionTokens = _reportedUsage.Completion,
                CachedPromptTokens = _reportedCacheCount
            };
            return result.HasAnyData ? result : null;
        }
    }

    public async ValueTask<string?> ReadPayloadAsync(CancellationToken cancellationToken)
    {
        if (_failed) throw new ChatReplyStreamException(ChatReplyStreamFailure.Incomplete);
        if (_terminated) return null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (await _reader.ReadFramedLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (!line.Text.StartsWith("data:", StringComparison.Ordinal)) continue;
                string data = line.Text[5..].Trim();
                if (data.Length == 0) continue;
                if (data == "[DONE]")
                {
                    if (!line.IsTerminated) break;
                    // Core finalizes the turn after writing the marker; leave
                    // the response open until its post-turn work is observable.
                    await _reader.DrainToEndAsync(cancellationToken).ConfigureAwait(false);
                    _terminated = true;
                    return null;
                }
                FrameKind kind = Classify(data, out ChatTokenUsage? usage, out ExplicitUsageSnapshot reported);
                if (kind == FrameKind.Error)
                    throw new ChatReplyStreamException(ChatReplyStreamFailure.ProviderError);
                if (kind == FrameKind.RouteChanged) ResetUsage();
                if (kind == FrameKind.ProviderReply && !_usageContradiction) ObserveUsage(usage, reported);
                return data;
            }
            throw new ChatReplyStreamException(ChatReplyStreamFailure.Incomplete);
        }
        catch
        {
            _failed = true;
            ResetUsage();
            throw;
        }
    }

    private void ResetUsage()
    {
        _pendingUsage = null;
        _reportedUsage = default;
        _reportedCacheCount = null;
        _observedTimingCache = null;
        _timingCacheConflict = false;
        _timingPromptConflict = false;
        _timingCompletionConflict = false;
        _timingPromptWithoutCache = false;
        _hasExplicitCache = false;
        _reportedCacheConflict = false;
        _usageContradiction = false;
    }

    private void ObserveUsage(ChatTokenUsage? usage, ExplicitUsageSnapshot reported)
    {
        if (usage == null && !reported.Invalid && !reported.HasCounts
            && !reported.CacheInvalid && !reported.TimingCache.HasValue) return;
        static bool Conflicts(int? old, int? current) => old is int a && current is int b && a != b;
        int? prompt = reported.Prompt ?? _reportedUsage.Prompt;
        int? completion = reported.Completion ?? _reportedUsage.Completion;
        int? total = reported.Total ?? _reportedUsage.Total;
        if (reported.Invalid || Conflicts(_reportedUsage.Prompt, reported.Prompt)
            || Conflicts(_reportedUsage.Completion, reported.Completion) || Conflicts(_reportedUsage.Total, reported.Total)
            || (total is int t && ((prompt ?? 0) > t || (completion ?? 0) > t
                || (prompt is int p && completion is int c && (long)p + c != t))))
        {
            ResetUsage();
            _usageContradiction = true;
            return;
        }

        _reportedUsage = new(false, prompt, completion, total);
        _timingCacheConflict |= Conflicts(_observedTimingCache, reported.TimingCache);
        _timingPromptWithoutCache |= reported.TimingPromptWithoutCache;
        _observedTimingCache ??= reported.TimingCache;
        _hasExplicitCache |= reported.ExplicitCache.HasValue;
        int? explicitOrBoundCache = reported.ExplicitCache ?? _reportedCacheCount;
        if (reported.CacheInvalid || _timingCacheConflict
            || (_hasExplicitCache && Conflicts(_observedTimingCache, explicitOrBoundCache)))
        {
            _reportedCacheCount = null;
            _reportedCacheConflict = true;
        }
        if (!_reportedCacheConflict && reported.Prompt is int declaredPrompt && usage?.CachedPromptTokens is int cache)
        {
            if (cache > declaredPrompt || Conflicts(_reportedCacheCount, cache))
            {
                _reportedCacheCount = null;
                _reportedCacheConflict = true;
            }
            else _reportedCacheCount = cache;
        }
        if (usage != null)
        {
            // A completed timing-only reply needs one coherent observation per direction.
            // Repeated counts may agree; conflicting totals do not become exact by arriving last.
            if (!_reportedUsage.HasCounts)
            {
                _timingPromptConflict |= Conflicts(_pendingUsage?.PromptTokens, usage.PromptTokens);
                _timingCompletionConflict |= Conflicts(_pendingUsage?.CompletionTokens, usage.CompletionTokens);
            }
            _pendingUsage = ChatTokenUsageParser.Merge(_pendingUsage, usage);
        }
        else if (reported.Prompt.HasValue || reported.Completion.HasValue)
            _pendingUsage ??= new ChatTokenUsage();
    }

    private enum FrameKind { ProviderReply, Control, RouteChanged, Error }

    private FrameKind Classify(string data, out ChatTokenUsage? usage, out ExplicitUsageSnapshot reported)
    {
        usage = null;
        reported = default;
        bool mentionsUsage = data.Contains("\"usage\"", StringComparison.OrdinalIgnoreCase);
        bool hasTelemetry = mentionsUsage || data.Contains("\"timings\"", StringComparison.Ordinal);
        bool escaped = data.Contains("\\u", StringComparison.Ordinal);
        if (!data.Contains("\"error\"", StringComparison.Ordinal)
            && !data.Contains("\"parux_event\"", StringComparison.Ordinal)
            && !escaped && !hasTelemetry) return FrameKind.ProviderReply;
        try
        {
            using JsonDocument document = JsonDocument.Parse(data);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return FrameKind.ProviderReply;
            FrameKind kind = FrameKind.ProviderReply;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.NameEquals("error") && property.Value.ValueKind != JsonValueKind.Null)
                    return FrameKind.Error;
                if (!property.NameEquals("parux_event") || kind == FrameKind.RouteChanged) continue;
                kind = property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() is "model_routed" or "engine_fallback" or "cloud_fallback" or "switched_uncensored"
                        ? FrameKind.RouteChanged : FrameKind.Control;
            }
            if (kind == FrameKind.ProviderReply && !_usageContradiction && (hasTelemetry || escaped))
                usage = ChatTokenUsageParser.ObserveElement(root, out reported);
            return kind;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            if (mentionsUsage) reported = new(true, null, null, null);
            return FrameKind.ProviderReply;
        }
    }
}
