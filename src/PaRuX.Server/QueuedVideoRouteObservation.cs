using System.Text.Json.Nodes;

using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Exact equality of the observed route selection and installed build labels, not a byte
/// digest, process lease, or assertion that a particular native graph consumed the inputs.</summary>
internal sealed record QueuedVideoRouteObservation(string Lane, string Capability, string? Mode,
    string? ChosenFile, bool UsesOverride, string Family, string Checkpoint, string ResolvedTemplate,
    string StartImageTemplate, string LoaderNode, string LoaderClass, string LoaderInput,
    bool CheckpointPinned, string? PinnedFile, ComfyBuildIdentity? RuntimeBuild, int Width, int Height, int Fps,
    int RequestedFrames, string ClipFrames)
{
    internal static QueuedVideoRouteObservation Observe(MediaCheckpointEffective effective,
        VideoFamilyContract family, VideoRenderPlan plan) => Capture(effective, family, plan,
            MediaContentLaneStore.Get(), new ComfyRuntimeStore().GetActiveIdentity());

    internal static QueuedVideoRouteObservation Capture(MediaCheckpointEffective effective,
        VideoFamilyContract family, VideoRenderPlan plan, string lane, ComfyBuildIdentity? runtime)
    {
        if (MediaContentLanes.Normalize(lane) != lane || effective.Type != "video"
            || effective.Routing is { IsRefusal: true }
            || effective.Routing is { } route && (route.Capability != ModelCapabilityIds.VideoGenerate
                || !ScopedRouteMode.All.Contains(route.Mode, StringComparer.Ordinal)))
            throw new InvalidDataException("The selected video route could not be confirmed. Review it and try again.");
        return new(lane, ModelCapabilityIds.VideoGenerate, effective.Routing?.Mode, effective.Routing?.ChosenFile,
            effective.Routing?.UsesOverride ?? false, family.FamilyId, effective.File, effective.TemplateFile,
            family.TemplateFileFor(VideoFamilyContracts.RegistryFamilyOf(family), hasStartImage: true),
            effective.LoaderNode, effective.LoaderClass, effective.LoaderInput, effective.IsCheckpointPinned,
            effective.PinnedFile, runtime, plan.Width, plan.Height, plan.Fps, plan.RequestedFrames, string.Join(",", plan.ClipFrameCounts));
    }

    internal void RequireSubmittedCheckpoint(JsonObject request)
    {
        string? submitted = SubmittedMediaCheckpoint.Read(request, LoaderNode, LoaderInput, LoaderClass,
            allowGguf: true);
        if (!string.Equals(Checkpoint, submitted, StringComparison.Ordinal))
            throw new InvalidDataException("The final video workflow did not select the reviewed checkpoint. No clip was submitted.");
    }

    // A legacy review cannot authorize a fresh continuation; already generated outputs can
    // still be reattached and finalized without rereading the model selection.
    internal static QueuedVideoRouteObservation? RequireRecoveryReview(bool hasSourceImage,
        QueuedVideoRouteObservation? saved) => hasSourceImage
        ? saved ?? throw new InvalidDataException(
            "The saved start-image route was not recorded. No remaining clips were submitted. Review the start image and start a new job.")
        : saved is null ? null : throw new InvalidDataException("The saved start-image route does not match the video job.");

    internal void RequireSame(QueuedVideoRouteObservation current)
    {
        if (this != current)
            throw new InvalidDataException("The video model selection, workflow, runtime build or lane changed. Review the start image and try again.");
    }
}
