using System.Text.Json.Nodes;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Optional image negative conditioning. A blank prompt preserves the
/// existing graph; explicit text must reach a real, enabled negative input.
/// Never changes guidance/CFG or invents nodes for an incompatible model.</summary>
internal static class MediaNegativePrompt
{
    internal const int MaximumCharacters = 2000;

    internal static string? Normalize(string? text)
    {
        if (text == null) return null;
        if (text.Length > MaximumCharacters || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("Negative prompt must contain at most 2000 characters and no unsupported control characters.");
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    internal static void ValidateRequest(MediaJobRequest request, string type)
    {
        string? text = Normalize(request.NegativePrompt);
        if (text != null && type != "image")
            throw new InvalidDataException("Negative prompt is currently supported only for compatible text-to-image models.");
    }

    internal static void ValidateForImage(MediaCheckpointEffective effective, string? text)
    {
        if (Normalize(text) == null) return;
        ConfigAssets.EnsureAll();
        JsonObject graph;
        try
        {
            graph = JsonNode.Parse(File.ReadAllText(MediaCheckpointResolution.TemplatePathFor(effective)))?.AsObject()
                ?? throw new InvalidDataException("The selected image workflow is unavailable.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("The selected image workflow cannot be validated.", ex);
        }
        MediaImageGraph.ApplyEffective(graph, effective);
        Apply(graph, text);
    }

    internal static void Apply(JsonObject request, string? text)
    {
        string? negative = Normalize(text);
        if (negative == null) return;
        JsonObject? graph = request["prompt"] as JsonObject;
        // Only a known single-sampler image graph is supported. A custom
        // workflow with multiple negative branches has no such contract.
        if (graph == null) throw Unsupported();
        var samplers = graph.Where(x => x.Value?["class_type"]?.GetValue<string>() == "KSampler").ToArray();
        if (samplers.Length != 1 || samplers[0].Value?["inputs"] is not JsonObject sampler ||
            sampler["cfg"] is not JsonValue cfg || !cfg.TryGetValue<double>(out double guidance) ||
            !double.IsFinite(guidance) || guidance <= 1 ||
            sampler["negative"] is not JsonArray { Count: 2 } link ||
            link[0] is not JsonValue idNode || !idNode.TryGetValue<string>(out string? id) || id == null ||
            link[1] is not JsonValue slotNode || !slotNode.TryGetValue<int>(out int slot) ||
            graph[id]?["inputs"] is not JsonObject inputs)
            throw Unsupported();

        if (sampler["positive"] is not JsonArray { Count: 2 } positive ||
            JsonNode.DeepEquals(positive, link)) throw Unsupported();
        string? kind = graph[id]?["class_type"]?.GetValue<string>();
        string field = (kind, slot) switch
        {
            ("CLIPTextEncode", 0) => "text",
            ("TextEncodeQwenImage21", 1) => "negative_prompt",
            _ => throw Unsupported()
        };
        // Require an existing text field. Preserve the checkpoint author's
        // default negative conditioning, then append the user's exclusions.
        if (inputs[field] is not JsonValue old || !old.TryGetValue<string>(out string? existing))
            throw Unsupported();
        inputs[field] = string.IsNullOrWhiteSpace(existing) ? negative : existing.TrimEnd() + ", " + negative;
    }

    private static InvalidDataException Unsupported() => new(
        "The selected image model does not expose active negative conditioning (for example a CFG=1 distilled model). Choose a compatible image model on the PC or leave the negative prompt blank.");
}
