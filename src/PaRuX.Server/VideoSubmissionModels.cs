using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>Only attributes managed video output when every submitted clip has the same known loader literals.
/// No file lookup, runtime attestation or recovery inference is implied.</summary>
internal sealed class VideoSubmissionModels
{
    internal sealed record Checkpoints(string Primary, string? Secondary);
    private bool _observed;
    internal Checkpoints? Confirmed { get; private set; }

    internal void Observe(JsonObject request, VideoFamilyContract contract)
    {
        var primary = Read(request, new VideoNodeInput(contract.LoaderNode, contract.LoaderInput), contract.LoaderClass, allowGguf: true);
        var secondary = contract.SecondaryCheckpoint is { } target ? Read(request, target, "UNETLoader", allowGguf: false) : null;
        Checkpoints? current = primary == null || (contract.SecondaryCheckpoint.HasValue && secondary == null)
            ? null : new(primary, secondary);
        if (!_observed) Confirmed = current;
        else if (current != Confirmed) Confirmed = null;
        _observed = true;
    }

    private static string? Read(JsonObject request, VideoNodeInput input, string expectedClass, bool allowGguf)
    {
        if (request["prompt"] is not JsonObject prompt || prompt[input.Node] is not JsonObject loader ||
            loader["class_type"] is not JsonValue literal || !literal.TryGetValue<string>(out string? cls) ||
            loader["inputs"] is not JsonObject inputs)
            return null;
        bool gguf = allowGguf && cls == "UnetLoaderGGUF";
        if (!gguf && cls != expectedClass) return null;
        if (inputs[gguf ? "unet_name" : input.Input] is not JsonValue file || !file.TryGetValue<string>(out string? name))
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
