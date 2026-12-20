using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal enum MusicCheckpointInventory { Missing, ExpectedSize, Unusable }

/// <summary>
/// Local music generation: ACE-Step 1.5 turbo in the PaRuX-managed ComfyUI. It takes the exclusive GPU lease like every other media job,
/// starts the managed media runtime, submits <see cref="MusicWorkflow"/>, waits for the saved FLAC and returns it as a <see cref="MediaAsset"/>.
/// </summary>
public sealed class MusicService
{
    private const string MediaEndpoint = "http://127.0.0.1:8188";
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(15);
    internal const int MaximumAudioBytes = GeneratedMusicFlac.MaximumBytes;
    private const FileAttributes NonLocalAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline
        | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    private readonly LocalRuntimeService _runtime;
    private readonly ComfyWorkflowRunner _comfy;
    private readonly ChatProxyService? _chat;

    public MusicService(LocalRuntimeService runtime, ComfyWorkflowRunner comfy, ChatProxyService? chat = null)
    {
        _runtime = runtime;
        _comfy = comfy;
        _chat = chat;
    }

    internal static string CheckpointPath => Path.Combine(LocalAiPaths.ComfyApp, "models", "checkpoints", MusicWorkflow.CheckpointFileName);

    // Frequent setup/status reads are metadata only. Download placement still verifies the full SHA-256.
    internal static MusicCheckpointInventory InspectCheckpoint(string path, long expectedBytes)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | NonLocalAttributes)) != 0) return MusicCheckpointInventory.Unusable;
            return expectedBytes > 0 && new FileInfo(path).Length == expectedBytes
                ? MusicCheckpointInventory.ExpectedSize : MusicCheckpointInventory.Unusable;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return MusicCheckpointInventory.Missing; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return MusicCheckpointInventory.Unusable; }
    }

    // Metadata only: this is a point-in-time drift detector, not proof of byte identity or
    // of what a future ComfyUI loader will open.
    internal static string? ReadCheckpointVerificationStamp(string path, long expectedBytes)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path)
                || (OperatingSystem.IsWindows() && (path.StartsWith(@"\", StringComparison.Ordinal)
                    || new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed))
                || InspectCheckpoint(path, expectedBytes) != MusicCheckpointInventory.ExpectedSize) return null;
            if (OperatingSystem.IsWindows())
            {
                if (!string.Equals(Path.GetFileName(path), MusicWorkflow.CheckpointFileName, StringComparison.Ordinal)
                    || expectedBytes <= 0 || Path.GetDirectoryName(path) is not { } directory)
                    return null;
                return LocalDepthPackStorage.ReadWindowsInventoryStamp(directory,
                    [new(MusicWorkflow.CheckpointFileName, expectedBytes, MusicWorkflow.CheckpointSha256, IsLfs: true)],
                    "parux-local-music-v1\0"u8);
            }
            var checkpoint = new FileInfo(path);
            for (DirectoryInfo? directory = checkpoint.Directory; directory != null; directory = directory.Parent)
                if ((directory.Attributes & NonLocalAttributes) != 0
                    || (directory.Attributes & FileAttributes.Directory) == 0) return null;
            if ((checkpoint.Attributes & (FileAttributes.Directory | NonLocalAttributes)) != 0
                || checkpoint.Length != expectedBytes) return null;
            return FormattableString.Invariant($"{checkpoint.Length}:{checkpoint.CreationTimeUtc.Ticks}:{checkpoint.LastWriteTimeUtc.Ticks}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return null; }
    }

    internal static async Task<string> VerifyInstalledCheckpointAsync(string path, long expectedBytes, string sha256,
        string expectedStamp, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            // Never issue a receipt from two pathname snapshots surrounding a different file open.
            // This proves only the local checkpoint inspected here, not what ComfyUI will load.
            if (!string.Equals(Path.GetFileName(path), MusicWorkflow.CheckpointFileName, StringComparison.Ordinal)
                || expectedBytes <= 0 || !VerifiedDownload.IsValidSha256(sha256))
                throw new IOException("The music checkpoint does not identify a supported pinned file.");
            string directory = Path.GetDirectoryName(path)
                ?? throw new IOException("The music checkpoint directory is not available.");
            LocalDepthAsset exact = new(MusicWorkflow.CheckpointFileName, expectedBytes, sha256.ToLowerInvariant(), IsLfs: true);
            string? verified;
            try
            {
                verified = await Task.Run(() => LocalDepthPackStorage.VerifyWindowsHeldAsset(directory, exact,
                    "parux-local-music-v1\0"u8.ToArray(), expectedStamp, ct), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Do not surface the generic verifier's depth-specific wording or any local path.
                throw new IOException("The music checkpoint could not be opened safely or did not match the pinned SHA-256 and size.");
            }
            ct.ThrowIfCancellationRequested();
            return verified ?? throw new IOException("The held checkpoint did not match the reviewed local file and its pinned digest. Verify it again.");
        }
        // The managed host fixture checks digest/cancellation; this is not Windows handle evidence.
        if (!string.Equals(ReadCheckpointVerificationStamp(path, expectedBytes), expectedStamp, StringComparison.Ordinal))
            throw new IOException("The local music checkpoint changed before verification. Nothing was changed.");
        if (!await MediaCheckpointPlacement.IsVerifiedFilePresentAsync(path, expectedBytes, sha256, ct).ConfigureAwait(false))
            throw new IOException("The local music checkpoint changed during verification. Nothing was changed.");

        if (!string.Equals(ReadCheckpointVerificationStamp(path, expectedBytes), expectedStamp, StringComparison.Ordinal))
            throw new IOException("The local music checkpoint changed during verification. Nothing was changed.");
        ct.ThrowIfCancellationRequested();
        return expectedStamp;
    }

    public Task<MediaAsset> GenerateAsync(MusicGenerateRequest request, CancellationToken ct) =>
        GenerateCoreAsync(request, reviewed: null, ct);

    internal Task<MediaAsset> GenerateReviewedAsync(ReviewedMusicGenerateRequest request, MediaSetupService setup,
        CancellationToken ct)
    {
        if (request.Request is null || request.CheckpointReviewId == Guid.Empty)
            throw ReviewedMusicCheckpointAdmission.Unavailable();
        return GenerateCoreAsync(request.Request, token => ReviewedMusicCheckpointAdmission.Open(
            () => setup.ReadMusicGenerationVerification(request.CheckpointReviewId),
            proof => HoldReviewedMusicCheckpoint(proof.Stamp!, token), token), ct);
    }

    private static LocalDepthPackStorage.IReviewedAssetLease? HoldReviewedMusicCheckpoint(string stamp, CancellationToken ct)
    {
        if (Path.GetDirectoryName(CheckpointPath) is not { } folder) return null;
        return LocalDepthPackStorage.TryHoldReviewedWindowsAsset(folder,
            new(MusicWorkflow.CheckpointFileName, MusicWorkflow.CheckpointBytes, MusicWorkflow.CheckpointSha256, IsLfs: true),
            "parux-local-music-v1\0"u8.ToArray(), stamp, ct);
    }

    private async Task<MediaAsset> GenerateCoreAsync(MusicGenerateRequest request,
        Func<CancellationToken, ReviewedMusicCheckpointAdmission>? reviewed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        long seed = request.Seed >= 0 ? request.Seed : Random.Shared.NextInt64(0, int.MaxValue);
        // Validates the request (empty prompt, bounds) before any GPU work or process start.
        Guid outputId = Guid.NewGuid();
        JsonObject workflow = MusicWorkflow.Build(request, seed, MusicWorkflow.CheckpointFileName, outputId);
        if (reviewed is null)
        {
            // Existing manual and ordinary Chat calls retain their current admission.
            MusicCheckpointInventory checkpoint = InspectCheckpoint(CheckpointPath, MusicWorkflow.CheckpointBytes);
            if (checkpoint == MusicCheckpointInventory.Unusable)
                throw new InvalidOperationException("The existing music checkpoint is not a local file of the expected size. It was left unchanged.");
            if (checkpoint == MusicCheckpointInventory.Missing)
                throw new InvalidOperationException("Music is not set up yet: the ACE-Step model is missing. Use \"Set up music\" in Create > Music.");
        }

        if (_runtime.GamingMode) throw new InvalidOperationException("Gaming Mode is active, so music generation is unavailable.");
        using var admission = reviewed?.Invoke(ct);
        await using MediaExecutionCoordinator.Lease lease = await MediaExecutionCoordinator.Current
            .AcquireAsync(MediaIdleReleaseService.MusicJobOwner, ct).ConfigureAwait(false);
        try
        {
            admission?.RequireCurrent(ct);
            await _runtime.PrepareForExclusiveMediaAsync(ct).ConfigureAwait(false);
            admission?.RequireCurrent(ct);
            await _runtime.PrepareMediaRuntimeForAdmissionAsync(ct).ConfigureAwait(false);
            admission?.RequireCurrent(ct);
            if (request.WriteLyrics && string.IsNullOrWhiteSpace(request.Lyrics) && _chat is not null && MusicLyrics.WantsLyrics(request.Prompt))
            {
                string lyrics = await WriteLyricsAsync(request, ct).ConfigureAwait(false);
                if (lyrics.Length > 0)
                    workflow = MusicWorkflow.Build(new MusicGenerateRequest
                    {
                        Prompt = request.Prompt, Lyrics = lyrics, DurationSeconds = request.DurationSeconds, Bpm = request.Bpm,
                        Language = request.Language, KeyScale = request.KeyScale
                    }, seed, MusicWorkflow.CheckpointFileName, outputId);
            }
            admission?.RequireCurrent(ct);
            string promptId = await QueueAsync(workflow, ct).ConfigureAwait(false);
            string path;
            try { path = await WaitForOutputAsync(promptId, outputId, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                await InterruptAsync().ConfigureAwait(false);
                throw;
            }
            var (bytes, flac) = await ReadLocalAudioAsync(path, LocalAiPaths.ComfyOutputRoot, ct).ConfigureAwait(false);
            return new MediaAsset
            {
                FileName = Path.GetFileName(path),
                MediaType = "audio/flac",
                Base64Data = Convert.ToBase64String(bytes),
                Seed = seed,
                DurationSeconds = flac.DeclaredDurationSeconds,
                Steps = MusicWorkflow.Steps
            };
        }
        finally
        {
            // The shared idle service observes this media lease, including failed and cancelled jobs.
            _comfy.ScheduleTextRestoreAfterFailedGeneration();
        }
    }

    /// <summary>Lyrics from the media assistant (already running for this job). Never blocks the song: any failure means an instrumental.</summary>
    private async Task<string> WriteLyricsAsync(MusicGenerateRequest request, CancellationToken ct)
    {
        try
        {
            string raw = await _chat!.CompleteOnceAsync(MusicLyrics.BuildPrompt(request.Prompt, request.Language), preferLowLatency: true, cancellationToken: ct)
                .ConfigureAwait(false);
            return MusicLyrics.Clean(raw);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return string.Empty; }
    }

    private static async Task<string> QueueAsync(JsonObject workflow, CancellationToken ct)
    {
        using var content = new StringContent(workflow.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await Http.PostAsync(MediaEndpoint + "/prompt", content, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("ComfyUI rejected the music workflow: " + Trim(body, 800));
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        if (root.TryGetProperty("node_errors", out JsonElement nodeErrors) && nodeErrors.ValueKind == JsonValueKind.Object && nodeErrors.EnumerateObject().Any())
            throw new InvalidOperationException("ComfyUI reported node errors for the music workflow: " + Trim(nodeErrors.ToString(), 800));
        string? id = root.TryGetProperty("prompt_id", out JsonElement idElement) ? idElement.GetString() : null;
        return string.IsNullOrWhiteSpace(id) ? throw new InvalidOperationException("ComfyUI did not return a prompt id for the music workflow.") : id;
    }

    private static async Task<string> WaitForOutputAsync(string promptId, Guid outputId, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(700, ct).ConfigureAwait(false);
            using HttpResponseMessage response = await Http.GetAsync(MediaEndpoint + "/history/" + promptId, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) continue;
            using JsonDocument history = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!history.RootElement.TryGetProperty(promptId, out JsonElement entry)) continue;
            if (entry.TryGetProperty("status", out JsonElement status)
                && status.TryGetProperty("status_str", out JsonElement statusString)
                && string.Equals(statusString.GetString(), "error", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ComfyUI failed to compose the music: " + Trim(status.ToString(), 800));
            string? path = FirstAudioOutput(entry, outputId, LocalAiPaths.ComfyOutputRoot);
            if (path != null) return path;
        }
        throw new TimeoutException("Music generation did not finish within " + Deadline.TotalMinutes + " minutes.");
    }

    /// <summary>Accepts exactly one local FLAC reported by this song's fixed save node.</summary>
    internal static string? FirstAudioOutput(JsonElement historyEntry, Guid outputId, string outputRoot)
    {
        if (outputId == Guid.Empty || historyEntry.ValueKind != JsonValueKind.Object
            || !historyEntry.TryGetProperty("outputs", out JsonElement outputs) || outputs.ValueKind != JsonValueKind.Object
            || !outputs.TryGetProperty(MusicWorkflow.OutputNodeId, out JsonElement node) || node.ValueKind != JsonValueKind.Object
            || !node.TryGetProperty("audio", out JsonElement audio) || audio.ValueKind != JsonValueKind.Array
            || audio.GetArrayLength() != 1)
            return null;

        string? ReadString(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out JsonElement field)
                && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

        JsonElement row = audio[0];
        string? name = ReadString(row, "filename");
        if (ReadString(row, "type") != "output" || ReadString(row, "subfolder") != MusicWorkflow.OutputFolder
            || name is null || !IsOwnedFlacName(name, outputId))
            return null;
        string path = Path.Combine(Path.GetFullPath(outputRoot), MusicWorkflow.OutputFolder, name);
        return IsLocalAudioPath(path, outputRoot) ? path : null;
    }

    private static bool IsOwnedFlacName(string name, Guid outputId)
    {
        string prefix = MusicWorkflow.OutputPrefix(outputId) + "_";
        const string extension = ".flac";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            return false;
        int counterLength = name.Length - prefix.Length - extension.Length;
        if (counterLength is < 1 or > 12) return false;
        ReadOnlySpan<char> counter = name.AsSpan(prefix.Length, counterLength);
        if (counter[^1] == '_') counter = counter[..^1];
        if (counter.IsEmpty) return false;
        foreach (char digit in counter)
            if (digit is < '0' or > '9') return false;
        return true;
    }

    private static bool IsLocalAudioPath(string path, string outputRoot)
    {
        try
        {
            string root = Path.GetFullPath(outputRoot);
            string folder = Path.Combine(root, MusicWorkflow.OutputFolder);
            return string.Equals(Path.GetDirectoryName(path), folder, StringComparison.Ordinal)
                && (File.GetAttributes(root) & (FileAttributes.Directory | NonLocalAttributes)) == FileAttributes.Directory
                && (File.GetAttributes(folder) & (FileAttributes.Directory | NonLocalAttributes)) == FileAttributes.Directory
                && (File.GetAttributes(path) & (FileAttributes.Directory | NonLocalAttributes)) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return false; }
    }

    internal static async Task<(byte[] Bytes, GeneratedMusicFlacInfo Info)> ReadLocalAudioAsync(
        string path, string outputRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsLocalAudioPath(path, outputRoot))
            throw new InvalidDataException("The generated local audio file is unavailable.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = stream.Length;
        if (length is < 4 or > MaximumAudioBytes)
            throw new InvalidDataException("The generated audio has an unsupported size.");
        byte[] bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (stream.Length != length)
            throw new InvalidDataException("The generated audio changed during the local read.");
        return (bytes, GeneratedMusicFlac.Inspect(bytes, ct));
    }

    private static async Task InterruptAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var empty = new StringContent("{}", Encoding.UTF8, "application/json");
            await Http.PostAsync(MediaEndpoint + "/interrupt", empty, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { /* best effort */ }
    }

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
