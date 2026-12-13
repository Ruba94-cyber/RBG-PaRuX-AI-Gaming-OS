using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>Only attributes managed video output when every submitted clip has the same known loader literals.
/// Compares submitted literals, without file lookup or runtime attestation.</summary>
internal sealed class VideoSubmissionModels
{
    internal sealed record Checkpoints(string Primary, string? Secondary, string? LoaderBundleSha256 = null);
    private bool _observed;
    internal Checkpoints? Confirmed { get; private set; }

    internal void Observe(JsonObject request, VideoFamilyContract contract)
    {
        Checkpoints? current = Read(request, contract);
        if (!_observed) Confirmed = current;
        else if (current != Confirmed) Confirmed = null;
        _observed = true;
    }

    internal static Checkpoints? Read(JsonObject request, VideoFamilyContract contract)
    {
        var primary = SubmittedMediaCheckpoint.Read(request, contract.LoaderNode, contract.LoaderInput, contract.LoaderClass, allowGguf: true);
        var secondary = contract.SecondaryCheckpoint is { } target ? SubmittedMediaCheckpoint.Read(request, target.Node, target.Input, "UNETLoader", allowGguf: false) : null;
        return primary == null || (contract.SecondaryCheckpoint.HasValue && secondary == null)
            ? null : new(primary, secondary);
    }

