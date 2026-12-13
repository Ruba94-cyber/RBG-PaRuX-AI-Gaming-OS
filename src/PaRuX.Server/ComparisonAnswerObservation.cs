using System.Text.Json;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Bounded evidence for a visible answer on the already-attested single-model route.</summary>
internal sealed class ComparisonAnswerObservation
{
    private const int MaximumPreludeLines = 512;
    private const int MaximumPreludeCharacters = 512 * 1024;
    private readonly ExternalChatSseDispatch _dispatch = new();
    private int _lines;
    private int _characters;
    private int _dataFields;

    internal bool Pending { get; private set; } = true;

    internal bool Observe(BoundedSseLineReader.SseLine frame)
    {
        if (!Pending) return false;
        if (!frame.IsTerminated || ++_lines > MaximumPreludeLines
            || frame.Text.Length + 1 > MaximumPreludeCharacters - _characters)
        {
            Pending = false;
            return false;
        }
        _characters += frame.Text.Length + 1;
        try
        {
            if (frame.Text == "data" || frame.Text.StartsWith("data:", StringComparison.Ordinal)) _dataFields++;
            string? data = _dispatch.AcceptTerminatedLine(frame.Text);
            if (frame.Text.Length != 0) return false;
            int fields = _dataFields;
            _dataFields = 0;
            if (data is null || string.IsNullOrWhiteSpace(data)) return false;
            // Normal Chat displays JSON payloads from individual physical data lines.
            // A multi-field SSE event is forwarded normally, but cannot certify visible text.
            if (fields != 1)
            {
                Pending = false;
                return false;
            }
            if (data.Trim() == "[DONE]")
            {
                Pending = false;
                return false;
            }

            using JsonDocument doc = JsonDocument.Parse(data, new JsonDocumentOptions
                { AllowDuplicateProperties = false, MaxDepth = 16 });
            JsonElement root = doc.RootElement;
            if (!ReadFields(root, ["error", "model", "choices", "parux_event"], out JsonElement[] properties)
                || properties[0].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                || properties[1].ValueKind != JsonValueKind.String
                || properties[1].GetString() != "local-compare"
                || properties[2].ValueKind != JsonValueKind.Array
                || properties[3].ValueKind != JsonValueKind.Undefined)
            {
                Pending = false;
                return false;
            }

            JsonElement choices = properties[2];
            if (choices.GetArrayLength() == 0) return false; // usage-only
            if (choices.GetArrayLength() != 1
                || !ReadFields(choices[0], ["index", "delta", "finish_reason"], out JsonElement[] choice)
                || choice[0].ValueKind != JsonValueKind.Number || !choice[0].TryGetInt32(out int index) || index != 0
                || choice[2].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                || !ReadFields(choice[1], ["content", "role", "tool_calls", "function_call"], out JsonElement[] delta)
                || (delta[1].ValueKind != JsonValueKind.Undefined
                    && (delta[1].ValueKind != JsonValueKind.String || delta[1].GetString() != "assistant"))
                || delta[0].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)
                || delta[2].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                || delta[3].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                Pending = false;
                return false;
            }

            if (delta[0].ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(delta[0].GetString()))
                return false;
            Pending = false;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException
            or ExternalChatSseErrorEventException or SseLineTooLongException)
        {
            // Diagnostics do not change bytes forwarded to Chat or repair provider errors.
            Pending = false;
            return false;
        }
    }

    private static bool ReadFields(JsonElement source, ReadOnlySpan<string> names, out JsonElement[] values)
    {
        values = new JsonElement[names.Length];
        if (source.ValueKind != JsonValueKind.Object) return false;
        foreach (JsonProperty property in source.EnumerateObject())
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (!property.Name.Equals(names[i], StringComparison.OrdinalIgnoreCase)) continue;
                if (!property.NameEquals(names[i])) return false;
                values[i] = property.Value;
                break;
            }
        }
        return true;
    }
}
