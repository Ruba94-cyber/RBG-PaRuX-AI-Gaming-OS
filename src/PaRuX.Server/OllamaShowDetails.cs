using System.Text.Json.Serialization;

namespace PaRuX.Server;

internal sealed record OllamaShowDetails(
    [property: JsonPropertyName("family")] string Family,
    [property: JsonPropertyName("format")] string Format,
    [property: JsonPropertyName("parameter_size")] string ParameterSize)
{
    internal static OllamaShowDetails ForConfiguredRoute(string? modelPath, bool usesOnnxEmbedding)
    {
        // This is the configured container, not proof that an asset is installed,
        // its bytes are valid, or a particular model will be selected at runtime.
        string format = usesOnnxEmbedding ? "onnx"
            : string.Equals(Path.GetExtension(modelPath), ".gguf", StringComparison.OrdinalIgnoreCase) ? "gguf"
            : string.Empty;
        return new("parux", format, string.Empty);
    }
}
