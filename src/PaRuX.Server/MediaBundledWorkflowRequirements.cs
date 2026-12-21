using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Reads the shipped graph, not the user's runtime graph, model files or inventory.</summary>
internal static class MediaBundledWorkflowRequirements
{
    internal sealed record Shape(string Input, string Output, string CheckpointFolder, IReadOnlyList<MediaWorkflowCompanionRequirement> Companions);
    private static readonly ConcurrentDictionary<(string Family, string Pipeline), Lazy<Shape?>> Shipped = new();
    private const string ProbeImage = "workflow-preview-placeholder.png";
    private const int MaximumGraphLength = 128 * 1024;
    private const int MaximumGraphNodes = 128;
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<InstalledComfyFile>> NoInventory =
        new Dictionary<string, IReadOnlyList<InstalledComfyFile>>();

    internal static MediaWorkflowRequirements? Capture(MediaCatalogueFamily family, MediaCatalogueVariant variant,
        bool current, string? exactUrl)
    {
        if (!current || variant.Discovery?.LastObservedUtc is not { Kind: DateTimeKind.Utc } observed
            || observed == default || !family.IsSupported || !MediaSetupPlanner.HasGuidedDiscoveryMetadata(family, variant)
            || variant.AdditionalFiles.Count != 0 || !MediaDiscoveryPolicy.IsSingleFileDiscoverable(family.RegistryFamily)
            || MediaCompanionRegistry.Shipped.FindFamily(family.RegistryFamily!) is not { IsSupported: true } definition
            || MediaCatalogue.PipelineOf(family.Capability) is not { } pipeline || pipeline is not ("image" or "edit" or "video")
            || variant.Sha256 != ModelDiscoveryIdentity.NormalizeSha256(variant.Sha256)
            || definition.Companions.Any(row => string.Equals(row.FileName, variant.FileName, StringComparison.OrdinalIgnoreCase))
            || exactUrl != ModelDiscoveryIdentity.PinnedUrl(variant.Repository!, variant.Revision!, variant.Path!))
            return null;
        var shape = Shipped.GetOrAdd((definition.Id, pipeline), _ =>
            new Lazy<Shape?>(() => Inspect(definition, pipeline, ConfigAssets.ReadEmbedded))).Value;
        return shape is not null ? new(variant.Id, family.Id, family.Capability, variant.Repository!, variant.Path!,
            variant.FileName, variant.Revision!, variant.SizeBytes!.Value, variant.Sha256!, variant.License,
            observed, shape.Input, shape.Output, shape.Companions) { CheckpointFolder = shape.CheckpointFolder } : null;
    }

