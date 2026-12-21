using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>One input of one node in a video workflow template.</summary>
internal readonly record struct VideoNodeInput(string Node, string Input);

/// <summary>How a start image (the user's image, or the previous clip's last frame) reaches the graph.</summary>
internal enum VideoStartImageMode
{
    /// <summary>The text-to-video template takes it: a LoadImage node is added and linked to <see cref="VideoFamilyContract.StartImageLatent"/>.</summary>
    AttachToLatent,
    /// <summary>The family ships a second template that already holds a LoadImage node (<see cref="VideoFamilyContract.StartImageLoadNode"/>).</summary>
    SeparateTemplate,
    /// <summary>Text-to-video only: the graph takes no image, so a user start image and multi-clip continuity are refused.</summary>
    None
}

internal sealed record VideoRenderPlan(int Width, int Height, int Fps, int RequestedFrames, IReadOnlyList<int> ClipFrameCounts)
{
    internal double OutputDurationSeconds => RequestedFrames / (double)Fps;
}

/// <summary>What one clip of a video job is made of, so the runner can fill any family's graph.</summary>
internal sealed record VideoClipSettings(
    string Prompt, long Seed, int Width, int Height, int FrameCount, int Steps, int Fps,
    string JobId, int ClipIndex, string? StartImageName);

