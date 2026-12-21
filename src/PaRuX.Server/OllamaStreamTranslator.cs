using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>
/// Turns PaRuX's OpenAI-style SSE stream into Ollama NDJSON without buffering the completion.
/// Visible content is forwarded as soon as its SSE message is dispatched. Reasoning is forwarded only when the Ollama caller
/// explicitly requested think=true; otherwise it remains hidden. Terminal finish reason and real
/// OpenAI usage counts and a qualified terminal provider timing pair are retained.
/// Optional total duration is measured by the existing local request handler. Load duration is not inferred.
/// Opted-in token probabilities are limited to bounded OpenAI chat content evidence, not
/// reasoning, refusal, tool tokens, or other provider-specific log-probability shapes.
/// </summary>
internal sealed class OllamaStreamTranslator : Stream
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Stream _destination;
    private readonly string _model;
    private readonly string _createdAt;
    private readonly bool _generate;
    private readonly bool _includeThinking;
    private readonly bool _includeLogprobs;
    private readonly bool _observedUserInput;
    private readonly OllamaRequestDuration? _requestDuration;
    private bool _elapsedChoiceAmbiguous;
    private readonly int? _requestedTopLogprobs;
    private readonly OllamaStreamToolProposals? _toolProposals;
    private JsonArray? _completedToolProposals;
    private bool _confirmedToolStream;
    private int _logprobTokens;
    private readonly OllamaStructuredCompletion? _structuredOutput;
    private readonly StringBuilder _pending = new();
    private string? _doneReason;
    private bool _doneReasonConflict;
    private OllamaReportedTokenUsage _usage;
    private string? _usageCompletionId;
    private string? _usageProviderModel;
    private bool _missingUsageId;
    private bool _usageIdentityConflict;
    private bool _timingChoiceConflict;
    private bool _terminalTimingReported;
    private bool _postStopUsageObserved;
    private string? _timingStopId;
    private string? _timingStopModel;
    private OllamaProviderDurations? _terminalDurations;
    internal const int MaximumEventDataCharacters = BoundedSseLineReader.MaximumLineCharacters;
    internal const int MaximumEventDataFields = 256;
    private const string ProviderStreamError = "the model reported a streaming error";

    private string? _replayExpectedAlias;
    private Func<bool>? _replayStillCurrent;
    private string? _replayCompletionId;
    private bool _replaySawFinish;
    private bool _replaySawOutput;
    private bool _replayConfirmed;

    internal sealed class ReplayWitnessUnavailableException : IOException
    {
        internal const string MessageText = "The exact managed local reasoning stream could not be confirmed.";
        internal ReplayWitnessUnavailableException() : base(MessageText) { }
    }

    internal void RequireManagedReplayWitness(string alias, Func<bool> stillCurrent)
    {
        if (_generate || _toolProposals is not null || _replayStillCurrent is not null || WroteAnyContent)
            throw new InvalidOperationException("The selected translator cannot accept this replay scope.");
        _replayExpectedAlias = alias;
        _replayStillCurrent = stillCurrent;
    }

    internal bool HasManagedReplayWitness => _replayStillCurrent is not null;
    internal bool ManagedReplayWitnessComplete => _replayConfirmed && ReplayScopeCurrent();

    private bool ReplayScopeCurrent()
    {
        try { return _replayStillCurrent?.Invoke() == true; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or ArgumentException or System.ComponentModel.Win32Exception) { return false; }
    }

    private void EnsureManagedReplayProjectionIsCurrent()
    {
        if (HasManagedReplayWitness && !ReplayScopeCurrent()) throw new ReplayWitnessUnavailableException();
    }

    private void ObserveReplayEvent(StreamEvent? piece)
    {
        if (_replayStillCurrent is null) return;
        if (!ReplayScopeCurrent() || piece is not { Id: { Length: > 0 } id, IdInvalid: false, ProviderModelInvalid: false,
                DoneReasonInvalid: false } || !string.Equals(piece.ProviderModel, _replayExpectedAlias, StringComparison.Ordinal)
            || (_replayCompletionId is not null && _replayCompletionId != id)
            || (_replaySawFinish && piece.ChoiceObserved))
            throw new ReplayWitnessUnavailableException();
        _replayCompletionId ??= id;
        _replaySawOutput |= piece.Content is { Length: > 0 } || piece.Thinking is { Length: > 0 };
        if (piece.DoneReason is not null)
        {
            if (piece.DoneReason is not ("stop" or "length")) throw new ReplayWitnessUnavailableException();
            _replaySawFinish = true;
        }
    }

    internal enum SseSignal { None, Finish, Done }

    private string? _eventFirstData;
    private StringBuilder? _eventData;
    private int _eventFields;
    private bool _eventHasEmptyField;
    private bool _eventOverflow;
    private string _eventName = string.Empty;
    private bool _usagePredatesContent;
    private bool _observedOutput;
    private bool _dispatchedDone;
    private bool _cachedUsagePredatesFinish;

    internal OllamaStreamTranslator(Stream destination, string model, bool generate, bool includeThinking = false)
        : this(destination, model, generate, includeThinking, false, null)
    {
    }

    internal OllamaStreamTranslator(Stream destination, string model, bool generate, bool includeThinking, bool includeLogprobs, int? requestedTopLogprobs, HashSet<string>? offeredTools = null,
        OllamaStructuredFormat requestedFormat = OllamaStructuredFormat.None, bool observedUserInput = false,
        OllamaRequestDuration? requestDuration = null)
    {
        _destination = destination;
        _model = model;
        _generate = generate;
        _includeThinking = includeThinking;
        _includeLogprobs = includeLogprobs;
        _observedUserInput = observedUserInput;
        _requestDuration = requestDuration;
        _requestedTopLogprobs = requestedTopLogprobs;
        if (requestedFormat != OllamaStructuredFormat.None)
            _structuredOutput = new OllamaStructuredCompletion(requestedFormat);
        if (offeredTools != null) _toolProposals = new OllamaStreamToolProposals(offeredTools);
        _createdAt = DateTime.UtcNow.ToString("o");
    }

    /// <summary>True once at least one visible answer token reached the Ollama client.</summary>
    internal bool WroteAnyContent { get; private set; }

    internal bool HasLogprobs => _logprobTokens > 0;
    internal bool StructuredOutputIsComplete =>
        _structuredOutput?.IsComplete(_completedToolProposals is { Count: > 0 }) ?? true;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush()
    {
        if (WroteAnyContent || !WithholdsUnstartedFlush) _destination.Flush();
    }
    private bool WithholdsUnstartedFlush => _includeLogprobs || _toolProposals != null || _structuredOutput != null
        || _replayStillCurrent is not null;

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        !WroteAnyContent && WithholdsUnstartedFlush
            ? Task.CompletedTask : _destination.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _pending.Append(Encoding.UTF8.GetString(buffer.Span));

        while (true)
        {
            string text = _pending.ToString();
            int newline = text.IndexOf('\n');
            if (newline < 0) break;

            string line = text[..newline].TrimEnd('\r');
            _pending.Clear();
            _pending.Append(text[(newline + 1)..]);

            await WriteSseLineAsync(line, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>One already physically terminated SSE line from the native stream pump.</summary>
    internal async ValueTask<SseSignal> WriteSseLineAsync(string line, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? message = TakeDispatchedMessage(line);
        if (message == null) return SseSignal.None;
        if (message == "[DONE]")
        {
            if (_replayStillCurrent is not null)
            {
                if (!ReplayScopeCurrent() || !_replaySawFinish || !_replaySawOutput || _replayCompletionId is null)
                    throw new ReplayWitnessUnavailableException();
                _replayConfirmed = true;
            }
            _dispatchedDone = true;
            if (_toolProposals != null)
            {
                _completedToolProposals = _toolProposals.Complete();
                _confirmedToolStream = true;
            }
            return SseSignal.Done;
        }
        StreamEvent? parsed = ExtractDispatchedPayload(message.Trim(), _includeLogprobs, _requestedTopLogprobs,
            allowToolProposals: _toolProposals is not null, validateRequestedThinking: _includeThinking,
            requireSingleChoice: HasManagedReplayWitness);
        // Preserve the existing replay/accounting policy for a frame that
        // contains nothing but optional timing metadata.
        ObserveReplayEvent(parsed is { TimingOnly: true } ? null : parsed);
        _toolProposals?.Observe(message);
        if (parsed == null) return SseSignal.None;
        if (parsed.TimingOnly)
        {
            ObserveTerminalDurations(parsed);
            return SseSignal.None;
        }
        _elapsedChoiceAmbiguous |= parsed.AmbiguousChoice || (_doneReason is not null && parsed.ChoiceObserved);
        ObserveDispatchedMessage(parsed);
        if (parsed.Content is { Length: > 0 } content && _structuredOutput?.Append(content) == false)
            throw new IOException(OllamaStructuredCompletion.InvalidResult);

        if (_includeLogprobs && parsed.Content is { Length: > 0 } && parsed.Logprobs is not { Count: > 0 })
            throw new IOException(OllamaLogprobs.Unavailable);
        if (parsed.Logprobs is { Count: > 0 } logprobs)
        {
            _logprobTokens += logprobs.Count;
            if (_logprobTokens > OllamaLogprobs.MaximumTokens)
                throw new IOException(OllamaLogprobs.Unavailable);
        }

        // The provider can put the last reasoning fragment and the first
        // answer fragment in one delta. Native clients switch on the first
        // content frame, so emit the still-separate thinking frame first.
        if (_includeThinking && parsed.Thinking is { Length: > 0 })
        {
            EnsureManagedReplayProjectionIsCurrent();
            WroteAnyContent = true;
            await WriteFrameAsync(string.Empty, parsed.Thinking, done: false, cancellationToken).ConfigureAwait(false);
        }
        if (parsed.Content is { Length: > 0 } || parsed.Logprobs is { Count: > 0 })
        {
            EnsureManagedReplayProjectionIsCurrent();
            WroteAnyContent = true;
            await WriteFrameAsync(parsed.Content ?? string.Empty, thinking: null, done: false, cancellationToken, parsed.Logprobs).ConfigureAwait(false);
        }
        return _toolProposals != null || parsed.DoneReason is null ? SseSignal.None : SseSignal.Finish;
    }

    // The final event field owns the whole message. The JSON reader must see
    // exactly one complete value across its data fields, never separate packets.
    private string? TakeDispatchedMessage(string line)
    {
        if (line.Length == 0)
        {
            bool isMessage = _eventName.Length == 0 || _eventName == "message";
            bool error = _eventFields > 0 && _eventName.AsSpan().Trim().SequenceEqual("error");
            bool overflow = isMessage && _eventOverflow;
            // Do not turn multiple fields plus empty placeholders into stronger
            // protocol evidence. Only a genuine JSON continuation is supported.
            string? message = isMessage && !_eventOverflow && !(_eventFields > 1 && _eventHasEmptyField)
                ? _eventData?.ToString() ?? _eventFirstData : null;
            bool discardedToolMessage = _toolProposals != null && isMessage && _eventFields > 0 && message == null;
            _eventFirstData = null;
            _eventData = null;
            _eventFields = 0;
            _eventHasEmptyField = false;
            _eventOverflow = false;
            _eventName = string.Empty;
            if (error) throw new IOException(ProviderStreamError);
            if (overflow) throw new IOException("The model emitted an oversized SSE message.");
            if (discardedToolMessage) throw new IOException("the model returned unsupported or incomplete streaming tool proposals");
            return message;
        }
        if (line == "data" || line.StartsWith("data:", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> data = line.AsSpan(Math.Min(5, line.Length));
            if (!data.IsEmpty && data[0] == ' ') data = data[1..];
            if (_eventOverflow) return null;
            int currentLength = _eventData?.Length ?? _eventFirstData?.Length ?? 0;
            int delimiterLength = _eventFields == 0 ? 0 : 1;
            if (_eventFields == MaximumEventDataFields ||
                data.Length > MaximumEventDataCharacters - currentLength - delimiterLength)
            {
                _eventOverflow = true;
                _eventFirstData = null;
                _eventData = null;
                return null;
            }

            _eventHasEmptyField |= data.Trim().IsEmpty;
            if (_eventFields++ == 0) _eventFirstData = data.ToString();
            else
            {
                _eventData ??= new StringBuilder(_eventFirstData);
                _eventData.Append('\n').Append(data);
            }
        }
        else if (line == "event") _eventName = string.Empty;
        else if (line.StartsWith("event:", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> name = line.AsSpan(6);
            if (!name.IsEmpty && name[0] == ' ') name = name[1..];
            _eventName = name.ToString();
        }
        return null;
    }

    private void ObserveDispatchedMessage(StreamEvent piece)
    {
        // Both visible and suppressed reasoning text are provider output.
        // A previously dispatched count cannot serve as this reply's total.
        bool observedText = piece.Content is { Length: > 0 } || piece.Thinking is { Length: > 0 };
        _observedOutput |= observedText || piece.Logprobs is { Count: > 0 };
        if (_usage.HasReportedCount && observedText) _usagePredatesContent = true;
        // An entirely ID-less stream remains transport-bound. Once the provider
        // supplies IDs, every choice/usage observation must attest the same reply.
        if (piece.ChoiceObserved || piece.Usage.HasEvidence)
        {
            if (piece.IdInvalid) _usageIdentityConflict = true;
            else if (piece.Id is null) _missingUsageId = true;
            else if (_usageCompletionId is null) _usageCompletionId = piece.Id;
            else if (!string.Equals(_usageCompletionId, piece.Id, StringComparison.Ordinal))
                _usageIdentityConflict = true;

            // The upstream model can be canonicalized and is optional, but
            // contradictory observed models cannot attest one native reply.
            if (piece.ProviderModelInvalid) _usageIdentityConflict = true;
            else if (piece.ProviderModel is { } model)
            {
                if (_usageProviderModel is null) _usageProviderModel = model;
                else if (!string.Equals(_usageProviderModel, model, StringComparison.Ordinal))
                    _usageIdentityConflict = true;
            }
        }
        ObserveTerminalDurations(piece);
        if (piece.Usage.ReportedCachedPrompt.HasValue && !PermitsExactCache(_doneReason)
            && !PermitsExactCache(piece.DoneReason))
            _cachedUsagePredatesFinish = true;
        _usage = _usage.Merge(piece.Usage);
        _doneReasonConflict |= piece.DoneReasonInvalid;
        if (piece.DoneReason is { Length: > 0 } reported)
        {
            if (_doneReason is null) _doneReason = reported;
            else if (!string.Equals(_doneReason, reported, StringComparison.Ordinal))
                _doneReasonConflict = true;
        }
    }

    private void ObserveTerminalDurations(StreamEvent piece)
    {
        if (_timingStopId is not null && piece.ChoiceObserved)
            _timingChoiceConflict = true;
        if (piece.ChoiceObserved && (piece.Usage.Conflict || piece.Id is null || piece.ProviderModel is null))
            _timingChoiceConflict = true;

        if (piece.DoneReason == "stop" && !piece.DoneReasonInvalid && !_timingChoiceConflict
            && piece.Id is not null && piece.ProviderModel is not null)
        {
            _timingStopId = piece.Id;
            _timingStopModel = piece.ProviderModel;
            _terminalTimingReported = piece.TimingMentioned;
            _terminalDurations = piece.Durations;
        }
        else if (_timingStopId is not null
            && (piece.TimingMentioned || piece.Usage.HasEvidence || piece.Usage.HasCacheEvidence))
        {
            // llama.cpp may put timings on its final usage chunk. A second usage
            // chunk, or detached timing without its own matching usage, makes
            // the claimed completion timing ambiguous.
            if (_postStopUsageObserved || !piece.EmptyChoices || !piece.Usage.HasReportedCount
                || piece.Id != _timingStopId || piece.ProviderModel != _timingStopModel || piece.Usage.Conflict)
                _timingChoiceConflict = true;
            _postStopUsageObserved = true;
            if (piece.TimingMentioned)
            {
                if (_terminalTimingReported) _timingChoiceConflict = true;
                _terminalTimingReported = true;
                _terminalDurations = piece.Durations;
            }
        }
    }

    private static bool PermitsExactCache(string? reason) => reason is "stop" or "length" or "tool_calls";

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    internal Task WriteDoneAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_replayStillCurrent is not null && !ManagedReplayWitnessComplete)
            throw new ReplayWitnessUnavailableException();
        if (_toolProposals != null && !_confirmedToolStream)
            throw new IOException("the stream ended before streaming tool proposals were confirmed");
        return WriteFrameAsync(string.Empty, thinking: null, done: true, cancellationToken);
    }

    internal async Task WriteErrorAsync(string errorMessage, CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["model"] = _model,
            ["created_at"] = _createdAt,
            ["done"] = true,
            ["done_reason"] = "error",
            ["error"] = errorMessage
        };
        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToJsonString(JsonOptions) + "\n");
        await _destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await _destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteFrameAsync(
        string content, string? thinking, bool done, CancellationToken cancellationToken, JsonArray? logprobs = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new JsonObject
        {
            ["model"] = _model,
            ["created_at"] = _createdAt,
            ["done"] = done
        };

        if (_generate)
        {
            payload["response"] = content;
            if (_includeThinking && !string.IsNullOrEmpty(thinking)) payload["thinking"] = thinking;
        }
        else
        {
            var message = new JsonObject { ["role"] = "assistant", ["content"] = content };
            if (_includeThinking && !string.IsNullOrEmpty(thinking)) message["thinking"] = thinking;
            if (done && _completedToolProposals is { Count: > 0 } tools) message["tool_calls"] = tools.DeepClone();
            payload["message"] = message;
        }

        if (logprobs is { Count: > 0 }) payload["logprobs"] = logprobs;

        if (done)
        {
            if (!_doneReasonConflict && _doneReason is not null) payload["done_reason"] = _doneReason;
            if (_dispatchedDone && !_doneReasonConflict && !_elapsedChoiceAmbiguous && !_usageIdentityConflict
                && !(_missingUsageId && _usageCompletionId is not null)
                && PermitsExactCache(_doneReason) && (_doneReason != "tool_calls" || _confirmedToolStream)
                && _requestDuration?.ReadNanoseconds() is long elapsed)
                payload["total_duration"] = elapsed;
            if (_dispatchedDone && !_doneReasonConflict && _doneReason == "stop"
                && !_timingChoiceConflict && !_usage.Conflict && !_usageIdentityConflict && !_missingUsageId)
                _terminalDurations?.Write(payload);
            if (!_usagePredatesContent && !_usage.Conflict && !_usageIdentityConflict
                && !(_missingUsageId && _usageCompletionId is not null))
            {
                if (_usage.PromptForObservedInput(_observedUserInput) is int prompt)
                {
                    payload["prompt_eval_count"] = prompt;
                    if (_dispatchedDone && !_doneReasonConflict && !_cachedUsagePredatesFinish
                        && PermitsExactCache(_doneReason) && (_doneReason != "tool_calls" || _confirmedToolStream)
                        && _usage.CachedPrompt is int cached)
                        payload["prompt_eval_cached_count"] = cached;
                }
                bool observedOutput = _observedOutput || _completedToolProposals is { Count: > 0 };
                if (_usage.CompletionForObservedOutput(observedOutput) is int completion) payload["eval_count"] = completion;
            }
        }

        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToJsonString(JsonOptions) + "\n");
        await _destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await _destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Backward-compatible test seam: returns visible content from one OpenAI SSE frame. Thinking,
    /// usage-only frames, terminators and keep-alives return null.
    /// </summary>
    internal static string? ExtractDelta(string line) => ExtractEvent(line)?.Content;

    internal static StreamEvent? ExtractEvent(string line, bool includeLogprobs = false, int? requestedTopLogprobs = null)
    {
        if (!line.StartsWith("data:", StringComparison.Ordinal)) return null;
        return ExtractDispatchedPayload(line[5..].Trim(), includeLogprobs, requestedTopLogprobs);
    }

    private static StreamEvent? ExtractDispatchedPayload(string data, bool includeLogprobs, int? requestedTopLogprobs,
        bool allowToolProposals = false, bool validateRequestedThinking = false, bool requireSingleChoice = false)
    {
        if (data.Length == 0 || data == "[DONE]") return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(data,
                new JsonDocumentOptions { AllowDuplicateProperties = !includeLogprobs });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                if (includeLogprobs) throw new IOException(OllamaLogprobs.Unavailable);
                return null;
            }
            // Exact duplicate usage can invalidate accounting without invalidating the
            // assistant's text. The usage reader below marks the whole completion
            // conflicted; opted-in logprob parsing still rejects all duplicates.
            EnsureUniqueStructure(root, allowAmbiguousReason: false, allowAmbiguousUsage: !includeLogprobs);
            // Match the native buffered boundary: a differently cased alias
            // cannot hide a provider error or a second choice envelope.
            JsonElement error = ReadCanonicalProperty(root, "error");
            if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new IOException(ProviderStreamError);
            JsonElement choices = ReadCanonicalProperty(root, "choices");
            if (choices.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array))
                throw new IOException(ProviderStreamError);
            bool ambiguousChoice = OllamaReportedTokenUsage.HasAmbiguousChoice(choices);
            if (requireSingleChoice && ambiguousChoice)
                throw new ReplayWitnessUnavailableException();
            OllamaReportedTokenUsage usage = ambiguousChoice
                ? OllamaReportedTokenUsage.Conflicting : OllamaReportedTokenUsage.Read(root);

            string? content = null;
            string? thinking = null;
            string? doneReason = null;
            bool doneReasonInvalid = false;
            JsonArray? logprobs = null;
            bool choiceObserved = choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0;
            if (choiceObserved)
            {
                JsonElement choice = choices[0];
                // An invalid selected choice is not a usage-only or heartbeat frame.
                // A later transport DONE cannot make it a representable native reply.
                if (choice.ValueKind != JsonValueKind.Object)
                    throw new IOException(ProviderStreamError);
                EnsureUniqueStructure(choice, allowAmbiguousReason: true);
                // This reply can represent only streamed assistant deltas, not
                // legacy completion text or buffered assistant messages. Do not
                // discard a second output channel and then report native success.
                JsonElement legacyText = ReadCanonicalProperty(choice, "text");
                JsonElement bufferedMessage = ReadCanonicalProperty(choice, "message");
                if (bufferedMessage.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                    || (legacyText.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                        && !(legacyText.ValueKind == JsonValueKind.String && legacyText.GetString() == string.Empty)))
                    throw new IOException(ProviderStreamError);
                if (includeLogprobs) logprobs = OllamaLogprobs.Read(choice, requestedTopLogprobs);
                (doneReason, doneReasonInvalid) = ReadFinishReason(choice);
                if (IsExplicitFailureReason(doneReason)
                    || (!allowToolProposals && (doneReason is "tool_calls" or "function_call")))
                    throw new IOException(ProviderStreamError);

                JsonElement delta = ReadCanonicalProperty(choice, "delta");
                if (delta.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
                    throw new IOException(ProviderStreamError);
                if (delta.ValueKind == JsonValueKind.Object)
                {
                    // Chat without offered tools and Generate have no native
                    // proposal lane. Dropping a substantive call would turn an
                    // unrepresentable result into an apparently successful reply.
                    if (HasUnrelayedAssistantOutput(ReadCanonicalProperty(delta, "refusal"),
                            ReadCanonicalProperty(delta, "audio"))
                        || (!allowToolProposals && HasUnrelayedToolOutput(delta)))
                        throw new IOException(ProviderStreamError);
                    JsonElement role = ReadCanonicalProperty(delta, "role");
                    JsonElement contentElement = ReadCanonicalProperty(delta, "content");
                    // Native Chat always labels forwarded text as assistant output. Do not
                    // relabel another role, or accept a damaged content field as an empty reply.
                    if (role.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)
                        || (role.ValueKind == JsonValueKind.String && role.GetString() != "assistant")
                        || contentElement.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
                        throw new IOException(ProviderStreamError);
                    if (contentElement.ValueKind == JsonValueKind.String)
                        content = contentElement.GetString();

                    thinking = ReadThinking(delta, validateRequestedThinking);
                }
            }

            bool timingMentioned = root.EnumerateObject().Any(field =>
                string.Equals(field.Name, "timings", StringComparison.OrdinalIgnoreCase));
            bool noOrdinaryEvent = content == null && thinking == null && doneReason == null
                && !doneReasonInvalid && !choiceObserved && !usage.HasEvidence && !usage.HasCacheEvidence && logprobs is not { Count: > 0 };
            if (noOrdinaryEvent && !timingMentioned) return null;

            var (id, idInvalid) = ReadOptionalResponseIdentity(root, "id");
            var (providerModel, providerModelInvalid) = ReadOptionalResponseIdentity(root, "model");
            return new StreamEvent(content, thinking, doneReason, usage, logprobs, doneReasonInvalid,
                choiceObserved, id, idInvalid, providerModel, providerModelInvalid,
                choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() == 0,
                timingMentioned, noOrdinaryEvent, timingMentioned ? OllamaProviderDurations.Read(root) : null, ambiguousChoice);
        }
        catch (JsonException) when (includeLogprobs) { throw new IOException(OllamaLogprobs.Unavailable); }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { throw new IOException(ProviderStreamError); }
    }

    private static string? ReadThinking(JsonElement delta, bool validateRequestedThinking)
    {
        string? thinking = null;
        foreach (string key in new[] { "reasoning_content", "reasoning", "thinking" })
        {
            // Keep recognizing hidden provider output for usage accounting when the
            // caller opted out. Otherwise match the buffered native alias policy.
            JsonElement value = validateRequestedThinking ? ReadCanonicalProperty(delta, key)
                : delta.TryGetProperty(key, out JsonElement field) ? field : default;
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
            if (value.ValueKind != JsonValueKind.String)
            {
                if (validateRequestedThinking) throw new IOException(ProviderStreamError);
                continue;
            }
            string? text = value.GetString();
            if (string.IsNullOrEmpty(text)) continue;
            if (!validateRequestedThinking) return text;
            if (thinking is not null && !string.Equals(thinking, text, StringComparison.Ordinal))
                throw new IOException(ProviderStreamError);
            thinking = text;
        }
        return thinking;
    }

    // Native Chat/Generate only represent text, opt-in thinking and supported
    // Chat tool proposals. Do not silently drop separate refusal/audio output.
    internal static bool HasUnrelayedAssistantOutput(JsonElement refusal, JsonElement audio) =>
        (refusal.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && !(refusal.ValueKind == JsonValueKind.String && refusal.GetString() == string.Empty))
        || audio.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    private static bool HasUnrelayedToolOutput(JsonElement delta)
    {
        JsonElement calls = ReadCanonicalProperty(delta, "tool_calls");
        JsonElement legacy = ReadCanonicalProperty(delta, "function_call");
        return legacy.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || (calls.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                && !(calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() == 0));
    }

    private static JsonElement ReadCanonicalProperty(JsonElement obj, string canonical)
    {
        JsonElement result = default;
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            string name = property.Name;
            if (!string.Equals(name, canonical, StringComparison.OrdinalIgnoreCase)) continue;
            if (name != canonical || result.ValueKind != JsonValueKind.Undefined)
                throw new IOException(ProviderStreamError);
            result = property.Value;
        }
        return result;
    }

    private static void EnsureUniqueStructure(JsonElement value, bool allowAmbiguousReason, bool allowAmbiguousUsage = false)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
        {
            string name = property.Name;
            if (allowAmbiguousReason && string.Equals(name, "finish_reason", StringComparison.OrdinalIgnoreCase))
                continue;
            if (allowAmbiguousUsage && (name is "usage" or "timings")) continue;
            if (!seen.Add(name)) throw new IOException(ProviderStreamError);
        }
    }

    // A provider can report failure as a terminal reason without an error object.
    // These are not successful native completions, even after earlier visible text.
    internal static bool IsExplicitFailureReason(string? reason) =>
        reason is "error" or "failed" or "cancelled" or "canceled" or "unsupported" or "content_filter";

    internal static (string? Value, bool Invalid) ReadFinishReason(JsonElement choice)
    {
        JsonElement finish = default;
        foreach (JsonProperty property in choice.EnumerateObject())
        {
            string name;
            try { name = property.Name; }
            catch (InvalidOperationException) { return (null, true); } // Invalid escaped Unicode.
            if (!string.Equals(name, "finish_reason", StringComparison.OrdinalIgnoreCase)) continue;
            if (name != "finish_reason" || finish.ValueKind != JsonValueKind.Undefined) return (null, true);
            finish = property.Value;
        }
        if (finish.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return (null, false);
        if (finish.ValueKind != JsonValueKind.String) return (null, true);

        string? value;
        try { value = finish.GetString(); }
        catch (InvalidOperationException) { return (null, true); }
        return value is { Length: > 0 } && value.AsSpan().Trim().Length == value.Length && !value.Any(char.IsControl)
            ? (value, false) : (null, true);
    }

    private static (string? Value, bool Invalid) ReadOptionalResponseIdentity(JsonElement root, string canonical)
    {
        JsonElement evidence = default;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            string name = property.Name;
            if (!string.Equals(name, canonical, StringComparison.OrdinalIgnoreCase)) continue;
            if (name != canonical || evidence.ValueKind != JsonValueKind.Undefined) return (null, true);
            evidence = property.Value;
        }
        if (evidence.ValueKind == JsonValueKind.Undefined) return default;
        if (evidence.ValueKind != JsonValueKind.String) return (null, true);
        string? value;
        try { value = evidence.GetString(); }
        catch (InvalidOperationException) { return (null, true); }
        return value is { Length: > 0 and <= 256 } && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            ? (value, false) : (null, true);
    }

    internal sealed record StreamEvent(string? Content, string? Thinking, string? DoneReason, OllamaReportedTokenUsage Usage,
        JsonArray? Logprobs, bool DoneReasonInvalid = false, bool ChoiceObserved = false, string? Id = null, bool IdInvalid = false,
        string? ProviderModel = null, bool ProviderModelInvalid = false,
        bool EmptyChoices = false, bool TimingMentioned = false, bool TimingOnly = false,
        OllamaProviderDurations? Durations = null, bool AmbiguousChoice = false);
}

