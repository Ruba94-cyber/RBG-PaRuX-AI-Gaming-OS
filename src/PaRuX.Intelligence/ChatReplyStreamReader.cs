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
    private bool _terminated;
    private bool _failed;

    public ChatTokenUsage? CompletedUsage => _terminated && !_failed ? _pendingUsage : null;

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
                FrameKind kind = Classify(data);
                if (kind == FrameKind.Error)
                    throw new ChatReplyStreamException(ChatReplyStreamFailure.ProviderError);
                if (kind == FrameKind.RouteChanged)
                    _pendingUsage = null;
                if (kind == FrameKind.ProviderReply && ChatTokenUsageParser.TryParse(data) is { } usage)
                    _pendingUsage = ChatTokenUsageParser.Merge(_pendingUsage, usage);
                return data;
            }
            throw new ChatReplyStreamException(ChatReplyStreamFailure.Incomplete);
        }
        catch
        {
            _failed = true;
            _pendingUsage = null;
            throw;
        }
    }

    private enum FrameKind { ProviderReply, Control, RouteChanged, Error }

    private static FrameKind Classify(string data)
    {
        if (!data.Contains("\"error\"", StringComparison.Ordinal)
            && !data.Contains("\"parux_event\"", StringComparison.Ordinal)
            && !data.Contains("\\u", StringComparison.Ordinal)) return FrameKind.ProviderReply;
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
            return kind;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return FrameKind.ProviderReply; }
    }
}