/// <summary>
/// The node-level contract of one video family: which loader reads the checkpoint, which nodes carry the prompt, seed, size,
/// frame count, steps, frame rate and start image, where the finished file is saved, and how long one clip may be. The video
/// runner reads this instead of assuming the Wan 2.2 graph, so a family is added by declaring a template and a contract here
/// (the templates themselves come from the companion registry), not by editing the runner. The contract of a job is chosen by
/// the family of the ACTIVE video checkpoint (see <see cref="VideoFamilyContracts.For"/>).
/// </summary>
internal sealed record VideoFamilyContract(
    string FamilyId,
    string LoaderNode,
    string LoaderClass,
    string LoaderInput,
    IReadOnlyList<VideoNodeInput> Prompt,
    IReadOnlyList<VideoNodeInput> Seed,
    IReadOnlyList<VideoNodeInput> Width,
    IReadOnlyList<VideoNodeInput> Height,
    IReadOnlyList<VideoNodeInput> Length,
    IReadOnlyList<VideoNodeInput> Steps,
    IReadOnlyList<VideoNodeInput> Fps,
    VideoNodeInput FilenamePrefix,
    string OutputNode,
    int MinClipFrames,
    int MaxClipFrames,
    int FrameQuantum,
    int SizeMultiple,
    VideoStartImageMode StartImageMode,
    VideoNodeInput StartImageLatent,
    string? StartImageLoadNode,
    IReadOnlyList<VideoNodeInput>? StepSplit = null,
    int MaxPixels = 0,
    int NativeFps = 0,
    VideoNodeInput? SecondaryCheckpoint = null)
{
    /// <summary>The step at which a two-expert graph hands over from the first sampler to the second (half the steps, as in
    /// the official Wan 2.2 14B template). Written to every <see cref="StepSplit"/> input.</summary>
    internal static int SplitStepFor(int steps) => Math.Max(1, steps / 2);

    /// <summary>True when one job of this family can only be one clip without a start image (see <see cref="VideoStartImageMode.None"/>).</summary>
    internal bool IsSingleTextClipOnly => StartImageMode == VideoStartImageMode.None;

    /// <summary>The nearest legal clip length at or above <paramref name="requested"/>: 1 + quantum*n, within the family's range.</summary>
    internal int NormalizeFrameCount(int requested)
    {
        int bounded = Math.Clamp(requested, MinClipFrames, MaxClipFrames);
        return 1 + (int)(FrameQuantum * Math.Ceiling((bounded - 1) / (double)FrameQuantum));
    }

    /// <summary>Builds the one actual output clock before any runtime or GPU admission.</summary>
    internal VideoRenderPlan PlanJob(int width, int height, double durationSeconds, int requestedFps, bool hasStartImage)
    {
        int fps = NativeFps > 0 ? NativeFps : requestedFps;
        double frames = Math.Ceiling(durationSeconds * fps);
        if (fps is < 1 or > 60 || !double.IsFinite(frames) || frames < 1
            || frames > (long)MediaJobStore.MaximumVideoClips * MaxClipFrames)
            throw new InvalidDataException("The requested video frame count or frame rate is outside the supported plan.");
        (width, height) = FitSize(width, height);
        if (hasStartImage) RequireExplicitStartImageCanvas(width, height);
        int[] clipFrames = PlanClipFrameCounts((int)frames);
        ComfyWorkflowRunner.EnsureClipPlanRunnable(this, clipFrames, hasStartImage, fps);
        if (clipFrames.Length > MediaJobStore.MaximumVideoClips)
            throw new InvalidDataException("The video needs more clips than can be recovered. Shorten it or reduce its frame rate.");
        return new VideoRenderPlan(width, height, fps, (int)frames, clipFrames);
    }

    /// <summary>A new recovery submission must still fit this family's existing planner.
    /// This does not reclassify already encoded outputs or change the saved layout.</summary>
    internal void RequireContinuationPlan(MediaJobRecord intent)
    {
        // A capped family can legitimately scale one axis below the original
        // request's 256-pixel floor. Validate its fitted canvas, not the raw input.
        int minimumDimension = MaxPixels > 0 ? Math.Max(8, SizeMultiple) : 256;
        if (intent.VideoRequestedFrames < 1
            || intent.VideoRequestedFrames > (long)MediaJobStore.MaximumVideoClips * MaxClipFrames
            || intent.Width < minimumDimension || intent.Width > 3840
            || intent.Height < minimumDimension || intent.Height > 3840
            || intent.Width % 8 != 0 || intent.Height % 8 != 0
            || FitSize(intent.Width, intent.Height) != (intent.Width, intent.Height))
            throw new InvalidDataException("The saved video size or frame plan is outside the supported continuation. No remaining clips were submitted.");

        int[] expected = PlanClipFrameCounts(intent.VideoRequestedFrames);
        if (expected.Length > MediaJobStore.MaximumVideoClips
            || !expected.SequenceEqual(intent.VideoClips.Select(clip => clip.FrameCount)))
            throw new InvalidDataException("The saved video frame plan no longer matches this workflow. No remaining clips were submitted.");
        if (intent.HasSourceImage) RequireExplicitStartImageCanvas(intent.Width, intent.Height);
        ComfyWorkflowRunner.EnsureClipPlanRunnable(this, expected, intent.HasSourceImage, intent.Fps);
    }

    // Wan22ImageToVideoLatent allocates spatial axes with integer division by 16,
    // but resizes and encodes the supplied start image at the requested size.
    // Ask for a new review rather than silently changing the selected canvas.
    private void RequireExplicitStartImageCanvas(int width, int height)
    {
        const int latentStride = 16;
        if (FamilyId != VideoFamilyContracts.Wan.FamilyId
            || (width % latentStride == 0 && height % latentStride == 0))
            return;

        int compatibleWidth = width - width % latentStride;
        int compatibleHeight = height - height % latentStride;
        throw new InvalidDataException(
            $"The Wan 2.2 5B start-image workflow requires video dimensions divisible by 16. "
            + $"The requested {width}x{height} is not compatible. Review {compatibleWidth}x{compatibleHeight} "
            + "and an image with matching proportions, or choose another compatible size. No new clip was submitted.");
    }

    /// <summary>Clip lengths for a video of <paramref name="requestedFrames"/> unique frames. Clips after the first repeat the
    /// previous clip's last frame (it is the start image), which the finalizer drops again.</summary>
    internal int[] PlanClipFrameCounts(int requestedFrames)
    {
        int remainingUniqueFrames = Math.Max(1, requestedFrames);
        var counts = new List<int>();
        while (remainingUniqueFrames > 0)
        {
            int wanted = Math.Min(MaxClipFrames, remainingUniqueFrames + (counts.Count == 0 ? 0 : 1));
            int clipFrames = NormalizeFrameCount(wanted);
            counts.Add(clipFrames);
            remainingUniqueFrames -= clipFrames - (counts.Count == 1 ? 0 : 1);
        }
        return counts.ToArray();
    }

    /// <summary>The size the graph is given: scaled down (aspect kept) to the family's pixel cap when it declares one, then
    /// rounded down to the family's multiple. Identity for a multiple of 1 and no cap.</summary>
    internal (int Width, int Height) FitSize(int width, int height)
    {
        if (MaxPixels > 0 && (long)width * height > MaxPixels)
        {
            double scale = Math.Sqrt(MaxPixels / ((double)width * height));
            width = Math.Max(1, (int)Math.Floor(width * scale));
            height = Math.Max(1, (int)Math.Floor(height * scale));
        }
        return SizeMultiple <= 1 ? (width, height)
            : (Math.Max(SizeMultiple, width - width % SizeMultiple), Math.Max(SizeMultiple, height - height % SizeMultiple));
    }

    /// <summary>Fills the family graph for one clip. The checkpoint file is patched separately (<see cref="ApplyCheckpoint"/>).</summary>
    internal void ApplyClip(JsonObject request, VideoClipSettings clip)
    {
        Set(request, Prompt, clip.Prompt);
        Set(request, Seed, clip.Seed);
        Set(request, Width, clip.Width);
        Set(request, Height, clip.Height);
        Set(request, Length, clip.FrameCount);
        Set(request, Steps, clip.Steps);
        if (StepSplit is { Count: > 0 }) Set(request, StepSplit, SplitStepFor(clip.Steps));
        // A family trained at a fixed frame rate (Wan 2.2 14B: 16 fps) is written at that rate; otherwise motion plays too fast.
        Set(request, Fps, (double)(NativeFps > 0 ? NativeFps : clip.Fps));
        Set(request, new[] { FilenamePrefix }, ClipOutputPrefix(clip));
        if (clip.StartImageName != null) ApplyStartImage(request, clip.StartImageName);
    }

    /// <summary>Require the final graph literals to match the planned clip before sending it.
    /// This does not verify how the engine interprets those inputs or the encoded result.</summary>
    internal void RequireSubmittedClipClock(JsonObject request, VideoClipSettings clip)
    {
        if (request["prompt"] is not JsonObject graph
            || !Matches<int>(graph, Width, clip.Width)
            || !Matches<int>(graph, Height, clip.Height)
            || !Matches<int>(graph, Length, clip.FrameCount)
            || !Matches<double>(graph, Fps, NativeFps > 0 ? NativeFps : clip.Fps))
            throw new InvalidDataException("The final video workflow did not match the planned clip size or timing. No clip was submitted.");
        if (FamilyId == VideoFamilyContracts.Wan14B.FamilyId && !HasReviewedWanExpertRoles(graph, clip))
            throw new InvalidDataException("The final Wan 14B workflow did not preserve the reviewed high-noise and low-noise expert roles. No clip was submitted. Select the reviewed text-to-video pair or restore its workflow template.");
    }

    private static string ClipOutputPrefix(VideoClipSettings clip) =>
        "LocalAI_videos/PaRuX_" + clip.JobId + "_clip_" + (clip.ClipIndex + 1);

    /// <summary>Keep the supported, silent reference routes tied to the reviewed clip intent.
    /// This only checks submitted literals; it cannot attest reference use or decoded output.</summary>
    internal void RequireSubmittedImageClipIntent(JsonObject request, VideoClipSettings clip)
    {
        if (request["prompt"] is JsonObject submitted
            && !LiteralInPositiveRange(submitted, "8", "cfg", maximum: 100))
            throw new InvalidDataException(
                "The image-to-video sampler must use a positive, finite prompt guidance value no greater than 100. No clip was submitted. Restore the reviewed workflow template.");

        if (clip.StartImageName is null || request["prompt"] is not JsonObject graph
            || !MatchesText(graph, Prompt, clip.Prompt)
            || !Matches<long>(graph, Seed, clip.Seed) || !Matches<int>(graph, Steps, clip.Steps)
            || !MatchesText(graph, new[] { FilenamePrefix }, ClipOutputPrefix(clip))
            || !Matches<int>(graph, new[] { new VideoNodeInput(StartImageLatent.Node, "batch_size") }, 1)
            // Owner-approved reference clips have no audio input. A modified
            // local template must not substitute a different media workflow.
            || graph["10"] is not JsonObject video || video["inputs"] is not JsonObject { Count: 2 } mux
            || !mux.ContainsKey("images") || !mux.ContainsKey("fps")
            || !CanConditionOnReviewedImage(graph))
            throw new InvalidDataException(
                "The final image-to-video graph did not preserve the reviewed prompt, seed, single-clip output or image conditioning. No clip was submitted.");
    }

    private bool CanConditionOnReviewedImage(JsonObject graph) =>
        FamilyId == VideoFamilyContracts.Ltx.FamilyId
            ? LiteralInPositiveRange(graph, StartImageLatent.Node, "strength", maximum: 1)
                && graph["8"] is JsonObject sampler && sampler["inputs"] is JsonObject inputs
                && inputs["add_noise"] is JsonValue noise && noise.TryGetValue<bool>(out bool enabled) && enabled
            : FamilyId == VideoFamilyContracts.Wan.FamilyId && LiteralInPositiveRange(graph, "8", "denoise", maximum: 1);

    // Zero CFG leaves only the negative branch in the standard Comfy sampler,
    // even if the exact motion prompt is linked to the positive input.
    private static bool LiteralInPositiveRange(JsonObject graph, string node, string input, double maximum) =>
        graph[node] is JsonObject entry && entry["inputs"] is JsonObject inputs
        && inputs[input] is JsonValue literal && literal.TryGetValue<double>(out double value)
        && double.IsFinite(value) && value > 0 && value <= maximum;

    private static bool MatchesText(JsonObject graph, IReadOnlyList<VideoNodeInput> targets, string expected) =>
        targets.Count > 0 && targets.All(target =>
            graph[target.Node] is JsonObject node && node["inputs"] is JsonObject inputs
            && inputs[target.Input] is JsonValue value && value.TryGetValue<string>(out string? actual)
            && string.Equals(actual, expected, StringComparison.Ordinal));

    // Only the shipped two-expert workflow is approved in this lane. Compare
    // loader literals, all graph edges and the sampler hand-off against the
    // embedded template after applying the planned clip. Do not equate this
    // with an on-disk weight hash, native execution or VRAM acceptance.
    private bool HasReviewedWanExpertRoles(JsonObject graph, VideoClipSettings clip)
    {
        if (clip.StartImageName is not null || ConfigAssets.ReadEmbedded("wan-video-14b-api.json") is not { } json
            || JsonNode.Parse(json) is not JsonObject expectedRequest || expectedRequest["prompt"] is not JsonObject expected
            || graph.Count != expected.Count)
            return false;
        ApplyClip(expectedRequest, clip);
        foreach (var (id, value) in expected)
        {
            if (value is not JsonObject node || node["inputs"] is not JsonObject inputs
                || graph[id] is not JsonObject actual || actual["inputs"] is not JsonObject actualInputs
                || actualInputs.Count != inputs.Count || !JsonNode.DeepEquals(node["class_type"], actual["class_type"]))
                return false;
            foreach (var (field, source) in inputs)
            {
                if (!actualInputs.TryGetPropertyValue(field, out JsonNode? actualValue)) return false;
                // Human-tuned scalar prompt, sampler and encoding values
                // remain possible when they do not change the expert roles.
                bool tuned = (id is "4" or "5") && field == "text"
                    || (id is "8" or "14") && field is ("cfg" or "sampler_name" or "scheduler")
                    || id == "11" && field is ("format" or "codec");
                if (tuned)
                {
                    if (actualValue is not JsonValue scalar || (field == "cfg"
                            ? !scalar.TryGetValue<double>(out double cfg) || !double.IsFinite(cfg)
                            : !scalar.TryGetValue<string>(out string? _)))
                        return false;
                }
                else if (!JsonNode.DeepEquals(source, actualValue)) return false;
            }
        }
        // Both samplers use one set of tuning values for a coherent hand-off.
        return new[] { "cfg", "sampler_name", "scheduler" }.All(field =>
            JsonNode.DeepEquals(graph["8"]!["inputs"]![field], graph["14"]!["inputs"]![field]));
    }

    private static bool Matches<T>(JsonObject graph, IReadOnlyList<VideoNodeInput> targets, T expected)
        where T : struct, IEquatable<T> => targets.Count > 0 && targets.All(target =>
            graph[target.Node] is JsonObject node && node["inputs"] is JsonObject inputs
            && inputs[target.Input] is JsonValue value && value.TryGetValue<T>(out T actual) && actual.Equals(expected));

    /// <summary>Points the loader at the job's checkpoint file.</summary>
    internal void ApplyCheckpoint(JsonObject request, MediaCheckpointEffective effective)
    {
        // The resolution carries the family's own loader (UNETLoader.unet_name, or CheckpointLoaderSimple.ckpt_name for a single-file checkpoint).
        if (effective.IsOverridden) Set(request, new[] { new VideoNodeInput(effective.LoaderNode, effective.LoaderInput) }, effective.File);
    }

    internal string? ApplyStartImage(JsonObject request, string uploadedImageName)
    {
        if (StartImageMode == VideoStartImageMode.None)
            throw new InvalidOperationException(FamilyId + " is text-to-video only and cannot start from an image.");
        if (StartImageMode == VideoStartImageMode.AttachToLatent)
            return ComfyWorkflowRunner.AddWanStartImage(request, uploadedImageName);
        Set(request, new[] { new VideoNodeInput(StartImageLoadNode!, "image") }, uploadedImageName);
        return StartImageLoadNode;
    }

    /// <summary>The template file a clip submits: the start-image template when the family has one and the clip has a start image.</summary>
    internal string TemplateFileFor(RegistryFamily family, bool hasStartImage)
    {
        if (hasStartImage && StartImageMode == VideoStartImageMode.SeparateTemplate)
            return family.StartImageTemplate
                ?? throw new InvalidOperationException(family.DisplayName + " declares no start-image template.");
        return family.TemplateFor("video") ?? throw new InvalidOperationException(family.DisplayName + " has no video template.");
    }

    private static void Set(JsonObject request, IReadOnlyList<VideoNodeInput> targets, object value)
    {
        foreach (VideoNodeInput target in targets)
        {
            JsonObject inputs = request["prompt"]?[target.Node]?["inputs"] as JsonObject
                ?? throw new InvalidDataException("The video workflow has no node " + target.Node + ".");
            inputs[target.Input] = value switch
            {
                string s => JsonValue.Create(s),
                long l => JsonValue.Create(l),
                int i => JsonValue.Create(i),
                double d => JsonValue.Create(d),
                _ => throw new ArgumentException("Unsupported workflow value type: " + value.GetType())
            };
        }
    }
}

