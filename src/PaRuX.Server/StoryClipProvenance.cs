using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Server;

// The generated witness is never part of MediaAsset's shared wire representation.
internal static class StoryClipProvenance
{
    internal const int MaximumClips = 12;
    internal const long MaximumBytes = 256L * 1024 * 1024;
    private const int CurrentOutputShapeReviewVersion = 1;
    private static readonly ConditionalWeakTable<MediaAsset, StoryCoreOutput> Outputs = new();

    internal static int OutputShapeReviewVersionFor(QueuedVideoRouteObservation? route) =>
        route is { Lane: MediaContentLanes.Standard, Family: "wan2.2-ti2v-5b" or "ltx-video" }
            ? CurrentOutputShapeReviewVersion : 0;

    internal static CompleteMp4Envelope.ReviewedStoryShape? ReviewLiveOutputShape(QueuedVideoRouteObservation? route,
        VideoFamilyContract? family, VideoRenderPlan? plan)
    {
        if (OutputShapeReviewVersionFor(route) == 0) return null;
        if (family is null || family.FamilyId != route!.Family || plan == null
            || plan.Width <= 0 || plan.Height <= 0 || plan.RequestedFrames is < 1 or > JoinedMp4VideoSamples.MaximumSamples
            || plan.Width != route.Width || plan.Height != route.Height || plan.Fps != route.Fps
            || plan.RequestedFrames != route.RequestedFrames || string.Join(",", plan.ClipFrameCounts) != route.ClipFrames)
            throw InvalidShapeReview();
        return new(plan.Width, plan.Height, plan.RequestedFrames);
    }

    // Only unfinished jobs carrying this new admission marker re-enter the
    // review. Existing completed receipts recover by their original bytes.
    internal static CompleteMp4Envelope.ReviewedStoryShape? ReviewPendingOutputShape(MediaJobRecord intent)
    {
        if (intent.StoryClip is not { OutputShapeReviewVersion: not 0 } clip) return null;
        if (clip.OutputShapeReviewVersion != CurrentOutputShapeReviewVersion || clip.Output is not null
            || intent.Owner != "desktop" || intent.Type != "video" || !intent.HasSourceImage || !IsId(intent.Id)
            || !IsId(clip.Binding?.ScopeId) || !IsId(clip.Binding?.RevisionId) || !IsHash(clip.StartImageSha256)
            || intent.VideoStartImageRoute is not { } route || route.Family != intent.VideoFamilyId
            || !Guid.TryParseExact(intent.VideoRunId, "N", out _) || string.IsNullOrWhiteSpace(intent.VideoPrompt)
            || intent.Fps is < 1 or > 60
            || intent.VideoClips is not { Count: >= 1 and <= MediaJobStore.MaximumVideoClips }
            || intent.VideoClips.Any(clip => clip.FrameCount < 1))
            throw InvalidShapeReview();
        var plan = new VideoRenderPlan(intent.Width, intent.Height, intent.Fps, intent.VideoRequestedFrames,
            intent.VideoClips.Select(clip => clip.FrameCount).ToArray());
        return ReviewLiveOutputShape(route, VideoFamilyContracts.ForFamilyId(route.Family), plan)
            ?? throw InvalidShapeReview();
    }

    private static InvalidDataException InvalidShapeReview() =>
        new("The recorded story video output plan could not be verified. No story result was published.");

    internal static StoryClipBinding? Admit(MediaJobRequest request, string owner, string type)
    {
        if (request.StoryClip is not { } binding)
        {
            if (request.StoryClipPreferStreaming)
                throw new InvalidDataException("A streamed storyboard result requires an exact desktop story clip binding.");
            return null;
        }
        if (owner != "desktop" || type != "video" || string.IsNullOrWhiteSpace(request.SourceImageBase64)
            || request.ConversationId != null || request.CreateMediaConversationAnchor || !IsId(binding.ScopeId) || !IsId(binding.RevisionId))
            throw new InvalidDataException("A story clip requires desktop ownership, an explicit video start image, and valid storyboard and revision IDs.");
        return new StoryClipBinding(binding.ScopeId.ToLowerInvariant(), binding.RevisionId.ToLowerInvariant());
    }

