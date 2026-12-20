using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>Final accounting for the Responses text bridge, separate from output and routing.</summary>
internal sealed class ResponsesGatewayUsageWitness
{
    private readonly ExternalChatUsageIdentity _identity = new();
    private string? _data;
    private JsonObject? _usage;
    private bool _poisoned, _customEvent, _visibleText, _done;

    internal bool NeedsTerminalBoundary => !_poisoned && _usage is not null
        && _identity.CanPublish && !_customEvent && _data == "[DONE]";

    internal void ObserveLine(string line)
    {
        if (_poisoned || _done) return;
        // The output bridge reads permissively. Replacement characters may be
        // decoding loss, so a contaminated byte stream cannot certify usage.
        if (line.Contains('\uFFFD')) { _poisoned = true; return; }
        if (line.Length == 0)
        {
            string? data = _data;
            _data = null;
            bool custom = _customEvent;
            _customEvent = false;
            if (data is null) return;
            if (custom) { _poisoned = true; return; }
            if (data == "[DONE]") { _done = true; return; }
            ObserveData(data);
        }
        else if (line.StartsWith("data:", StringComparison.Ordinal))
        {
            // The output bridge does not reassemble multi-line bodies. They
            // cannot attest the exact decoded reply that it did relay.
            if (_data is not null) { _poisoned = true; return; }
            _data = line[5..].Trim();
        }
        else if (line.StartsWith("event:", StringComparison.Ordinal))
            _customEvent |= !line.AsSpan(6).Trim().SequenceEqual("message");
    }

    private void ObserveData(string data)
    {
        try
        {
            var frame = JsonNode.Parse(data, documentOptions:
                new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false }) as JsonObject;
            if (frame is null) { _poisoned = true; return; }
            bool isUsage = ExternalChatUsageIdentity.IsTerminalUsageFrame(frame);
            // Require explicit id and model on every choice and its terminal
            // usage report. The transport itself only proves the request
            // boundary, not the identity of rewritten provider frames.
            if ((isUsage || frame["choices"] is JsonArray { Count: > 0 })
                && (frame["id"] is null || frame["model"] is null))
            { _poisoned = true; return; }
            _identity.Observe(frame, isUsage);
            if (isUsage)
            {
                if (ExternalChatTokenUsage.ReadFinalReport(data, relayedOutput: _visibleText) is not null
                    && frame["usage"] is JsonObject usage)
                    _usage = (JsonObject)usage.DeepClone();
                else _poisoned = true;
            }
            else if (frame["choices"] is JsonArray { Count: 1 } choices && choices[0]?["delta"] is JsonObject delta)
            {
                // Responses emits text and validated tool proposals, but never
                // the upstream reasoning delta. Reuse the text-only witness
                // conservatively; no mixed/tool usage contract is asserted.
                foreach (string field in new[] { "reasoning_content", "reasoning", "thinking" })
                    if (delta[field] is not null
                        && (delta[field] is not JsonValue literal || !literal.TryGetValue<string>(out string? text)
                            || !string.IsNullOrEmpty(text)))
                    { _poisoned = true; return; }
                _visibleText |= delta["content"] is JsonValue content && content.TryGetValue<string>(out string? visible)
                    && !string.IsNullOrEmpty(visible);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        { _poisoned = true; }
    }

    internal JsonObject? TakeUsage() => _done && !_poisoned && _identity.CanPublish ? _usage : null;
}
