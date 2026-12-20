using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>A bounded transport accumulator for native proposals; it never executes a call.</summary>
internal sealed class OllamaStreamToolProposals(HashSet<string> offeredNames)
{
    internal const int MaximumCalls = 32;
    internal const int MaximumNameCharacters = 128;
    private const int MaximumArgumentCharacters = 128 * 1024;
    private const int MaximumFragments = 2048;

    private sealed class Proposal
    {
        internal readonly StringBuilder Name = new();
        internal readonly StringBuilder Arguments = new();
        internal string? Id;
    }

    private readonly Dictionary<int, Proposal> _calls = [];
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private int _fragments;
    private int _argumentCharacters;
    private string? _finish;

    internal JsonArray? Complete()
    {
        // An offered tool does not mean one was called. A token-limited text
        // reply is a normal native completion, but length cannot seal proposals.
        if (_finish is "stop" or "length" && _calls.Count == 0) return null;
        if (_finish != "tool_calls" || _calls.Count == 0) throw Invalid();
        var buffered = new JsonArray();
        for (int i = 0; i < _calls.Count; i++)
        {
            if (!_calls.TryGetValue(i, out Proposal? call) || call.Arguments.Length == 0) throw Invalid();
            string name = call.Name.ToString();
            if (!offeredNames.Contains(name)) throw Invalid();
            var proposal = new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = name, ["arguments"] = call.Arguments.ToString() }
            };
            if (call.Id is not null) proposal["id"] = call.Id;
            buffered.Add(proposal);
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(buffered.ToJsonString());
            return OllamaCompatibilityEndpoints.TranslateOpenAiToolCalls(document.RootElement);
        }
        catch (OllamaCompatibilityEndpoints.OllamaCompatibilityException) { throw Invalid(); }
    }

    internal void Observe(string message)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(message, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 32
            });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid();
            RequireCanonicalFields(root, RootFields);
            if (root.TryGetProperty("error", out JsonElement error) && error.ValueKind != JsonValueKind.Null)
                throw Invalid();
            if (!root.TryGetProperty("choices", out JsonElement choices)
                || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() > 1)
                throw Invalid();
            if (choices.GetArrayLength() == 0) return; // Usage-only event.
            if (_finish != null) throw Invalid();
            JsonElement choice = choices[0];
            if (choice.ValueKind != JsonValueKind.Object) throw Invalid();
            RequireCanonicalFields(choice, ChoiceFields);
            if (choice.TryGetProperty("index", out JsonElement index) && !IsIndex(index, 0)) throw Invalid();
            (string? reason, bool invalidReason) = OllamaStreamTranslator.ReadFinishReason(choice);
            if (invalidReason || reason is not (null or "tool_calls" or "stop" or "length")) throw Invalid();
            if (choice.TryGetProperty("delta", out JsonElement delta))
            {
                if (delta.ValueKind != JsonValueKind.Object) throw Invalid();
                RequireCanonicalFields(delta, DeltaFields);
                foreach (JsonProperty property in delta.EnumerateObject())
                {
                    switch (property.Name)
                    {
                        case "role":
                            if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() != "assistant") throw Invalid();
                            break;
                        case "content":
                            _ = ReadString(property.Value);
                            break;
                        case "reasoning_content":
                        case "reasoning":
                        case "thinking":
                        case "refusal":
                            if (!string.IsNullOrEmpty(ReadString(property.Value))) throw Invalid();
                            break;
                        case "tool_calls":
                            if (property.Value.ValueKind == JsonValueKind.Null) break;
                            if (property.Value.ValueKind != JsonValueKind.Array) throw Invalid();
                            uint usedIndices = 0;
                            foreach (JsonElement fragment in property.Value.EnumerateArray()) Add(fragment, ref usedIndices);
                            break;
                        default:
                            if (property.Value.ValueKind != JsonValueKind.Null) throw Invalid();
                            break;
                    }
                }
            }
            if (choice.TryGetProperty("message", out JsonElement fullMessage)
                && fullMessage.ValueKind != JsonValueKind.Null) throw Invalid();
            _finish = reason;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw Invalid();
        }
    }

    private void Add(JsonElement fragment, ref uint usedIndices)
    {
        if (++_fragments > MaximumFragments || fragment.ValueKind != JsonValueKind.Object
            || !fragment.TryGetProperty("index", out JsonElement index)
            || index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int key) || key < 0 || key >= MaximumCalls)
            throw Invalid();

        uint bit = 1u << key;
        if ((usedIndices & bit) != 0) throw Invalid();
        usedIndices |= bit;

        if (!_calls.TryGetValue(key, out Proposal? call))
        {
            if (key != _calls.Count) throw Invalid();
            _calls.Add(key, call = new Proposal());
        }
        foreach (JsonProperty property in fragment.EnumerateObject())
        {
            switch (property.Name)
            {
                case "index": break;
                case "id":
                    string? id = ReadString(property.Value);
                    if (string.IsNullOrEmpty(id)) break;
                    if (!OllamaCompatibilityEndpoints.IsPortableProviderToolId(id) || (call.Id != null && id != call.Id)) throw Invalid();
                    if (call.Id == null && !_ids.Add(id)) throw Invalid();
                    call.Id = id;
                    break;
                case "type":
                    if (property.Value.ValueKind != JsonValueKind.Null && ReadString(property.Value) != "function") throw Invalid();
                    break;
                case "function":
                    if (property.Value.ValueKind != JsonValueKind.Object) throw Invalid();
                    foreach (JsonProperty part in property.Value.EnumerateObject())
                    {
                        string? text = ReadString(part.Value);
                        if (part.Name == "name")
                        {
                            if (text == null) continue;
                            if (text.Length > MaximumNameCharacters - call.Name.Length) throw Invalid();
                            call.Name.Append(text);
                        }
                        else if (part.Name == "arguments")
                        {
                            if (text == null) continue;
                            if (text.Length > MaximumArgumentCharacters - _argumentCharacters) throw Invalid();
                            _argumentCharacters += text.Length;
                            call.Arguments.Append(text);
                        }
                        else throw Invalid();
                    }
                    break;
                default: throw Invalid();
            }
        }
    }

    private static readonly string[] RootFields = ["choices", "error", "usage"];
    private static readonly string[] ChoiceFields = ["index", "delta", "message", "logprobs"];
    private static readonly string[] DeltaFields = ["role", "content", "reasoning_content", "reasoning", "thinking", "refusal", "tool_calls"];

    // Allow ordinary vendor metadata without allowing alternate spellings of
    // protocol evidence. Exact duplicate properties are rejected by the parser.
    private static void RequireCanonicalFields(JsonElement obj, string[] knownFields)
    {
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            string name = property.Name;
            foreach (string field in knownFields)
                if (name != field && string.Equals(name, field, StringComparison.OrdinalIgnoreCase))
                    throw Invalid();
        }
    }

    private static bool IsIndex(JsonElement value, int expected) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int index) && index == expected;

    private static string? ReadString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        _ => throw Invalid()
    };

    private static IOException Invalid() => new("the model returned unsupported or incomplete streaming tool proposals");
}
