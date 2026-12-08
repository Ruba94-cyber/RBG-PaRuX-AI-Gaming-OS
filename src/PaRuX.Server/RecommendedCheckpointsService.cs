using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Fresh publisher-observed alternatives for the active media workflow on this PC.
/// Historical examples are retained for fixture/rollback compatibility only.</summary>
public static class RecommendedCheckpointsService
{
    private static readonly (string Type, string Capability)[] DesktopTypes =
    [
        ("image", ModelCapabilityIds.ImageGenerate), ("edit", ModelCapabilityIds.ImageEdit),
        ("video", ModelCapabilityIds.VideoGenerate)
    ];

    internal static IReadOnlyList<RecommendedCheckpoint> Current(InternetSettingsService internet)
    {
        if (CorporateMode.IsActive || GamingHardOffWatch.MarkerActive()
            || ModelNetworkPolicy.IsOffline() || !internet.GetEnabled())
            return Array.Empty<RecommendedCheckpoint>();
        MediaDiscoveryLive.Snapshot snapshot = MediaDiscoveryLive.ReadSnapshot();
        if (!MediaDiscoveryLive.IsDiscoveryUsable(snapshot.Status, internetEnabled: internet.GetEnabled)
            || snapshot.Status.LastSuccess is not { } last)
            return Array.Empty<RecommendedCheckpoint>();

        var (hardware, _, _) = MediaCatalogueLive.DetectHardware();
        var active = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (type, _) in DesktopTypes)
            if (MediaCheckpointResolution.Resolve(type).FamilyId is { } family) active[type] = family;
        return ForCurrentDiscovery(snapshot.Catalogue, last, hardware, MediaCatalogueLive.InstalledFiles(), active);
    }

    internal static IReadOnlyList<RecommendedCheckpoint> ForCurrentDiscovery(MediaCatalogue catalogue,
        DateTime lastObservation, MediaHardware hardware, ISet<string> installed, IReadOnlyDictionary<string, string> active)
    {
        var result = new List<RecommendedCheckpoint>();
        foreach (var (type, capability) in DesktopTypes)
        {
            if (!active.TryGetValue(type, out string? family) || catalogue.CapabilityOf(capability) == null) continue;
            MediaSelection selection = MediaSelectionEngine.Select(catalogue, capability, "standard", hardware,
                installed, _ => null);
            MediaEvaluatedVariant? selected = MediaDiscoveryRanking.BestProposed(selection.Ranked.Where(item =>
            {
                var v = item.Variant;
                return item.Family.RegistryFamily == family && item.Family.AutoSelect && v.IsDiscovered
                    && v.Discovery!.LastObservedUtc == lastObservation && v.ListingVerified && v.Lane == "standard"
                    && v.SizeBasis == "exact_listing" && v.SizeBytes is >= MediaDiscoveryPolicy.MinFileBytes
                        and <= MediaDiscoveryPolicy.MaxFileBytes && !v.Bundled
                    // This legacy swap path validates the actual safetensors family before it publishes.
                    // GGUF media uses its separately managed workflow and loader gate.
                    && v.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
                    && v.FileName == v.Path?.Split('/')[^1] && ModelDiscoveryIdentity.IsSafeRepoId(v.Repository)
                    && ModelDiscoveryIdentity.IsSafeRepoFilePath(v.Path) && ModelRevisionIdentity.IsValid(v.Revision)
                    && v.License is { Length: > 0 } && ModelLicenseReviewRules.IsConservativePermissiveSpdx(v.License)
                    && MediaDiscoveryPolicy.LiveExecutionBlock(v.Path!, v.Precision) is null
                    && VerifiedDownload.IsValidSha256(v.Sha256) && (item.Fit.Class == MediaFitClass.Fits || item.Fit.IsLightOffload);
            }), "standard");
            if (selected is null) continue;
            var checkpoint = selected.Variant;
            result.Add(new RecommendedCheckpoint
            {
                Id = checkpoint.Id, Type = type, CapabilityId = capability, Title = checkpoint.Title,
                Description = "Catalogue checked " + lastObservation.ToString("yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture) + " UTC. " + selected.Fit.Reason,
                HuggingFaceRepoId = checkpoint.Repository!, FileName = checkpoint.FileName,
                DownloadUrl = ModelDiscoveryIdentity.PinnedUrl(checkpoint.Repository!, checkpoint.Revision!, checkpoint.Path!),
                EstimatedSizeBytes = checkpoint.SizeBytes!.Value,
                Revision = checkpoint.Revision, Sha256 = checkpoint.Sha256, License = checkpoint.License
            });
        }
        return result;
    }

    // Historical workflow examples used by compatibility fixtures, never the live recommendation endpoint.
    public static IReadOnlyList<RecommendedCheckpoint> List { get; } = new List<RecommendedCheckpoint>
    {
        new()
        {
            Id = "z-image-turbo-bf16", Type = "image", Title = "Z-Image Turbo (bf16, full precision)",
            CapabilityId = ModelCapabilityIds.ImageGenerate,
            Description = "Workflow-compatible full-precision variant. It uses the paired text encoder and VAE; image-quality and generation-time differences still need a same-prompt local comparison.",
            HuggingFaceRepoId = "Comfy-Org/z_image_turbo",
            FileName = "z_image_turbo_bf16.safetensors",
            DownloadUrl = "https://huggingface.co/Comfy-Org/z_image_turbo/resolve/main/split_files/diffusion_models/z_image_turbo_bf16.safetensors",
            EstimatedSizeBytes = 12_309_866_400
        },
        new()
        {
            Id = "z-image-turbo-int8", Type = "image", Title = "Z-Image Turbo (int8, mid precision)",
            CapabilityId = ModelCapabilityIds.ImageGenerate,
            Description = "Workflow-compatible int8 variant. File size and precision differ from the bundled checkpoint; quality and generation speed are not yet compared on this PC.",
            HuggingFaceRepoId = "Comfy-Org/z_image_turbo",
            FileName = "z_image_turbo_int8_convrot.safetensors",
            DownloadUrl = "https://huggingface.co/Comfy-Org/z_image_turbo/resolve/main/split_files/diffusion_models/z_image_turbo_int8_convrot.safetensors",
            EstimatedSizeBytes = 6_201_001_296
        },
        new()
        {
            Id = "flux2-klein-base-4b", Type = "edit", Title = "FLUX.2 [klein] 4B - base (non-distilled)",
            CapabilityId = ModelCapabilityIds.ImageEdit,
            Description = "The base training checkpoint behind PaRuX's default edit model (which is klein's distilled/turbo variant) - same 4B architecture, same text encoder and VAE pairing, but from before speed-distillation. Similar file size; likely needs more sampling steps than the distilled default for its full quality, so treat it as an experiment rather than a guaranteed upgrade.",
            HuggingFaceRepoId = "fwwrsd/comfy-org-flux2-klein-4b",
            FileName = "flux-2-klein-base-4b.safetensors",
            DownloadUrl = "https://huggingface.co/fwwrsd/comfy-org-flux2-klein-4b/resolve/main/split_files/diffusion_models/flux-2-klein-base-4b.safetensors",
            EstimatedSizeBytes = 7_751_105_712
        }
    };
}