/// <summary>Canonical provider-reported llama.cpp prefill/decode measurements only.</summary>
internal readonly record struct OllamaProviderDurations(long Prompt, long Decode)
{
    internal static OllamaProviderDurations? Read(JsonElement root)
    {
        try { return ReadPair(root); }
        catch (InvalidOperationException)
        {
            // Invalid escaped property names in optional telemetry must not
            // turn otherwise usable assistant output into an error.
            return null;
        }
    }

    private static OllamaProviderDurations? ReadPair(JsonElement root)
    {
        JsonElement timings = default;
        foreach (var field in root.EnumerateObject())
        {
            if (!string.Equals(field.Name, "timings", StringComparison.OrdinalIgnoreCase)) continue;
            if (timings.ValueKind != JsonValueKind.Undefined || !field.NameEquals("timings")
                || field.Value.ValueKind != JsonValueKind.Object)
                return null;
            timings = field.Value;
        }

        if (timings.ValueKind != JsonValueKind.Object) return null;
        long? prompt = null, decode = null;
        foreach (var field in timings.EnumerateObject())
        {
            bool isPrompt = string.Equals(field.Name, "prompt_ms", StringComparison.OrdinalIgnoreCase);
            if (!isPrompt && !string.Equals(field.Name, "predicted_ms", StringComparison.OrdinalIgnoreCase))
                continue;
            ref long? target = ref (isPrompt ? ref prompt : ref decode);
            if (target is not null || !field.NameEquals(isPrompt ? "prompt_ms" : "predicted_ms")
                || !TryReadNanoseconds(field.Value, out long ns))
                return null;
            target = ns;
        }
        return prompt is long p && decode is long d ? new(p, d) : null;
    }

    private static bool TryReadNanoseconds(JsonElement value, out long ns)
    {
        ns = 0;
        const decimal nanosecondsPerMillisecond = 1_000_000;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out decimal ms)
            || ms < 0 || ms > long.MaxValue / nanosecondsPerMillisecond
            // Sub-decimal exponents may round a negative JSON number to zero.
            || value.GetRawText()[0] == '-')
            return false;
        ns = (long)decimal.Round(ms * nanosecondsPerMillisecond, 0, MidpointRounding.ToEven);
        return true;
    }

    internal void Write(JsonObject destination)
    {
        destination["prompt_eval_duration"] = Prompt;
        destination["eval_duration"] = Decode;
    }
}