/// <summary>The video families PaRuX can run, and the choice of one for a job.</summary>
internal static class VideoFamilyContracts
{
    private static VideoNodeInput[] One(string node, string input) => new[] { new VideoNodeInput(node, input) };

    /// <summary>Wan 2.2 TI2V-5B: diffusion model + separate VAE, one template for text and start-image clips.</summary>
    internal static readonly VideoFamilyContract Wan = new(
        FamilyId: "wan2.2-ti2v-5b",
        LoaderNode: "1", LoaderClass: "UNETLoader", LoaderInput: "unet_name",
        Prompt: One("4", "text"), Seed: One("8", "seed"),
        Width: One("6", "width"), Height: One("6", "height"), Length: One("6", "length"),
        Steps: One("8", "steps"), Fps: One("10", "fps"),
        FilenamePrefix: new VideoNodeInput("11", "filename_prefix"), OutputNode: "11",
        MinClipFrames: 5, MaxClipFrames: 49, FrameQuantum: 4, SizeMultiple: 1,
        StartImageMode: VideoStartImageMode.AttachToLatent, StartImageLatent: new VideoNodeInput("6", "start_image"),
        StartImageLoadNode: null);

    /// <summary>LTX-Video 2B: one single-file checkpoint (model, VAE) loaded by CheckpointLoaderSimple. Lengths are 8n+1 frames,
    /// sizes multiples of 32. A start image switches to the second template (LTXVImgToVideo); the prompt, seed, size and
    /// length keep the same node ids in both.</summary>
    internal static readonly VideoFamilyContract Ltx = new(
        FamilyId: "ltx-video",
        LoaderNode: "1", LoaderClass: "CheckpointLoaderSimple", LoaderInput: "ckpt_name",
        Prompt: One("4", "text"), Seed: One("8", "noise_seed"),
        Width: One("6", "width"), Height: One("6", "height"), Length: One("6", "length"),
        Steps: One("12", "steps"),
        Fps: new[] { new VideoNodeInput("10", "fps"), new VideoNodeInput("7", "frame_rate") },
        FilenamePrefix: new VideoNodeInput("11", "filename_prefix"), OutputNode: "11",
        MinClipFrames: 9, MaxClipFrames: 97, FrameQuantum: 8, SizeMultiple: 32,
        StartImageMode: VideoStartImageMode.SeparateTemplate, StartImageLatent: new VideoNodeInput("6", "image"),
        StartImageLoadNode: "14");

