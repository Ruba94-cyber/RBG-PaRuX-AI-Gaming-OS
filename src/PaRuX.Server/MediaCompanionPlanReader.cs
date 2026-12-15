using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Companion plan for the checkpoint the next job of a media type will load. Read-only.</summary>
internal static class MediaCompanionPlanReader
{
    internal static MediaCompanionPlan Build(string type, bool observeOnly = false)
    {
        MediaCheckpointEffective effective = observeOnly
            ? MediaCheckpointResolution.ObserveForVerification(type) : MediaCheckpointResolution.Resolve(type);
        string fileName = effective.File;
        string checkpointPath = LocalAiPaths.MainModelPath(fileName);
        MediaFamilyDetection detection = File.Exists(checkpointPath)
            ? MediaFamilyDetector.DetectFile(checkpointPath, MediaCompanionRegistry.Shipped)
            : new MediaFamilyDetection(null, null, "unidentified",
                "The checkpoint " + fileName + " is not installed in ComfyUI's diffusion_models or checkpoints folder.", false, false, 0);
        return BuildForDetection(type, fileName, detection);
    }

    // The guided worker supplies the detection from the exact pinned file read lease.
    internal static MediaCompanionPlan BuildForDetection(string type, string fileName, MediaFamilyDetection detection)
    {
        string[] folders = MediaCompanionRegistry.Shipped.Families
            .SelectMany(family => family.Companions)
            .Select(companion => companion.Folder)
            .Append("diffusion_models")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var installed = MediaCompanionResolver.ScanFolders(Path.Combine(LocalAiPaths.ComfyApp, "models"), folders);
        return MediaCompanionResolver.BuildPlan(type, fileName, detection, MediaCompanionRegistry.Shipped, installed);
    }
}
