using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>
/// Turns PaRuX's OpenAI-style SSE stream into Ollama NDJSON without buffering the completion.
/// Visible content is forwarded immediately. Reasoning is forwarded only when the Ollama caller
/// explicitly requested think=true; otherwise it remains hidden. Terminal finish reason and real
/// OpenAI usage counts are retained when the provider supplied them. Durations are deliberately not
/// fabricated because the OpenAI compatibility response does not guarantee equivalent telemetry.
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
    private readonly int? _requestedTopLogprobs;
    private int _logprobTokens;
    private readonly StringBuilder _pending = new();
    private string? _doneReason;
    private string? _eventDoneReason;
    private bool _doneReasonConflict;
    private bool _eventDoneReasonInvalid;
    private OllamaReportedTokenUsage _usage;
    private OllamaReportedTokenUsage _eventUsage;
    private int _eventDataLines;
    private bool _eventIsMessage = true;
    private bool _usagePredatesContent;

    internal OllamaStreamTranslator(Stream destination, string model, bool generate, bool includeThinking = false)
        : this(destination, model, generate, includeThinking, false, null)
    {
    }

    internal OllamaStreamTranslator(Stream destination, string model, bool generate, bool includeThinking, bool includeLogprobs, int? requestedTopLogprobs)
    {
        _destination = destination;
        _model = model;
        _generate = generate;
        _includeThinking = includeThinking;
        _includeLogprobs = includeLogprobs;
        _requestedTopLogprobs = requestedTopLogprobs;
        _createdAt = DateTime.UtcNow.ToString("o");
    }

    /// <summary>True once at least one visible answer token reached the Ollama client.</summary>
    internal bool WroteAnyContent { get; private set; }

    internal bool HasLogprobs => _logprobTokens > 0;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush()
    {
        if (!_includeLogprobs || WroteAnyContent) _destination.Flush();
    }
    public override Task FlushAsync(CancellationToken cancellationToken) =>
        _includeLogprobs && !WroteAnyContent ? Task.CompletedTask : _destination.FlushAsync(cancellationToken);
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

            StreamEvent? parsed = ExtractEvent(line, _includeLogprobs, _requestedTopLogprobs);
            ObserveMessageFrame(line, parsed);
            if (parsed == null) continue;

            if (_includeLogprobs && parsed.Content is { Length: > 0 } && parsed.Logprobs is not { Count: > 0 })
                throw new IOException(OllamaLogprobs.Unavailable);
            if (parsed.Logprobs is { Count: > 0 } logprobs)
            {
                _logprobTokens += logprobs.Count;
                if (_logprobTokens > OllamaLogprobs.MaximumTokens)
                    throw new IOException(OllamaLogprobs.Unavailable);
            }

            if (parsed.Content is { Length: > 0 } || parsed.Logprobs is { Count: > 0 })
            {
                WroteAnyContent = true;
                await WriteFrameAsync(parsed.Content ?? string.Empty, thinking: null, done: false, cancellationToken, parsed.Logprobs).ConfigureAwait(false);
            }
            if (_includeThinking && parsed.Thinking is { Length: > 0 })
            {
                WroteAnyContent = true;
                await WriteFrameAsync(string.Empty, parsed.Thinking, done: false, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // The local API pump sends physically delimited lines. As with its
    // terminal gate, only one data field in a dispatched message certifies
    // usage or a finish reason. A custom event or an unfinished EOF fragment cannot do so.
    private void ObserveMessageFrame(string line, StreamEvent? parsed)
    {
        if (line.Length == 0)
        {
            if (_eventDataLines == 1 && _eventIsMessage)
            {
                _usage = _usage.Merge(_eventUsage);
                _doneReasonConflict |= _eventDoneReasonInvalid;
                if (!string.IsNullOrWhiteSpace(_eventDoneReason))
                {
                    if (_doneReason is null) _doneReason = _eventDoneReason;
                    else if (!string.Equals(_doneReason, _eventDoneReason, StringComparison.Ordinal))
                        _doneReasonConflict = true;
                }
            }
            _eventDataLines = 0;
            _eventIsMessage = true;
            _eventUsage = default;
            _eventDoneReason = null;
            _eventDoneReasonInvalid = false;
        }
        else if (line == "data" || line.StartsWith("data:", StringComparison.Ordinal))
        {
            if (_eventDataLines == 0)
            {
                _eventDataLines = 1;
                _eventUsage = parsed?.Usage ?? default;
                _eventDoneReason = parsed?.DoneReason;
                _eventDoneReasonInvalid = parsed?.DoneReasonInvalid == true;
            }
            else _eventDataLines = 2;

            // Both visible and suppressed reasoning text are provider output.
            // A previously dispatched count cannot serve as this reply's total.
            if (_usage.HasEvidence && parsed is { } piece
                && (piece.Content is { Length: > 0 } || piece.Thinking is { Length: > 0 }))
                _usagePredatesContent = true;
        }
        else if (line == "event") _eventIsMessage = true;
        else if (line.StartsWith("event:", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> name = line.AsSpan(6);
            if (!name.IsEmpty && name[0] == ' ') name = name[1..];
            _eventIsMessage = name.IsEmpty || name.SequenceEqual("message");
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    internal Task WriteDoneAsync(CancellationToken cancellationToken) =>
        WriteFrameAsync(string.Empty, thinking: null, done: true, cancellationToken);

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
            payload["message"] = message;
        }

        if (logprobs is { Count: > 0 }) payload["logprobs"] = logprobs;

        if (done)
        {
            if (!_doneReasonConflict && _doneReason is not null) payload["done_reason"] = _doneReason;
            if (!_usagePredatesContent && !_usage.Conflict)
            {
                if (_usage.Prompt is int prompt) payload["prompt_eval_count"] = prompt;
                if (_usage.Completion is int completion) payload["eval_count"] = completion;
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
        string data = line[5..].Trim();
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
            OllamaReportedTokenUsage usage = OllamaReportedTokenUsage.Read(root);

            string? content = null;
            string? thinking = null;
            string? doneReason = null;
            bool doneReasonInvalid = false;
            JsonArray? logprobs = null;
            if (root.TryGetProperty("choices", out JsonElement choices)
                && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
                && choices[0].ValueKind == JsonValueKind.Object)
            {
                JsonElement choice = choices[0];
                if (includeLogprobs) logprobs = OllamaLogprobs.Read(choice, requestedTopLogprobs);
                (doneReason, doneReasonInvalid) = ReadFinishReason(choice);

                if (choice.TryGetProperty("delta", out JsonElement delta) && delta.ValueKind == JsonValueKind.Object)
                {
                    if (delta.TryGetProperty("content", out JsonElement contentElement)
                        && contentElement.ValueKind == JsonValueKind.String)
                        content = contentElement.GetString();

                    foreach (string key in new[] { "reasoning_content", "reasoning", "thinking" })
                    {
                        if (delta.TryGetProperty(key, out JsonElement reasoningElement)
                            && reasoningElement.ValueKind == JsonValueKind.String)
                        {
                            thinking = reasoningElement.GetString();
                            if (!string.IsNullOrEmpty(thinking)) break;
                        }
                    }
                }
            }

            if (content == null && thinking == null && doneReason == null
                && !doneReasonInvalid && !usage.HasEvidence && logprobs is not { Count: > 0 })
                return null;

            return new StreamEvent(content, thinking, doneReason, usage, logprobs, doneReasonInvalid);
        }
        catch (JsonException) when (includeLogprobs) { throw new IOException(OllamaLogprobs.Unavailable); }
        catch (JsonException) { return null; }
    }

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

    internal sealed record StreamEvent(string? Content, string? Thinking, string? DoneReason, OllamaReportedTokenUsage Usage, JsonArray? Logprobs, bool DoneReasonInvalid = false);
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