    internal static void RecordOutput(MediaAsset asset, string path, byte[] bytes, string outputRoot)
    {
        if (bytes.LongLength is < 12 or > MaximumBytes || !IsVideoHeader(bytes, asset.MediaType)
            || !TryOwnedOutput(path, outputRoot, asset.MediaType, out string? fullPath))
            return;
        Outputs.Add(asset, new StoryCoreOutput(fullPath!, asset.MediaType, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))));
    }

    // Only the existing bounded MP4 transfer can consume this receipt. Clips
    // above its cap keep the existing inline policy; never emit a local path.
    internal static async Task<StoryCoreOutput?> CaptureForStreamingAsync(string path, string outputRoot,
        long budget, CancellationToken ct, CompleteMp4Envelope.ReviewedStoryShape? reviewedStoryShape = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryOwnedOutput(path, outputRoot, "video/mp4", out string? exact))
            throw new InvalidDataException("The storyboard output is not an owned MP4.");
        await using var file = new FileStream(exact!, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
        long length = file.Length;
        if (!CompletedMediaArtifact.FitsArtifactBudget(length, budget) || length < 24)
            throw new InvalidDataException("The storyboard output exceeds its artifact budget or is incomplete.");
        if (length > StoryClipRecoveryRequest.MaximumBytes) return null;
        await CompleteMp4Envelope.RequireCompleteAsync(file, ct, reviewedStoryShape: reviewedStoryShape).ConfigureAwait(false);
        file.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            int read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                .ConfigureAwait(false);
            if (read == 0) throw new InvalidDataException("The storyboard output ended during finalization.");
            hash.AppendData(buffer.AsSpan(0, read));
            remaining -= read;
        }
        if (await file.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0 || file.Length != length)
            throw new InvalidDataException("The storyboard output changed during finalization.");
        ct.ThrowIfCancellationRequested();
        return new(exact!, "video/mp4", length, Convert.ToHexString(hash.GetHashAndReset()));
    }

    internal static void RecordStreamedOutput(MediaAsset asset, StoryCoreOutput witness)
    {
        if (asset.MediaType != witness.MediaType || !string.IsNullOrEmpty(asset.Base64Data)
            || !string.IsNullOrEmpty(asset.FilePath))
            throw new InvalidDataException("The streamed storyboard result must not carry a file path or inline bytes.");
        Outputs.Add(asset, witness);
    }

    // Streaming lowers allocation, not the existing terminal job retention
    // allowances. Charge the equivalent inline characters for completed clips.
    internal static long LegacyTerminalCharge(MediaAsset? asset, StoryCoreClip? clip)
    {
        long inline = asset?.Base64Data?.Length ?? 0;
        return inline == 0 && clip is { PreferStreaming: true, Output.SizeBytes: > 0 and <= StoryClipRecoveryRequest.MaximumBytes } completed
            ? ((completed.Output!.SizeBytes + 2) / 3) * 4 : inline;
    }

    internal static StoryCoreOutput? TakeOutput(MediaAsset asset) =>
        Outputs.TryGetValue(asset, out StoryCoreOutput? witness) ? witness : null;

    internal static bool ValidRequest(StoryClipCheckRequest? request)
    {
        if (request == null || !IsId(request.ScopeId) || request.Clips is not { Count: >= 1 and <= MaximumClips })
            return false;
        var jobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var revisions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return request.Clips.All(item => item != null && IsId(item.JobId) && IsId(item.RevisionId)
            && IsHash(item.StartImageSha256) && IsHash(item.OutputSha256) && jobs.Add(item.JobId) && revisions.Add(item.RevisionId));
    }

    internal static bool Matches(StoryCoreClip? clip, string owner, string type, string state, string scope, StoryClipCheckItem expected) =>
        clip?.Output != null && owner == "desktop" && type == "video" && state == "completed"
        && clip.Binding != null && IsHash(clip.StartImageSha256) && EqualsId(clip.StartImageSha256, expected.StartImageSha256)
        && EqualsId(clip.Binding.ScopeId, scope)
        && EqualsId(clip.Binding.RevisionId, expected.RevisionId) && EqualsId(clip.Output.Sha256, expected.OutputSha256);

    internal static async Task<bool> VerifyAsync(StoryCoreOutput output, string outputRoot, CancellationToken ct, Stream? stage = null)
    {
        if (output.SizeBytes is < 12 or > MaximumBytes || !IsHash(output.Sha256)
            || !TryOwnedOutput(output.Path, outputRoot, output.MediaType, out string? path))
            return false;
        try
        {
            await using var stream = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await VerifyOpenAsync(output, stream, ct, stage).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool ValidRecovery(StoryClipRecoveryRequest? request) => request is not null
        && IsId(request.ScopeId) && IsId(request.JobId) && IsId(request.RevisionId) && IsHash(request.StartImageSha256);

    internal static StoryCoreOutput? SelectRecovery(IEnumerable<MediaJobRecord> records, StoryClipRecoveryRequest request)
    {
        if (!ValidRecovery(request)) return null;
        MediaJobRecord[] matches = records.Where(row => EqualsId(row.Id, request.JobId)).Take(2).ToArray();
        if (matches is not [var record] || record.StoryClip?.Output is not { MediaType: "video/mp4" } output
            || !IsHash(output.Sha256) || output.SizeBytes is < 24 or > StoryClipRecoveryRequest.MaximumBytes
            || !Matches(record.StoryClip, record.Owner, record.Type, record.Status, request.ScopeId,
                new(request.JobId, request.RevisionId, request.StartImageSha256, output.Sha256))) return null;
        return output;
    }

    internal static async Task<(FileStream Stream, StoryCoreOutput Witness)?> RecoverCurrentAsync(
        Func<IEnumerable<MediaJobRecord>> readJournal, StoryClipRecoveryRequest request, string outputRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidRecovery(request) || SelectRecovery(readJournal(), request) is not { } witness
            || await OpenVerifiedRecoveryAsync(witness, outputRoot, ct).ConfigureAwait(false) is not { } stream) return null;
        bool transfer = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            // The held bytes came from the exact selected record. Re-read the durable journal
            // before transfer so a concurrently replaced or removed receipt cannot be served.
            if (SelectRecovery(readJournal(), request) != witness) return null;
            ct.ThrowIfCancellationRequested();
            transfer = true;
            return (stream, witness);
        }
        finally
        {
            if (!transfer) await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static async Task<FileStream?> OpenVerifiedRecoveryAsync(StoryCoreOutput output, string outputRoot, CancellationToken ct)
    {
        if (!TryOwnedOutput(output.Path, outputRoot, output.MediaType, out string? path)) return null;
        FileStream? stream = null;
        try
        {
            stream = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!await VerifyOpenAsync(output, stream, ct, stage: null).ConfigureAwait(false)) return null;
            stream.Position = 0;
            FileStream held = stream;
            stream = null;
            return held;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<bool> VerifyOpenAsync(StoryCoreOutput output, FileStream stream, CancellationToken ct, Stream? stage)
    {
        if (stream.Length != output.SizeBytes) return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        await stream.ReadExactlyAsync(buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
        if (!IsVideoHeader(buffer.AsSpan(0, 12), output.MediaType)) return false;
        hash.AppendData(buffer.AsSpan(0, 12));
        if (stage != null) await stage.WriteAsync(buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
        long remaining = output.SizeBytes - 12;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
            if (read == 0) return false;
            hash.AppendData(buffer.AsSpan(0, read));
            if (stage != null) await stage.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
        }
        return await stream.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) == 0
            && CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(output.Sha256));
    }

    internal static bool EqualsId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool IsId(string? value) => Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty;
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static bool IsVideoHeader(ReadOnlySpan<byte> bytes, string mediaType) => bytes.Length >= 12 && (mediaType switch
    {
        "video/mp4" => bytes.Slice(4, 4).SequenceEqual("ftyp"u8),
        "video/webm" => bytes[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }),
        _ => false
    });

    private static bool TryOwnedOutput(string? path, string outputRoot, string type, out string? fullPath)
    {
        fullPath = null;
        string? extension = type switch { "video/mp4" => ".mp4", "video/webm" => ".webm", _ => null };
        if (extension == null || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return false;

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRoot));
            string full = Path.GetFullPath(path);
            string relative = Path.GetRelativePath(root, full);
            if (Path.IsPathRooted(relative) || relative == "." || relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || !string.Equals(Path.GetExtension(full), extension, StringComparison.OrdinalIgnoreCase))
                return false;
            if ((File.GetAttributes(full) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;
            string directory = root;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
            string? parent = Path.GetDirectoryName(relative);
            if (!string.IsNullOrEmpty(parent))
                foreach (string part in parent.Split(Path.DirectorySeparatorChar))
                {
                    directory = Path.Combine(directory, part);
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
                }
            fullPath = full;
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

internal sealed record StoryCoreClip(StoryClipBinding Binding, string StartImageSha256, StoryCoreOutput? Output,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool PreferStreaming = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    int OutputShapeReviewVersion = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    int IntermediateClipWitnessVersion = 0);
internal sealed record StoryCoreOutput(string Path, string MediaType, long SizeBytes, string Sha256);