    internal static Shape? Inspect(RegistryFamily family, string pipeline, Func<string, string?> readEmbedded)
    {
        try
        {
            if (family.TemplateFor(pipeline) is not { } template || family.MainLoader is not { } loader
                || !MediaWorkflowPreparationRules.AllowsCheckpointFolder(loader.Folder)
                || !MediaCompanionRegistry.LoaderFolders.TryGetValue(loader.ClassType + "." + loader.Input, out string? checkpointFolder)
                || checkpointFolder != loader.Folder
                || family.Companions.Count > 8 || family.Companions.Any(component =>
                    !MediaWorkflowPreparationRules.AllowsCompanionFolder(component.Role, component.Folder)))
                return null;
            var video = pipeline == "video" ? VideoFamilyContracts.ForFamilyId(family.Id) : null;
            if (pipeline == "video" && (video is null || video.LoaderNode != loader.Node
                    || video.LoaderClass != loader.ClassType || video.LoaderInput != loader.Input))
                return null;

            string output = video is null ? "image" : "video";
            string? mode = pipeline switch { "image" => "prompt", "edit" => "image_and_prompt", "video" => "prompt", _ => null };
            if (mode is null || !InspectGraph(template, sourceImage: pipeline == "edit")) return null;
            if (video is { StartImageMode: VideoStartImageMode.SeparateTemplate or VideoStartImageMode.AttachToLatent })
            {
                if (!InspectGraph(video.TemplateFileFor(family, hasStartImage: true), sourceImage: true, probeVideoImage: true))
                    return null;
                mode = "prompt_optional_start_image";
            }
            return new(mode, output, loader.Folder, Array.AsReadOnly(family.Companions.Select(PreparationRow).ToArray()));

            bool InspectGraph(string name, bool sourceImage, bool probeVideoImage = false)
            {
                if (readEmbedded(name) is not { Length: > 0 and <= MaximumGraphLength } json
                    || JsonNode.Parse(json) is not JsonObject request
                    || request["prompt"] is not JsonObject graph || graph.Count is < 1 or > MaximumGraphNodes
                    || graph[loader.Node] is not JsonObject main
                    || (string?)main["class_type"] != loader.ClassType || main["inputs"] is not JsonObject mainInputs
                    || (string?)mainInputs[loader.Input] is not { Length: > 0 } mainFile)
                    return false;
                string[] outputs = graph.Where(item => item.Value is JsonObject node
                    && (string?)node["class_type"] == (video is null ? "SaveImage" : "SaveVideo"))
                    .Select(item => item.Key).Take(2).ToArray();
                string expectedOutput = video?.OutputNode ?? (pipeline == "edit" ? "19" : family.Id == "qwen-image-2.1" ? "9" : "10");
                if (outputs is not [var deliverable] || deliverable != expectedOutput) return false;

                // Verify the exact registry loader layout via the same in-memory
                // resolver as execution, with no occupancy inspection. This
                // preview never uses its "installed" or "missing" states.
                var detection = new MediaFamilyDetection(family.Id, family.DisplayName, family.Support,
                    null, false, false, 0);
                MediaCompanionPlan plan = MediaCompanionGraph.PrepareSubmissionGraph(request, pipeline, detection,
                    MediaCompanionRegistry.Shipped, NoInventory);
                if (plan.MainFileName != mainFile || plan.Companions.Count != family.Companions.Count)
                    return false;
                string? probeNode = probeVideoImage ? video?.ApplyStartImage(request, ProbeImage) : null;
                if (probeVideoImage && (probeNode is null || graph[probeNode] is not JsonObject image
                    || (string?)image["class_type"] != "LoadImage" || (string?)image["inputs"]?["image"] != ProbeImage))
                    return false;
                if (Ancestors(graph, deliverable) is not { } inputs || !inputs.Contains(loader.Node)) return false;
                IReadOnlyList<VideoNodeInput> promptSlots = video?.Prompt ?? (pipeline == "edit"
                    ? [new("7", ComfyWorkflowRunner.EditInstructionInput(request))]
                    : [new("4", family.Id == "qwen-image-2.1" ? "prompt" : "text")]);
                bool HasLiteralInput(VideoNodeInput slot) => inputs.Contains(slot.Node)
                    && graph[slot.Node]?["inputs"]?[slot.Input] is JsonValue value && value.TryGetValue<string>(out _);
                if (promptSlots.Count == 0 || !promptSlots.All(HasLiteralInput)) return false;
                foreach (var component in family.Companions)
                {
                    (string? nodeClass, string? input) = component.Role switch
                    {
                        "text_encoder" => ("CLIPLoader", "clip_name"), "vae" => ("VAELoader", "vae_name"),
                        "diffusion_model" => ("UNETLoader", "unet_name"), _ => (null, null)
                    };
                    if (nodeClass is null || input is null
                        || !MediaCompanionRegistry.LoaderFolders.TryGetValue(nodeClass + "." + input, out string? graphFolder)
                        || graphFolder != component.Folder || !graph.Any(item => inputs.Contains(item.Key)
                        && (component.Role != "diffusion_model" || item.Key != loader.Node)
                        && item.Value is JsonObject node && (string?)node["class_type"] == nodeClass
                        && (string?)node["inputs"]?[input] == component.FileName))
                        return false;
                }
                string[] images = graph.Where(item => item.Value is JsonObject node && (string?)node["class_type"] == "LoadImage")
                    .Select(item => item.Key).Take(2).ToArray();
                return sourceImage ? images is [var requiredImage] && HasLiteralInput(new(requiredImage, "image"))
                    && requiredImage == (probeVideoImage ? probeNode : "4")
                    : images.Length == 0;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or JsonException or ArgumentException)
        { return null; }
    }

    internal static MediaWorkflowCompanionRequirement PreparationRow(RegistryCompanion component)
    {
        var record = component.Source;
        var source = record.IsPinned && component.License is { } license
            ? new MediaWorkflowCompanionSource(record.Repository!, record.Path!, record.Revision!, record.Sha256!, license)
            : null;
        return new(component.Role, component.FileName,
            record is { IsPinned: true, SizeBytes: > 0 and <= MediaWorkflowPreparationRules.MaximumFileBytes } ? record.SizeBytes : null)
        {
            ModelFolder = component.Folder,
            RecordedSource = source is not null && MediaWorkflowPreparationRules.IsCanonicalSource(source, component.FileName, record.SizeBytes)
                ? source : null
        };
    }

    private static HashSet<string>? Ancestors(JsonObject graph, string output)
    {
        var complete = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        return Visit(output) ? complete : null;

        // Graph size has already been capped. An unresolved link or cycle
        // is not corroboration of an input connected to the bundled output.
        bool Visit(string id)
        {
            if (complete.Contains(id)) return true;
            if (!visiting.Add(id) || graph[id] is not JsonObject node || node["inputs"] is not JsonObject inputs)
                return false;
            foreach (var item in inputs)
                if (item.Value is JsonArray { Count: 2 } pair && pair[0] is JsonValue link
                    && link.TryGetValue<string>(out string? source) && source is not null
                    && pair[1] is JsonValue socket && socket.TryGetValue<int>(out int index)
                    && (index < 0 || !Visit(source)))
                    return false;
            visiting.Remove(id);
            complete.Add(id);
            return true;
        }
    }
}