    /// <summary>A narrow, versioned graph-literal receipt for the two shipped clip-continuation
    /// families. The known loader inputs and their consumers are checked, not the files or engine.
    /// The supported text/start-image topologies have the same model loader identity.</summary>
    internal static Checkpoints? ReadContinuation(JsonObject request, VideoFamilyContract contract)
    {
        if (Read(request, contract) is not { } checkpoints || request["prompt"] is not JsonObject { Count: <= 64 } graph)
            return null;

        bool wan = contract.FamilyId == VideoFamilyContracts.Wan.FamilyId;
        if (!wan && contract.FamilyId != VideoFamilyContracts.Ltx.FamilyId) return null;
        string? primaryClass = Field(graph[contract.LoaderNode] as JsonObject, "class_type");
        string[] primaryFields = primaryClass switch
        {
            "UNETLoader" when wan => ["unet_name", "weight_dtype"],
            "UnetLoaderGGUF" when wan => ["unet_name"],
            "CheckpointLoaderSimple" when !wan => ["ckpt_name"],
            _ => []
        };
        if (primaryFields.Length == 0) return null;
        string[]? primary = ReadLoader(graph, contract.LoaderNode, primaryClass!, primaryFields);
        string[]? clip = ReadLoader(graph, "2", "CLIPLoader", ["clip_name", "type", "device"]);
        string[]? vae = wan ? ReadLoader(graph, "3", "VAELoader", ["vae_name"]) : [];
        JsonObject? output = (graph[contract.OutputNode] as JsonObject)?["inputs"] as JsonObject;
        string? format = Field(output, "format");
        string? codec = Field(output, "codec");
        if (primary is null || clip is null || vae is null || !ValidOption(format) || !ValidOption(codec)
            || !Link(graph, contract.OutputNode, "SaveVideo", "video", "10", 0)
            || !Link(graph, "10", "CreateVideo", "images", "9", 0)
            || !Link(graph, "9", "VAEDecode", "samples", "8", 0)
            || clip[3] != (wan ? "wan" : "ltxv")
            || graph.Any(node => Field(node.Value as JsonObject, "class_type") is { } kind
                && kind.Contains("Loader", StringComparison.OrdinalIgnoreCase)
                && node.Key != contract.LoaderNode && node.Key != "2" && (!wan || node.Key != "3"))
            || !KnownConsumers(graph, wan))
            return null;

        byte[] receipt = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new[] { "parux-video-loader-bundle-v1", contract.FamilyId }, primary, clip, vae,
                new[] { format!, codec! } });
        return checkpoints with { LoaderBundleSha256 = Convert.ToHexStringLower(SHA256.HashData(receipt)) };
    }

    private static string[]? ReadLoader(JsonObject graph, string id, string kind, string[] fields)
    {
        if (graph[id] is not JsonObject node || Field(node, "class_type") != kind
            || node["inputs"] is not JsonObject inputs || inputs.Count != fields.Length) return null;
        var values = new string[fields.Length + 2];
        values[0] = id;
        values[1] = kind;
        for (int i = 0; i < fields.Length; i++)
        {
            string? value = Field(inputs, fields[i]);
            if (i == 0 ? SubmittedMediaCheckpoint.ValidName(value) is null || !WellFormedUtf16(value!)
                : !ValidOption(value))
                return null;
            values[i + 2] = value!;
        }
        return values;
    }

    private static bool WellFormedUtf16(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (i + 1 >= text.Length || !char.IsSurrogatePair(text[i], text[i + 1])) return false;
            i++;
        }
        return true;
    }

    private static bool ValidOption(string? value) =>
        value is { Length: > 0 and <= 32 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>Bind the final built-in image graph to the exact upload name before queueing.
    /// This does not claim the renderer read those bytes or followed the reference.</summary>
    internal static void RequireStartImage(JsonObject request, VideoFamilyContract contract, string expectedName)
    {
        if (!HasStartImage(request, contract, expectedName))
            throw new InvalidDataException(
                "The video workflow did not bind the selected start image. No clip was submitted.");
    }

    private static bool HasStartImage(JsonObject request, VideoFamilyContract contract, string name)
    {
        bool wan = contract.FamilyId == VideoFamilyContracts.Wan.FamilyId;
        if ((!wan && contract.FamilyId != VideoFamilyContracts.Ltx.FamilyId)
            || request["prompt"] is not JsonObject { Count: <= 64 } graph
            || name is not { Length: > 0 and <= 255 }
            || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ' ' or '(' or ')')
            || name.Trim() != name || Path.GetExtension(name) is not (".png" or ".jpg" or ".jpeg" or ".webp")
            || graph[contract.StartImageLatent.Node] is not JsonObject latent
            || Field(latent, "class_type") != (wan ? "Wan22ImageToVideoLatent" : "LTXVImgToVideo")
            || latent["inputs"] is not JsonObject latentInputs
            || latentInputs[contract.StartImageLatent.Input] is not JsonArray { Count: 2 } edge
            || edge[0] is not JsonValue idValue || !idValue.TryGetValue<string>(out string? imageId)
            || string.IsNullOrEmpty(imageId) || (!wan && imageId != contract.StartImageLoadNode)
            || edge[1] is not JsonValue portValue || !portValue.TryGetValue<int>(out int port) || port != 0
            || graph[imageId] is not JsonObject image || Field(image, "class_type") != "LoadImage"
            || image["inputs"] is not JsonObject { Count: 1 } imageInputs || Field(imageInputs, "image") != name
            || !KnownConsumers(graph, wan)
            || !Link(graph, contract.OutputNode, "SaveVideo", "video", "10", 0)
            || !Link(graph, "10", "CreateVideo", "images", "9", 0)
            || !Link(graph, "9", "VAEDecode", "samples", "8", 0))
            return false;
        return true;
    }

    private static bool KnownConsumers(JsonObject graph, bool wan)
    {
        if (!Link(graph, "4", "CLIPTextEncode", "clip", "2", 0)
            || !Link(graph, "5", "CLIPTextEncode", "clip", "2", 0)) return false;
        if (wan)
            return Link(graph, "6", "Wan22ImageToVideoLatent", "vae", "3", 0)
                && Link(graph, "7", "ModelSamplingSD3", "model", "1", 0)
                && Link(graph, "8", "KSampler", "model", "7", 0)
                && Link(graph, "8", "KSampler", "positive", "4", 0)
                && Link(graph, "8", "KSampler", "negative", "5", 0)
                && Link(graph, "8", "KSampler", "latent_image", "6", 0)
                && Link(graph, "9", "VAEDecode", "vae", "3", 0);

        return Link(graph, "8", "SamplerCustom", "model", "1", 0)
            && Link(graph, "8", "SamplerCustom", "positive", "7", 0)
            && Link(graph, "8", "SamplerCustom", "negative", "7", 1)
            && Link(graph, "8", "SamplerCustom", "sampler", "13", 0)
            && Field(graph["13"] as JsonObject, "class_type") == "KSamplerSelect"
            && Link(graph, "8", "SamplerCustom", "sigmas", "12", 0)
            && Link(graph, "9", "VAEDecode", "vae", "1", 2)
            && (Link(graph, "7", "LTXVConditioning", "positive", "4", 0)
                && Link(graph, "7", "LTXVConditioning", "negative", "5", 0)
                && Field(graph["6"] as JsonObject, "class_type") == "EmptyLTXVLatentVideo"
                && Link(graph, "12", "LTXVScheduler", "latent", "6", 0)
                && Link(graph, "8", "SamplerCustom", "latent_image", "6", 0)
                || Link(graph, "7", "LTXVConditioning", "positive", "6", 0)
                && Link(graph, "7", "LTXVConditioning", "negative", "6", 1)
                && Link(graph, "6", "LTXVImgToVideo", "positive", "4", 0)
                && Link(graph, "6", "LTXVImgToVideo", "negative", "5", 0)
                && Link(graph, "6", "LTXVImgToVideo", "vae", "1", 2)
                && Link(graph, "12", "LTXVScheduler", "latent", "6", 2)
                && Link(graph, "8", "SamplerCustom", "latent_image", "6", 2));
    }

    private static bool Link(JsonObject graph, string id, string kind, string input, string source, int output) =>
        graph[id] is JsonObject node && Field(node, "class_type") == kind && node["inputs"] is JsonObject inputs
        && inputs[input] is JsonArray { Count: 2 } link
        && link[0] is JsonValue src && src.TryGetValue<string>(out string? actual) && actual == source
        && link[1] is JsonValue port && port.TryGetValue<int>(out int actualPort) && actualPort == output;

    private static string? Field(JsonObject? node, string key) =>
        node?[key] is JsonValue literal && literal.TryGetValue<string>(out string? value) ? value : null;

    internal static Checkpoints RequireContinuationReceipt(Checkpoints? saved, VideoFamilyContract contract)
    {
        if (saved is null || SubmittedMediaCheckpoint.ValidName(saved.Primary) is null
            || saved.LoaderBundleSha256 is not { Length: 64 } digest
            || !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            (contract.SecondaryCheckpoint.HasValue
                ? saved.Secondary?.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) != true
                    || SubmittedMediaCheckpoint.ValidName(saved.Secondary) is null
                : saved.Secondary is not null))
            throw new VideoContinuationLoaderException(
                "The saved video does not have a complete submitted model and companion loader receipt. No new clip was submitted.");
        return saved;
    }

    internal static void RequireSameContinuationLoaders(JsonObject request, VideoFamilyContract contract, Checkpoints saved)
    {
        if (ReadContinuation(request, contract) != saved)
            throw new VideoContinuationLoaderException(
                "The video model or companion loader selection no longer matches the saved submission. No replacement clip was submitted.");
    }
}

internal sealed class VideoContinuationLoaderException(string message) : InvalidOperationException(message) { }

internal sealed class VideoContinuationAlreadySubmittedException()
    : InvalidOperationException("A remaining clip already has a saved submission attempt but no recovered output. No duplicate clip was submitted.")
{ }