    /// <summary>Wan 2.2 T2V A14B: the official two-expert graph. The high-noise expert (node 1, the checkpoint the user picks)
    /// denoises steps 0..N/2 and hands its leftover noise to the low-noise expert (node 12) for N/2..N; both samplers share the
    /// seed and the step count. It uses the 16-channel Wan 2.1 VAE and an empty latent (no image input), so it is text-only:
    /// one clip per job, no start image. Clip length and size are capped to what was measured to keep at least 6 GB of RAM free
    /// on a 16 GB GPU / 26 GB-RAM PC (2026-12-01, two-pass graph): 640x352x17 passed (min 8.4 GB free); 832x480x33 fell under
    /// 6 GB and was stopped. Raise the cap only with a new passing measurement.</summary>
    internal static readonly VideoFamilyContract Wan14B = new(
        FamilyId: "wan2.2-14b",
        LoaderNode: "1", LoaderClass: "UNETLoader", LoaderInput: "unet_name",
        Prompt: One("4", "text"),
        Seed: new[] { new VideoNodeInput("8", "noise_seed"), new VideoNodeInput("14", "noise_seed") },
        Width: One("6", "width"), Height: One("6", "height"), Length: One("6", "length"),
        Steps: new[] { new VideoNodeInput("8", "steps"), new VideoNodeInput("14", "steps") },
        Fps: One("10", "fps"),
        FilenamePrefix: new VideoNodeInput("11", "filename_prefix"), OutputNode: "11",
        MinClipFrames: 5, MaxClipFrames: 17, FrameQuantum: 4, SizeMultiple: 16,
        // No start-image input exists in this graph; the latent slot is never read in None mode.
        StartImageMode: VideoStartImageMode.None, StartImageLatent: default,
        StartImageLoadNode: null,
        StepSplit: new[] { new VideoNodeInput("8", "end_at_step"), new VideoNodeInput("14", "start_at_step") },
        MaxPixels: 640 * 352,
        NativeFps: 16,
        SecondaryCheckpoint: new VideoNodeInput("12", "unet_name"));

