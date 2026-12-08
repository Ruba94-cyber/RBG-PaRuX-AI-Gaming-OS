using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>Reads literal basename evidence from a declared loader in a managed ComfyUI submission.</summary>
internal static class SubmittedMediaCheckpoint
{
    internal static string? Read(JsonObject request, string node, string input, string expectedClass, bool allowGguf)
    {
        if (request["prompt"] is not JsonObject prompt || prompt[node] is not JsonObject loader ||
            loader["class_type"] is not JsonValue literal || !literal.TryGetValue<string>(out string? cls) ||
            loader["inputs"] is not JsonObject inputs)
            return null;
        bool gguf = allowGguf && cls == "UnetLoaderGGUF";
        if (!gguf && cls != expectedClass) return null;
        if (inputs[gguf ? "unet_name" : input] is not JsonValue file || !file.TryGetValue<string>(out string? name))
            return null;
        string? filename = ValidName(name);
        return filename?.EndsWith(gguf ? ".gguf" : ".safetensors", StringComparison.OrdinalIgnoreCase) == true
            ? filename : null;
    }

    internal static string? ValidName(string? name)
    {
        if (name is not { Length: > 0 and <= 255 } || name.Trim() != name ||
            name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 || name.Any(char.IsControl))
            return null;
        return name.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? name : null;
    }
}