/// <summary>Validated OpenAI chat content token probabilities, never inferred from answer text.</summary>
internal static class OllamaLogprobs
{
    internal const int MaximumTokens = 8192;
    internal const string Unavailable = "The local model did not supply supported token log probabilities for this answer.";

    internal static JsonArray? Read(JsonElement choice, int? requestedTopLogprobs)
    {
        JsonElement distribution = Field(choice, "logprobs");
        if (distribution.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (distribution.ValueKind != JsonValueKind.Object) throw Failure();

        JsonElement refusal = Field(distribution, "refusal");
        if (refusal.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && (refusal.ValueKind != JsonValueKind.Array || refusal.GetArrayLength() != 0))
            throw Failure();

        JsonElement content = Field(distribution, "content");
        if (content.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (content.ValueKind != JsonValueKind.Array || content.GetArrayLength() > MaximumTokens)
            throw Failure();

        var rows = new JsonArray();
        foreach (JsonElement item in content.EnumerateArray())
            rows.Add(Token(item, includeAlternatives: true, requestedTopLogprobs));
        return rows;
    }

    private static JsonObject Token(JsonElement item, bool includeAlternatives, int? requestedTopLogprobs)
    {
        if (item.ValueKind != JsonValueKind.Object) throw Failure();
        JsonElement token = Field(item, "token");
        JsonElement probability = Field(item, "logprob");
        if (token.ValueKind != JsonValueKind.String || token.GetString() is not { Length: <= 512 } text
            || probability.ValueKind != JsonValueKind.Number || !probability.TryGetDouble(out double number)
            || !double.IsFinite(number) || number > 0)
            throw Failure();

        var record = new JsonObject { ["token"] = text, ["logprob"] = JsonNode.Parse(probability.GetRawText()) };
        JsonElement bytes = Field(item, "bytes");
        if (bytes.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (bytes.ValueKind != JsonValueKind.Array || bytes.GetArrayLength() > 2048) throw Failure();
            var values = new JsonArray();
            foreach (JsonElement value in bytes.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetByte(out byte b)) throw Failure();
                values.Add((int)b);
            }
            record["bytes"] = values;
        }

        JsonElement alternatives = Field(item, "top_logprobs");
        if (includeAlternatives && requestedTopLogprobs > 0
            && (alternatives.ValueKind != JsonValueKind.Array || alternatives.GetArrayLength() == 0))
            throw Failure();
        if (alternatives.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (!includeAlternatives || alternatives.ValueKind != JsonValueKind.Array
                || alternatives.GetArrayLength() > (requestedTopLogprobs ?? 20))
                throw Failure();
            var values = new JsonArray();
            foreach (JsonElement alternative in alternatives.EnumerateArray())
                values.Add(Token(alternative, includeAlternatives: false, requestedTopLogprobs: null));
            record["top_logprobs"] = values;
        }
        return record;
    }

    private static JsonElement Field(JsonElement item, string name)
    {
        JsonElement result = default;
        foreach (JsonProperty property in item.EnumerateObject())
        {
            if (!property.NameEquals(name)) continue;
            if (result.ValueKind != JsonValueKind.Undefined) throw Failure();
            result = property.Value;
        }
        return result;
    }

    private static OllamaCompatibilityEndpoints.OllamaCompatibilityException Failure() => new(Unavailable);
}