    internal static IReadOnlyList<VideoFamilyContract> All { get; } = new[] { Wan, Ltx, Wan14B };

    internal static VideoFamilyContract? ForFamilyId(string? familyId) =>
        All.FirstOrDefault(contract => string.Equals(contract.FamilyId, familyId, StringComparison.Ordinal));

    /// <summary>The contract a job runs, chosen by the family of the active video checkpoint: the registry family whose
    /// template the resolution selected. Never guesses; a template no contract covers is a typed failure.</summary>
    internal static VideoFamilyContract For(MediaCheckpointEffective effective)
    {
        ArgumentNullException.ThrowIfNull(effective);
        if (effective.FamilyId != null && ForFamilyId(effective.FamilyId) is { } byFamily) return byFamily;
        RegistryFamily family = MediaCompanionRegistry.Shipped.Families.FirstOrDefault(candidate =>
                candidate.IsSupported && candidate.Pipelines.Contains("video", StringComparer.Ordinal)
                && candidate.AllTemplateFiles.Contains(effective.TemplateFile, StringComparer.Ordinal))
            ?? throw new InvalidOperationException("No supported video family runs the workflow template " + effective.TemplateFile + ".");
        return ForFamilyId(family.Id)
            ?? throw new InvalidOperationException("PaRuX has no video runner contract for " + family.DisplayName + ".");
    }

    /// <summary>Refuses an incompatible selected graph without attempting a different model.</summary>
    internal static MediaCheckpointEffective RequireStartImageCheckpoint(MediaCheckpointEffective effective)
    {
        VideoFamilyContract contract;
        try
        {
            if (effective.FamilyId is null && effective.IsOverridden)
                throw new InvalidOperationException("The selected video checkpoint's family is unverified.");
            contract = For(effective);
            if (effective.FamilyId != null && !string.Equals(effective.FamilyId, contract.FamilyId, StringComparison.Ordinal))
                throw new InvalidOperationException("The selected video checkpoint's family is not supported.");
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException("A verified image-to-video workflow is required for the selected video checkpoint.", ex);
        }
        if (contract.StartImageMode == VideoStartImageMode.None)
            throw new InvalidDataException("The selected video model (" + contract.FamilyId
                + ") is text-to-video only and cannot start from an image. Remove the start image or select an image-to-video model.");
        return effective;
    }

    internal static RegistryFamily RegistryFamilyOf(VideoFamilyContract contract) =>
        MediaCompanionRegistry.Shipped.FindFamily(contract.FamilyId)
        ?? throw new InvalidOperationException("The registry has no family " + contract.FamilyId + ".");
}
