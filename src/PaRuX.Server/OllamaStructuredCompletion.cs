using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

internal enum OllamaStructuredFormat { None, JsonObject, JsonValue }

/// <summary>Checks representable structured text; the provider's JSON Schema contract is not revalidated here.</summary>
internal sealed class OllamaStructuredCompletion(OllamaStructuredFormat format)
{
    internal const int MaximumCharacters = 256 * 1024;
    internal const string InvalidResult = "The local model did not return a complete JSON response for the requested format.";
    private readonly StringBuilder _text = new();
    private bool _overflowed;

    internal static OllamaStructuredFormat ForRequest(JsonNode? format) => format switch
    {
        JsonValue value when value.TryGetValue<string>(out string? label)
            && string.Equals(label, "json", StringComparison.OrdinalIgnoreCase) => OllamaStructuredFormat.JsonObject,
        JsonObject => OllamaStructuredFormat.JsonValue,
        _ => OllamaStructuredFormat.None
    };

    internal bool Append(string text)
    {
        if (_overflowed) return false;
        if (text.Length > MaximumCharacters - _text.Length)
        {
            _overflowed = true;
            return false;
        }
        _text.Append(text);
        return true;
    }

    internal bool IsComplete(bool hasToolProposals) => !_overflowed && IsValid(format, _text.ToString(), hasToolProposals);

    internal static bool IsValid(OllamaStructuredFormat format, string text, bool hasToolProposals = false)
    {
        if (format == OllamaStructuredFormat.None) return true;
        if (text.Length > MaximumCharacters) return false;
        // A genuine tools-only turn is a proposal, not a purported JSON text response.
        if (hasToolProposals && string.IsNullOrWhiteSpace(text)) return true;
        try
        {
            using JsonDocument document = JsonDocument.Parse(text,
                new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
            return format == OllamaStructuredFormat.JsonValue || document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }
    }
}
